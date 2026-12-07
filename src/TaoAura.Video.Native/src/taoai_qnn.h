// TaoAi QNN(Hexagon NPU) 后端包装（老板 2026-12-05 令「NPU 移植列为必选项」）：
// dlopen 运行库 → 建后端 → 载量化上下文 → 执行图；任一步失败即置不可用，
// 内核回落 ncnn GPU/CPU 路径（回落不劣化，NPU 只做加速不做依赖）。
// 模型：SPAN 2x 超分，QAIRT 工具链量化编译的 HTP v75 上下文二进制（SM8650=8Gen3=v75）。
#ifndef TAOAI_QNN_H
#define TAOAI_QNN_H

#include <cstdint>
#include <string>

namespace taoai {

class TaoAiQnn
{
public:
    TaoAiQnn() = default;
    ~TaoAiQnn();

    /// <summary>初始化 NPU 通路：native_dir=运行库目录（libQnnHtp*.so 所在），
    /// context_path=量化上下文二进制（随包 assets 释放到 files 后传入）。成功后 ready()=true。</summary>
    bool init(const char* native_dir, const char* context_path);

    bool ready() const { return _ready; }

    /// <summary>上下文实际上采样倍率（输出边/输入边，span2x 上下文=2）。未就绪返回 0。
    /// 内核据此决定 NPU 是否接管 SR：管线 4x 口径只接 4x 上下文（2026-12-05 真机实锤：
    /// span2x 上下文被内核按 4x 传参，尺寸守卫恒拒=每帧空转回落，NPU 通路从未真正生效）。</summary>
    int out_ratio() const;

    /// <summary>NPU 超分一帧：RGBA(0-255) 输入 → 上下文倍率 RGBA 输出（输出缓冲按 out_w*out_h 预分配，
    /// 尺寸须与上下文规格一致，不符即拒）。失败返回 false（调用方回落 ncnn 路径，不吞帧）。</summary>
    bool super_resolution(const unsigned char* rgba, int w, int h,
                          unsigned char* out_rgba, int out_w, int out_h);

    /// <summary>通用执行口（2026-12-05 音频接线班）：按上下文元数据直连 graphExecute，
    /// 输入输出缓冲由调用方按元数据规格预分配（元素数经 io_elems() 查询）。
    /// 音频三图（enc/erb_dec/df_dec）多输入多输出直连用；视频 RGBA 路仍走 super_resolution 不受影响。
    /// in_bufs/out_bufs 数量须与上下文输入输出数一致；失败返回 false 留痕。</summary>
    bool execute_raw(void* const* in_bufs, uint32_t num_in, void* const* out_bufs, uint32_t num_out);

    /// <summary>上下文输入元素数（按元数据全输入张量元素数和；未就绪返回 0）。</summary>
    size_t in_elems() const;

    // —— 逐张量规格口（2026-12-05 音频缓冲契约修复）：多入多出图按名字+逐张量元素数对接，
    // 不再按硬编码下标猜顺序（enc 实测元数据序=c0,e0,e1,e2,e3,emb,lsnr，硬编码全错=踩堆元凶）。
    /// <summary>第 idx 个输入张量元素数（越界返回 0）。</summary>
    size_t in_elems_at(uint32_t idx) const;
    /// <summary>第 idx 个输出张量元素数（越界返回 0）。</summary>
    size_t out_elems_at(uint32_t idx) const;
    /// <summary>第 idx 个输入张量名（越界返回 nullptr；指针随实例存活）。</summary>
    const char* in_name(uint32_t idx) const;
    /// <summary>第 idx 个输出张量名（越界返回 nullptr；指针随实例存活）。</summary>
    const char* out_name(uint32_t idx) const;
    /// <summary>第 idx 个输入张量量化参数（UFIXED_POINT_8：real=(q-offset)*scale）；非量化返回 false。</summary>
    bool in_quant_at(uint32_t idx, float* scale, int* offset) const;
    /// <summary>第 idx 个输出张量量化参数（UFIXED_POINT_8：real=(q-offset)*scale）；非量化返回 false。</summary>
    bool out_quant_at(uint32_t idx, float* scale, int* offset) const;

    /// <summary>上下文输出元素数（按元数据全输出张量元素数和；未就绪返回 0）。</summary>
    size_t out_elems() const;

    /// <summary>上下文输入张量数（未就绪返回 0）。</summary>
    uint32_t num_inputs() const;

    /// <summary>上下文输出张量数（未就绪返回 0）。</summary>
    uint32_t num_outputs() const;

    void dispose();

    /// <summary>最近一次失败原因（日志留痕用；老板令「失败必留痕」）。</summary>
    const std::string& last_error() const { return _last_error; }

private:
    bool _ready = false;
    std::string _last_error;
    // 实现细节藏 .cpp（QNN 句柄经 void* 持有，头文件不引 QNN 头，宿主编译不依赖 SDK）
    void* _impl = nullptr;
};

} // namespace taoai

#endif // TAOAI_QNN_H
