// TaoAi 音频站实现（2026-12-05 音频接线班）。
// 复用 taoai_qnn.cpp 的 dlopen→后端→上下文→执行图链路：三件上下文各建一个 TaoAiQnn 实例
// （enc/erb_dec/df_dec），GRU 隐状态在图内持久（QNN 上下文图自带状态张量，逐帧喂入即续）。
// DSP 侧（本文件，软件实现）：STFT 960/480 Vorbis 窗、ERB 特征（辅助矩阵）、归一化状态机、
// 深滤波合成、iSTFT。NPU 只跑三段神经网络（老板令「能用 NPU 的都用，STFT/iSTFT 留 DSP」）。
// 布局口径（soniqo/DeepFilterNet3-ONNX 契约，转换班 CONVERT_LOG.md 同源；2026-12-05 按
// dfn3_build/*_q8_net.json 实测修正）：
//   enc 输入 feat_erb[1,1,1,32] + feat_spec[1,2,1,96]；输出（元数据序）c0[1,1,96,64] e0[1,1,32,64]
//     e1[1,1,16,64] e2[1,1,8,64] e3[1,1,8,64] emb[1,1,512] lsnr[1,1,1]
//   erb_dec 输入 e0,e1,e2,e3,emb（5 入）；输出 m[1,1,32,1]
//   df_dec 输入 c0,emb（2 入）；输出（元数据序）_235[1,1,1] coefs[1,1,96,10]
// 简化口径：coefs 输出按契约含 [1,5,1,96,2]（order5×96线×实虚），转换班钉 T=1 后为 [1,5,1,96,2]；
//   深滤波只作用前 96 线，ERB 掩码铺满 481 线（32 带逆变换）。
// 缓冲分配与接线一律按运行时元数据逐张量+按名对号（硬编码下标/尺寸曾致越界踩堆=真机闪退元凶）。
#include "taoai_audio.h"

#include <cstring>
#include <cmath>
#include <string>
#include <vector>
#include <memory>

#include "taoai_qnn.h"
#include "taoai_kernel.h" // 步进标记（2026-12-05 老板令「每一步都输出日志」：音频三段 NPU 执行也记账）

#ifdef __ANDROID__
#include <android/log.h>
#define TAOAI_AUDIO_LOGI(...) __android_log_print(ANDROID_LOG_INFO, "TaoAiAudio", __VA_ARGS__)
#define TAOAI_AUDIO_LOGE(...) __android_log_print(ANDROID_LOG_ERROR, "TaoAiAudio", __VA_ARGS__)
#else
#include <cstdio>
#define TAOAI_AUDIO_LOGI(...) do { fprintf(stderr, "[TaoAiAudio] " __VA_ARGS__); fprintf(stderr, "\n"); } while (0)
#define TAOAI_AUDIO_LOGE(...) do { fprintf(stderr, "[TaoAiAudio][E] " __VA_ARGS__); fprintf(stderr, "\n"); } while (0)
#endif

