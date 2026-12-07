// TaoAi 音频站（2026-12-05 音频接线班，老板令「全部落完」）：
// DeepFilterNet3 QNN 上下文三件（enc/erb_dec/df_dec，8bit 量化，T=1 逐帧流式）接入。
// 信号链：48kHz 16bit PCM → STFT(960窗/480hop/Vorbis) → ERB 特征+归一化 → NPU 三图推理
//        → 深滤波合成 → iSTFT → PCM。STFT/iSTFT 属信号处理留 DSP（不违 CPU 令），NPU 只跑神经网络。
// 铁闸：进出样本数严格一致（防累积漂移，老板令）；不一致即报错降级直通。
// 失败留痕：NPU 路失败回落直通（不吞帧不劣化），首失败+每 100 次落日志（对齐视频路口径）。
#ifndef TAOAI_AUDIO_H
#define TAOAI_AUDIO_H

#include <cstdint>
#include <string>

namespace taoai {

class TaoAiAudio
{
public:
    /// <summary>算法延迟（样本数）：DFN3 3 跳 × 480 hop = 1440 样本 = 32ms@48kHz。
    /// 调用方据此做音画同步补偿（一次性常数校准，老板令「固定偏移补偿」）。</summary>
    static constexpr int kAlgoDelaySamples = 1440;
    static constexpr int kHop = 480;          // STFT hop（10.67ms@48kHz）
    static constexpr int kFft = 960;          // STFT 窗长（实 FFT）
    static constexpr int kBins = 481;         // 谱线数（960/2+1）
    static constexpr int kDfBins = 96;        // 深滤波频线（前 96）
    static constexpr int kErbBands = 32;      // ERB 频带数
    static constexpr int kSampleRate = 48000; // 全频带口径

    TaoAiAudio() = default;
    ~TaoAiAudio();

    TaoAiAudio(const TaoAiAudio&) = delete;
    TaoAiAudio& operator=(const TaoAiAudio&) = delete;

    /// <summary>装载：native_dir=QNN 运行库目录；ctx_dir=三件上下文所在目录（可配置资产位，
    /// 真机复验后按 SoC 换目录）；aux_path=辅助矩阵文件（ERB 正逆 481x32/32x481 + Vorbis 窗 960，
    /// 小端 float32 依序；soniqo 仓 deepfilter-auxiliary.bin 同格式，或按契约自生成）。
    /// 成功后 ready()=true；失败留痕 ready()=false（调用方直通）。</summary>
    bool init(const char* native_dir, const char* ctx_dir, const char* aux_path);

    bool ready() const { return _ready; }

    /// <summary>降噪一帧：16bit 交错立体声（或单声道 n 通道）输入 → 同规格输出。
    /// 铁闸：输出样本数必须=输入样本数（in_samples），内核侧强校验；不符即拒（调用方降级直通）。
    /// 失败返回 false（不吞帧，调用方直通），留痕。</summary>
    bool process(const short* pcm_in, int in_samples, int channels, short* pcm_out);

    /// <summary>开关直通口径：增强关时不进本类，零开销（C# 侧保证不调用）。</summary>
    void dispose();

    const std::string& last_error() const { return _last_error; }
    unsigned fail_count() const { return _fail_count; }

private:
    bool _ready = false;
    std::string _last_error;
    unsigned _fail_count = 0;
    unsigned _fail_logged = 0;   // 已落日志失败数（首失败+每 100 次口径）
    void* _impl = nullptr;       // 实现细节藏 .cpp（QNN 句柄经 void* 持有，头文件不引 QNN 头）
};

} // namespace taoai

#endif // TAOAI_AUDIO_H