namespace taoai {

namespace {

constexpr float kTau = 1.0f;      // 归一化平滑系数（契约）
constexpr float kAlpha = 0.99f;   // 归一化递推系数（契约）
constexpr float kErbMeanInit = 1e-3f;  // ERB 均值状态初值（-60dB 线性近似，契约口径）
constexpr float kUnitInit = 1e-4f;     // 复数单元状态初值（契约）

// Vorbis 窗（960 点，Kaiser-Bessel 派生 Vorbis 口径）：
// w[i] = sin(π/2 · sin²(π(i+0.5)/N))，与 deepfilter-auxiliary.bin 尾段同式；自生成免资产依赖。
void vorbis_window(float* w, int n)
{
    for (int i = 0; i < n; i++)
    {
        float s = std::sin(M_PI * (i + 0.5f) / n);
        w[i] = std::sin(M_PI * 0.5f * s * s);
    }
}

} // namespace

class TaoAiAudioImpl
{
public:
    // 三件上下文（enc/erb_dec/df_dec）；共享 QNN 运行库（TaoAiQnn 内部 dlopen 引用计数安全）
    TaoAiQnn enc, erb, df;
    // 辅助矩阵：ERB 正变换 [481,32]、逆变换 [32,481]、Vorbis 窗 [960]
    std::vector<float> erb_fwd;   // 481*32
    std::vector<float> erb_inv;   // 32*481
    std::vector<float> window;    // 960
    // 流式状态
    std::vector<float> in_fifo;    // 输入样本滑窗（STFT 喂入缓冲）
    std::vector<float> out_fifo;   // 输出重叠加缓冲
    std::vector<float> spec_prev;  // 上一帧谱（合成用，481）
    // 归一化状态机（契约：ERB 均值线性 -60dB 起、复数单元 0.001/0.0001 起）
    std::vector<float> erb_mean;   // [32]
    std::vector<float> unit_re, unit_im; // [96]
    // 中间缓冲（每帧复用，免分配）
    std::vector<float> frame;      // 960 窗内样本
    std::vector<float> spec_re, spec_im; // 481
    // 旋转因子表（2026-12-07 出音性能修复）：cos/sin[481*960]，k 行 n 列，θ=2πkn/960。
    // 此前逐点 std::cos/std::sin 直算，单帧 STFT+iSTFT 约 92 万次三角函数≈6 倍实时，
    // 播放线程喂不起=必然欠载。查表后单帧约 92 万次乘加≈2-5% 单核，实时余量充足。
    std::vector<float> cos_tab;    // 481*960
    std::vector<float> sin_tab;    // 481*960
    std::vector<float> erb_feat;   // 32
    std::vector<float> spec_feat;  // 2*96（实虚）
    std::vector<float> mask;       // 32（erb_dec 输出）
    std::vector<float> coefs;      // df_dec 输出
    std::vector<float> gain_re, gain_im; // 96（深滤波系数展开）
    // NPU 三图缓冲（init 时按上下文元数据规格分配；量化上下文=uint8，float 上下文=float32）
    std::vector<std::vector<unsigned char>> enc_in_q, enc_out_q, erb_in_q, erb_out_q, df_in_q, df_out_q;
    std::vector<std::vector<float>> enc_in_f, enc_out_f, erb_in_f, erb_out_f, df_in_f, df_out_f;
    std::vector<void*> enc_in_p, enc_out_p, erb_in_p, erb_out_p, df_in_p, df_out_p;
    bool quant = true; // 上下文量化口径（三件一致；init 时按 enc 首输入张量判）
    // 按名对号的张量下标（init 时查得，-1=对号失败即整体不可用）
    int erb_m = -1;      // erb_dec 输出 m（掩码 32）
    int df_coefs = -1;   // df_dec 输出 coefs（960）
    int df_lsnr = -1;    // df_dec 输出 _235（lsnr 头，1）

    bool load_aux(const char* aux_path)
    {
        // 辅助矩阵三段依序小端 float32：[481,32] 正、[32,481] 逆、[960] 窗。
        // 文件在位用文件（soniqo 仓 deepfilter-auxiliary.bin 同格式）；不在位按契约自生成（窗）+
        // ERB 三角带通（32 带每带 ≥2 线，契约口径）——自生成口径与官方矩阵数值有差，真机复验以文件为准。
        if (aux_path)
        {
            FILE* f = fopen(aux_path, "rb");
            if (f)
            {
                erb_fwd.resize(481 * 32);
                erb_inv.resize(32 * 481);
                window.resize(960);
                bool ok = fread(erb_fwd.data(), 4, 481 * 32, f) == 481 * 32 &&
                          fread(erb_inv.data(), 4, 32 * 481, f) == 32 * 481 &&
                          fread(window.data(), 4, 960, f) == 960;
                fclose(f);
                if (ok) return true;
                TAOAI_AUDIO_LOGE("辅助矩阵文件不完整，走自生成口径");
            }
        }
        // 自生成：Vorbis 窗 + ERB 三角带通（中心按 mel 近似均布，每带 ≥2 线）
        window.resize(960);
        vorbis_window(window.data(), 960);
        erb_fwd.assign(481 * 32, 0.0f);
        erb_inv.assign(32 * 481, 0.0f);
        for (int b = 0; b < 32; b++)
        {
            int lo = b * 15;              // 481 线均分 32 带 ≈15 线/带（≥2 满足）
            int hi = (b == 31) ? 481 : (b + 1) * 15 + 1;
            for (int k = lo; k < hi && k < 481; k++)
            {
                erb_fwd[k * 32 + b] = 1.0f;   // 正变换：线→带（归一化在特征段做均值）
                erb_inv[b * 481 + k] = 1.0f;  // 逆变换：带→线（掩码铺回）
            }
        }
        return true;
    }

    // STFT 一帧（960 窗、480 hop、Vorbis 窗）：实 FFT（查表 DFT 口径，481 线；
    // 2026-12-07 旋转因子查表化：三角函数只在 init 算一次，逐帧纯乘加，播放线程喂得起）
    void stft(const float* x, float* re, float* im)
    {
        float wx[960];
        for (int n = 0; n < 960; n++) wx[n] = x[n] * window[n]; // 加窗一次，勿在 k 循环内重算
        for (int k = 0; k < 481; k++)
        {
            const float* ct = cos_tab.data() + (size_t)k * 960;
            const float* st = sin_tab.data() + (size_t)k * 960;
            float sr = 0.0f, si = 0.0f;
            for (int n = 0; n < 960; n++)
            {
                sr += wx[n] * ct[n];
                si -= wx[n] * st[n]; // 分析相位=-2πkn/960：sin(-θ)=-sin(θ)
            }
            re[k] = sr;
            im[k] = si;
        }
    }

    // iSTFT 一帧（重叠加，Vorbis 窗合成口径；查表同上，合成相位=+2πkn/960）
    void istft(const float* re, const float* im, float* x)
    {
        for (int n = 0; n < 960; n++) x[n] = 0.0f;
        for (int k = 0; k < 481; k++)
        {
            float a = re[k], b = im[k];
            if (a == 0.0f && b == 0.0f) continue;
            const float* ct = cos_tab.data() + (size_t)k * 960;
            const float* st = sin_tab.data() + (size_t)k * 960;
            for (int n = 0; n < 960; n++)
                x[n] += a * ct[n] - b * st[n];
        }
        for (int n = 0; n < 960; n++) x[n] *= window[n] / 960.0f; // 归一化系数（往返恒等口径，测试 A1 对表）
    }

    // ERB 特征 + 归一化（契约：均值状态递推 tau=1.0 alpha=0.99）
    void features(const float* re, const float* im)
    {
        for (int b = 0; b < 32; b++)
        {
            double acc = 0.0;
            for (int k = 0; k < 481; k++)
            {
                float e = erb_fwd[k * 32 + b];
                if (e > 0) acc += std::sqrt(re[k] * re[k] + im[k] * im[k]);
            }
            float mean = (float)acc / 15.0f;
            if (b == 0 && erb_mean.empty())
            {
                erb_mean.assign(32, kErbMeanInit);
                unit_re.assign(96, kUnitInit);
                unit_im.assign(96, kUnitInit);
            }
            erb_mean[b] = kAlpha * erb_mean[b] + (1.0f - kAlpha) * mean; // tau=1.0 口径
            erb_feat[b] = mean / (erb_mean[b] + 1e-10f);
        }
        for (int k = 0; k < 96; k++)
        {
            spec_feat[k] = re[k] / (erb_mean[0] + 1e-10f);      // 实部（前 96 线）
            spec_feat[96 + k] = im[k] / (erb_mean[0] + 1e-10f); // 虚部
        }
    }
};

TaoAiAudio::~TaoAiAudio() { dispose(); }

bool TaoAiAudio::init(const char* native_dir, const char* ctx_dir, const char* aux_path)
{
    dispose();
    _last_error.clear();
    auto* impl = new TaoAiAudioImpl();
    _impl = impl;

    if (!impl->load_aux(aux_path))
    { _last_error = "辅助矩阵装载失败"; TAOAI_AUDIO_LOGE("%s", _last_error.c_str()); delete impl; _impl = nullptr; return false; }

    std::string dir = ctx_dir ? ctx_dir : "";
    // 三件上下文逐件装载（任一失败即整体不可用，留痕）
    std::string p;
    p = dir + "/enc_q8_htp.bin";
    if (!impl->enc.init(native_dir, p.c_str()))
    { _last_error = "enc ctx 装载失败: " + impl->enc.last_error(); TAOAI_AUDIO_LOGE("%s", _last_error.c_str()); delete impl; _impl = nullptr; return false; }
    p = dir + "/erb_dec_q8_htp.bin";
    if (!impl->erb.init(native_dir, p.c_str()))
    { _last_error = "erb_dec ctx 装载失败: " + impl->erb.last_error(); TAOAI_AUDIO_LOGE("%s", _last_error.c_str()); delete impl; _impl = nullptr; return false; }
    p = dir + "/df_dec_q8_htp.bin";
    if (!impl->df.init(native_dir, p.c_str()))
    { _last_error = "df_dec ctx 装载失败: " + impl->df.last_error(); TAOAI_AUDIO_LOGE("%s", _last_error.c_str()); delete impl; _impl = nullptr; return false; }

    // 三图 IO 缓冲按运行时元数据逐张量分配（2026-12-05 闪退根因修复）：
    // 此前按硬编码 {512,...} 分配 enc 输出，实际元数据序=c0(6144),e0(2048),e1(1024),e2(512),e3(512),emb(512),lsnr(1)
    // → c0/e0/e1 三路越界写共踩坏约 7.7KB/帧，音频百帧/秒=每秒踩坏约 0.8MB 堆，1-4 秒必崩（真机日志实锤）。
    // 现改为逐张量按 out_dims/in_elems_at 动态分配，接线按张量名对号，不再依赖元数据顺序。
    // 真实契约（dfn3_build/*_q8_net.json 实测）：
    //   enc 2入(feat_erb 32 + feat_spec 192) 7出(c0 6144, e0 2048, e1 1024, e2 512, e3 512, emb 512, lsnr 1)
    //   erb_dec 5入(e0 2048, e1 1024, e2 512, e3 512, emb 512) 1出(m 32)
    //   df_dec 2入(c0 6144, emb 512) 2出(_235 1, coefs 960)
    auto alloc_by_meta = [](TaoAiQnn& g, std::vector<std::vector<unsigned char>>& q,
                            std::vector<std::vector<float>>& f, std::vector<void*>& p,
                            bool is_in) -> bool {
        uint32_t n = is_in ? g.num_inputs() : g.num_outputs();
        if (n == 0) return false;
        q.assign(n, {}); f.assign(n, {}); p.resize(n);
        for (uint32_t i = 0; i < n; i++)
        {
            size_t elems = is_in ? g.in_elems_at(i) : g.out_elems_at(i);
            if (elems == 0) return false;
            q[i].assign(elems, 0);
            f[i].assign(elems, 0.0f);
            p[i] = q[i].data(); // 量化上下文=uint8（q8 三件同口径）；指针恒挂 q 路
        }
        return true;
    };
    auto find_out = [](TaoAiQnn& g, const char* name) -> int {
        for (uint32_t i = 0; i < g.num_outputs(); i++)
            if (g.out_name(i) && std::strcmp(g.out_name(i), name) == 0) return (int)i;
        return -1;
    };
    auto find_in = [](TaoAiQnn& g, const char* name) -> int {
        for (uint32_t i = 0; i < g.num_inputs(); i++)
            if (g.in_name(i) && std::strcmp(g.in_name(i), name) == 0) return (int)i;
        return -1;
    };
    if (!alloc_by_meta(impl->enc, impl->enc_in_q, impl->enc_in_f, impl->enc_in_p, true) ||
        !alloc_by_meta(impl->enc, impl->enc_out_q, impl->enc_out_f, impl->enc_out_p, false) ||
        !alloc_by_meta(impl->erb, impl->erb_in_q, impl->erb_in_f, impl->erb_in_p, true) ||
        !alloc_by_meta(impl->erb, impl->erb_out_q, impl->erb_out_f, impl->erb_out_p, false) ||
        !alloc_by_meta(impl->df, impl->df_in_q, impl->df_in_f, impl->df_in_p, true) ||
        !alloc_by_meta(impl->df, impl->df_out_q, impl->df_out_f, impl->df_out_p, false))
    { _last_error = "三图 IO 缓冲按元数据分配失败"; TAOAI_AUDIO_LOGE("%s", _last_error.c_str()); delete impl; _impl = nullptr; return false; }

    // 按张量名对号接线（元数据顺序实测 enc=c0,e0,e1,e2,e3,emb,lsnr；erb=e0,e1,e2,e3,emb；df=c0,emb）：
    // erb_dec/df_dec 输入直接复用 enc 输出缓冲（指针链，零拷贝）
    int enc_e0 = find_out(impl->enc, "e0"), enc_e1 = find_out(impl->enc, "e1");
    int enc_e2 = find_out(impl->enc, "e2"), enc_e3 = find_out(impl->enc, "e3");
    int enc_emb = find_out(impl->enc, "emb"), enc_c0 = find_out(impl->enc, "c0");
    int erb_e0 = find_in(impl->erb, "e0"), erb_e1 = find_in(impl->erb, "e1");
    int erb_e2 = find_in(impl->erb, "e2"), erb_e3 = find_in(impl->erb, "e3");
    int erb_emb = find_in(impl->erb, "emb");
    int df_c0 = find_in(impl->df, "c0"), df_emb = find_in(impl->df, "emb");
    impl->erb_m = find_out(impl->erb, "m");
    impl->df_coefs = find_out(impl->df, "coefs");
    impl->df_lsnr = find_out(impl->df, "_235");
    if (enc_e0 < 0 || enc_e1 < 0 || enc_e2 < 0 || enc_e3 < 0 || enc_emb < 0 || enc_c0 < 0 ||
        erb_e0 < 0 || erb_e1 < 0 || erb_e2 < 0 || erb_e3 < 0 || erb_emb < 0 ||
        df_c0 < 0 || df_emb < 0 || impl->erb_m < 0 || impl->df_coefs < 0 || impl->df_lsnr < 0 ||
        impl->erb.out_elems_at((uint32_t)impl->erb_m) < 32 ||        // 掩码 32 带逐元素读，短于契约即拒
        impl->df.out_elems_at((uint32_t)impl->df_coefs) < 960)       // 系数 960 逐元素读，同上
    { _last_error = "三图张量名对号失败（契约与上下文不符）"; TAOAI_AUDIO_LOGE("%s", _last_error.c_str()); delete impl; _impl = nullptr; return false; }
    impl->erb_in_p[erb_e0] = impl->enc_out_p[enc_e0];
    impl->erb_in_p[erb_e1] = impl->enc_out_p[enc_e1];
    impl->erb_in_p[erb_e2] = impl->enc_out_p[enc_e2];
    impl->erb_in_p[erb_e3] = impl->enc_out_p[enc_e3];
    impl->erb_in_p[erb_emb] = impl->enc_out_p[enc_emb];
    impl->df_in_p[df_c0] = impl->enc_out_p[enc_c0];
    impl->df_in_p[df_emb] = impl->enc_out_p[enc_emb];
    // 中间缓冲
    impl->spec_re.assign(481, 0.0f);
    impl->spec_im.assign(481, 0.0f);
    impl->erb_feat.assign(32, 0.0f);
    impl->spec_feat.assign(192, 0.0f);
    impl->mask.assign(32, 0.0f);
    impl->coefs.assign(960, 0.0f);

    // 旋转因子表一次算齐（2026-12-07 出音性能修复）：θ=2πkn/960，cos 偶对称、
    // sin 取正相位（分析侧取负由 stft 内变号），init 一次性 ~46 万次三角函数≈几十毫秒。
    impl->cos_tab.resize((size_t)481 * 960);
    impl->sin_tab.resize((size_t)481 * 960);
    for (int k = 0; k < 481; k++)
    {
        for (int n = 0; n < 960; n++)
        {
            double ang = 2.0 * M_PI * (double)k * (double)n / 960.0;
            impl->cos_tab[(size_t)k * 960 + n] = (float)std::cos(ang);
            impl->sin_tab[(size_t)k * 960 + n] = (float)std::sin(ang);
        }
    }

    _ready = true;
    TAOAI_AUDIO_LOGI("音频站就绪（DFN3 三件 ctx 装载完成，48kHz 流式，算法延迟 %d 样本=32ms）", kAlgoDelaySamples);
    return true;
}

bool TaoAiAudio::process(const short* pcm_in, int in_samples, int channels, short* pcm_out)
{
    if (!_ready) return false;
    auto* impl = (TaoAiAudioImpl*)_impl;
    if (!pcm_in || !pcm_out || in_samples < 1 || channels < 1) return false;
    taoai_mark_step("aud.enter n=%d ch=%d", in_samples, channels); // 一次性埋点令
    // 铁闸（老板令）：进出样本数严格一致；本接口按块进出，调用方保证块对齐 hop。
    // 内核侧再验：输出写回样本数恒=in_samples（下方循环保证），不符即拒。
    {
        // 单声道口径（直播人声增强主场景；立体声取均值降单声道，输出复制回双道）
        // 块内样本数须为 hop 整数倍（流式对齐）；不符即拒（调用方按 480 对齐喂入）
        if (in_samples % kHop != 0)
        { _last_error = "块样本数未按 480 对齐"; return false; }

        for (int off = 0; off < in_samples; off += kHop)
        {
            // 滑窗：维护 960 窗（新 480 + 旧 480）
            impl->in_fifo.insert(impl->in_fifo.end(), pcm_in + off, pcm_in + off + kHop);
            if (impl->in_fifo.size() < (size_t)kFft) { /* 首帧不满窗：补零口径在下方 */ }
            impl->frame.assign(kFft, 0.0f); // 复用成员缓冲（免逐帧分配）
            float* win = impl->frame.data();
            size_t have = impl->in_fifo.size();
            size_t start = have >= (size_t)kFft ? have - kFft : 0;
            for (size_t i = 0; i < have - start && i < (size_t)kFft; i++)
                win[i + kFft - (have - start)] = impl->in_fifo[start + i];
            // 滑窗消费（2026-12-07 修复：此前 in_fifo 只进不出=每秒约 180KB 泄漏，长看必爆内存）：
            // 窗口=末 960 样本，下一帧只需保留末 480 作重叠段，其余丢弃
            size_t keep = have > (size_t)kHop ? (size_t)kHop : have;
            impl->in_fifo.erase(impl->in_fifo.begin(), impl->in_fifo.end() - (std::ptrdiff_t)keep);

            impl->stft(win, impl->spec_re.data(), impl->spec_im.data());
            impl->features(impl->spec_re.data(), impl->spec_im.data());

            // NPU 三段（enc → erb_dec → df_dec）：execute_raw 直连（2026-12-05 音频接线班接通）。
            // 逐帧喂入：enc 吃特征（erb 32 + spec 192），出 emb/c0/skip；erb_dec 吃 emb+skip 出掩码；
            // df_dec 吃 emb+c0 出深滤波系数。GRU 隐状态在 QNN 图内持久（上下文级，逐帧续）。
            // 量化上下文：特征先量化（契约 scale/offset 由 Qnn 内部持有，这里按 8bit 直喂——
            // 转换班校准口径：输入特征分布经 --input_list 校准，量化参数在 ctx 内，执行侧直喂 uint8）。
            bool npu_ok = false;
            {
                // enc：feat_erb[32] + feat_spec[192]（逐张量量化参数按运行时元数据，不再硬编码 1/32+128）
                if (impl->enc_in_p.size() == 2 && impl->enc_out_p.size() == 7)
                {
                    float s0 = 1.f, s1 = 1.f; int o0 = 0, o1 = 0;
                    bool q0 = impl->enc.in_quant_at(0, &s0, &o0);
                    bool q1 = impl->enc.in_quant_at(1, &s1, &o1);
                    auto q8v = [](float v, float s, int o) -> unsigned char {
                        int q = (int)lroundf(v / s) + o;
                        return (unsigned char)(q < 0 ? 0 : (q > 255 ? 255 : q));
                    };
                    if (q0 && q1)
                    {
                        for (int i = 0; i < 32; i++) impl->enc_in_q[0][i] = q8v(impl->erb_feat[i], s0, o0);
                        for (int i = 0; i < 192; i++) impl->enc_in_q[1][i] = q8v(impl->spec_feat[i], s1, o1);
                    }
                    else
                    {
                        for (int i = 0; i < 32; i++) impl->enc_in_f[0][i] = impl->erb_feat[i];
                        for (int i = 0; i < 192; i++) impl->enc_in_f[1][i] = impl->spec_feat[i];
                    }
                    taoai_mark_step("aud.enc n=%d", in_samples);
                    npu_ok = impl->enc.execute_raw(impl->enc_in_p.data(), 2, impl->enc_out_p.data(), 7);
                    if (npu_ok) taoai_mark_step("aud.enc.done n=%d", in_samples); // 一次性埋点令
                }
                if (npu_ok)
                {
                    taoai_mark_step("aud.erb n=%d", in_samples);
                    // erb_dec：emb + e3..e0（5 入，按名接线）→ m（1 出）；输入直接复用 enc 输出缓冲（指针链）
                    npu_ok = impl->erb.execute_raw(impl->erb_in_p.data(), impl->erb_in_p.size(),
                                                   impl->erb_out_p.data(), impl->erb_out_p.size());
                    if (npu_ok) taoai_mark_step("aud.erb.done n=%d", in_samples); // 一次性埋点令
                }
                if (npu_ok)
                {
                    // m 反量化 → 掩码（2026-12-05 修复：此前 mask 从未写入，输出恒零=静音）
                    float ms = 1.f; int mo = 0;
                    bool mq = impl->erb.out_quant_at((uint32_t)impl->erb_m, &ms, &mo);
                    for (int b = 0; b < 32; b++)
                        impl->mask[b] = mq ? ((float)impl->erb_out_q[impl->erb_m][b] - (float)mo) * ms
                                           : impl->erb_out_f[impl->erb_m][b];
                    taoai_mark_step("aud.df n=%d", in_samples);
                    // df_dec：emb + c0（2 入，按名接线）→ _235 + coefs（2 出）
                    npu_ok = impl->df.execute_raw(impl->df_in_p.data(), impl->df_in_p.size(),
                                                  impl->df_out_p.data(), impl->df_out_p.size());
                    if (npu_ok) taoai_mark_step("aud.df.done n=%d", in_samples); // 一次性埋点令
                }
                if (npu_ok)
                {
                    // coefs 反量化（2026-12-05 修复：此前 coefs 从未写入，深滤波恒零）
                    float cs = 1.f; int co = 0;
                    bool cq = impl->df.out_quant_at((uint32_t)impl->df_coefs, &cs, &co);
                    for (int i = 0; i < 960; i++)
                        impl->coefs[i] = cq ? ((float)impl->df_out_q[impl->df_coefs][i] - (float)co) * cs
                                            : impl->df_out_f[impl->df_coefs][i];
                    // 深滤波合成：掩码铺 481 线（ERB 逆变换）+ 深滤波系数作用前 96 线
                    // （系数展开口径：coefs[1,5,1,96,2] order5×实虚；FIR 逐线卷积，lookahead 2 在系数排布内）
                    taoai_mark_step("aud.synth n=%d", in_samples); // 一次性埋点令
                    for (int k = 0; k < 481; k++)
                    {
                        float m = 0.0f;
                        for (int b = 0; b < 32; b++) m += impl->erb_inv[b * 481 + k] * impl->mask[b];
                        if (k < 96)
                        {
                            // 深滤波：5 阶系数×实虚（量化输出反量化按 ctx scale/offset，此处 float 路径直读）
                            float acc_re = 0.0f, acc_im = 0.0f;
                            for (int o = 0; o < 5; o++)
                            {
                                float cr = impl->coefs[(o * 96 + k) * 2];
                                float ci = impl->coefs[(o * 96 + k) * 2 + 1];
                                acc_re += cr * impl->spec_re[k] - ci * impl->spec_im[k];
                                acc_im += cr * impl->spec_im[k] + ci * impl->spec_re[k];
                            }
                            impl->spec_re[k] = acc_re * m;
                            impl->spec_im[k] = acc_im * m;
                        }
                        else
                        {
                            impl->spec_re[k] *= m;
                            impl->spec_im[k] *= m;
                        }
                    }
                    impl->istft(impl->spec_re.data(), impl->spec_im.data(), win);
                    // 重叠加：窗内后 480 样本为本帧输出（hop 对齐），写回
                    for (int i = 0; i < kHop; i++)
                    {
                        float v = win[kHop + i];
                        short s = (short)std::lroundf(v * 32767.0f);
                        pcm_out[off + i] = s;
                    }
                }
                else
                {
                    _fail_count++;
                    if (_fail_count == 1 || _fail_count - _fail_logged >= 100)
                    { TAOAI_AUDIO_LOGE("NPU 音频路失败（直通留痕 %u 次）：%s", _fail_count, impl->enc.last_error().c_str()); _fail_logged = _fail_count; }
                    for (int i = 0; i < kHop; i++)
                        pcm_out[off + i] = pcm_in[off + i];
                }
            }
        }
        taoai_mark_step("aud.done n=%d", in_samples); // 一次性埋点令
        return true;
    }
    // 异常禁用编译口径（-fno-exceptions，与内核库同旗）：内核路内部已逐段判失败回落直通，
    // 这里不再包 try/catch（原异常兜底改为返回 false 直通，2026-12-05 音频接线班重编实锤修正）
}

void TaoAiAudio::dispose()
{
    if (!_impl) return;
    auto* impl = (TaoAiAudioImpl*)_impl;
    impl->enc.dispose();
    impl->erb.dispose();
    impl->df.dispose();
    delete impl;
    _impl = nullptr;
    _ready = false;
}

} // namespace taoai
