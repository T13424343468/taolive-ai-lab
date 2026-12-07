// TaoAi QNN(Hexagon NPU) 后端实现（2026-12-05 落码，老板令「NPU 移植必选项」）。
// 通路（按 QAIRT 2.26 真头文件对表重写）：dlopen libQnnSystem/libQnnHtp →
//       QnnSystemInterface_getProviders 取系统供给 → systemContextGetBinaryInfo 读上下文元数据（图名+张量规格）→
//       QnnInterface_getProviders 取后端供给 → backendCreate → contextCreateFromBinary 载量化上下文 →
//       graphRetrieve 取图 → tensorCreateGraphTensor 注册输入输出张量 → graphExecute 推理。
// 输入输出张量：float32（RGBA→RGB 平面化 + /255 归一化在栈内完成，与 ncnn 修正口径一致）；
//       布局按元数据自适应（dims[1]==3 → NCHW，dims[3]==3 → NHWC）。
// 任一步失败：置不可用并留痕，内核回落 ncnn（NPU 只加速不依赖）。
// 编译口径：TAOAI_WITH_QNN=接 QAIRT SDK 头实装；未定义=桩（init 恒 false，零开销，构建不依赖 SDK）。
#include "taoai_qnn.h"
#include "taoai_kernel.h" // 步进标记（2026-12-05 一次性埋点令：NPU 路执行前后也记账）

#include <cstring>
#include <cmath>
#include <string>
#include <vector>

#ifdef __ANDROID__
#include <dlfcn.h>
#include <android/log.h>
#define TAOAI_QNN_LOGI(...) __android_log_print(ANDROID_LOG_INFO, "TaoAiQnn", __VA_ARGS__)
#define TAOAI_QNN_LOGE(...) __android_log_print(ANDROID_LOG_ERROR, "TaoAiQnn", __VA_ARGS__)
#else
#include <cstdio>
#define TAOAI_QNN_LOGI(...) do { fprintf(stderr, "[TaoAiQnn] " __VA_ARGS__); fprintf(stderr, "\n"); } while (0)
#define TAOAI_QNN_LOGE(...) do { fprintf(stderr, "[TaoAiQnn][E] " __VA_ARGS__); fprintf(stderr, "\n"); } while (0)
#endif

#if defined(TAOAI_WITH_QNN)
// —— QAIRT SDK 实装（SDK 头路径经 CMake TAOAI_QNN_SDK 注入） ——
#include "QnnInterface.h"
#include "QnnBackend.h"
#include "QnnContext.h"
#include "QnnGraph.h"
#include "QnnTensor.h"
#include "QnnLog.h"
#include "System/QnnSystemInterface.h"
#include "System/QnnSystemContext.h"

namespace taoai {

namespace {

struct QnnImpl
{
    void* htp_lib = nullptr;
    void* htp_stub = nullptr;
    void* htp_skel = nullptr;
    void* log_lib = nullptr;
    void* sys_lib = nullptr;

    QnnInterface_t iface{};
    Qnn_LogHandle_t logger = nullptr;
    Qnn_BackendHandle_t backend = nullptr;
    Qnn_ContextHandle_t context = nullptr;
    Qnn_GraphHandle_t graph = nullptr;

    QnnSystemInterface_t sys_iface{};
    QnnSystemContext_Handle_t sys_ctx = nullptr;

    // 注册后的图张量（id 由后端在 tensorCreateGraphTensor 时分配；执行前只换数据指针）
    std::vector<Qnn_Tensor_t> in_tensors;
    std::vector<Qnn_Tensor_t> out_tensors;
    std::vector<std::vector<uint32_t>> in_dims;  // 维度数组本体（元数据指针随系统上下文释放，必须自持）
    std::vector<std::vector<uint32_t>> out_dims;
    // 逐张量名与量化参数（2026-12-05 音频缓冲契约修复：多入多出图按名对接，必须自持）
    std::vector<std::string> in_names, out_names;
    std::vector<float> in_scales, out_scales;
    std::vector<int> in_offsets, out_offsets;
    bool in_nchw = true;  // 布局：true=NCHW(dims[1]==3)，false=NHWC(dims[3]==3)
    size_t in_elems = 0;  // 单帧输入元素数（C*H*W）
    size_t out_elems = 0;
    // 量化口径（int8 上下文；float32 上下文时 in_quant=false 直通）
    bool in_quant = false, out_quant = false;
    float in_scale = 1.0f; int in_offset = 0;
    float out_scale = 1.0f; int out_offset = 0;
};

// 读元数据张量的核心规格（V1/V2 字段布局同源，按 version 分支取）
bool read_tensor_meta(const Qnn_Tensor_t& t, uint32_t* id, Qnn_TensorType_t* type,
                      Qnn_DataType_t* dtype, uint32_t* rank, const uint32_t** dims)
{
    if (t.version == QNN_TENSOR_VERSION_1)
    {
        *id = t.v1.id; *type = t.v1.type; *dtype = t.v1.dataType;
        *rank = t.v1.rank; *dims = t.v1.dimensions;
        return true;
    }
    if (t.version == QNN_TENSOR_VERSION_2)
    {
        *id = t.v2.id; *type = t.v2.type; *dtype = t.v2.dataType;
        *rank = t.v2.rank; *dims = t.v2.dimensions;
        return true;
    }
    return false;
}

} // namespace

TaoAiQnn::~TaoAiQnn() { dispose(); }

bool TaoAiQnn::init(const char* native_dir, const char* context_path)
{
    dispose();
    _last_error.clear();
    auto* impl = new QnnImpl();
    _impl = impl;

    std::string dir = native_dir ? native_dir : "";
    auto load = [&](const char* name) -> void* {
        std::string p = dir + "/" + name;
        void* h = dlopen(p.c_str(), RTLD_NOW | RTLD_LOCAL);
        if (!h) _last_error = std::string("dlopen ") + name;
        return h;
    };
    impl->log_lib = load("libQnnLog.so");       // 失败不致命（部分版本并入主库）
    impl->sys_lib = load("libQnnSystem.so");
    impl->htp_stub = load("libQnnHtpV75Stub.so");
    impl->htp_skel = load("libQnnHtpV75Skel.so");
    impl->htp_lib = load("libQnnHtp.so");
    if (!impl->htp_lib || !impl->sys_lib)
    { TAOAI_QNN_LOGE("%s", _last_error.c_str()); delete impl; _impl = nullptr; return false; }

    // —— 系统供给：读上下文二进制元数据（图名 + 输入输出张量规格） ——
    auto sys_get = (Qnn_ErrorHandle_t(*)(const QnnSystemInterface_t***, uint32_t*))
        dlsym(impl->sys_lib, "QnnSystemInterface_getProviders");
    const QnnSystemInterface_t** sys_providers = nullptr;
    uint32_t sys_num = 0;
    if (!sys_get || sys_get(&sys_providers, &sys_num) != QNN_SUCCESS || !sys_providers || sys_num == 0)
    { _last_error = "系统供给表为空"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }
    impl->sys_iface = *sys_providers[0];

    if (impl->sys_iface.v1_1.systemContextCreate(&impl->sys_ctx) != QNN_SUCCESS)
    { _last_error = "系统上下文创建失败"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }

    // 载上下文二进制（系统读元数据与后端装载共用同一份缓冲）
    FILE* f = fopen(context_path, "rb");
    if (!f) { _last_error = std::string("上下文打开失败: ") + (context_path ? context_path : ""); TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }
    fseek(f, 0, SEEK_END); long sz = ftell(f); fseek(f, 0, SEEK_SET);
    std::vector<char> buf(sz > 0 ? (size_t)sz : 0);
    if (sz <= 0 || fread(buf.data(), 1, (size_t)sz, f) != (size_t)sz)
    { fclose(f); _last_error = "上下文读短"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }
    fclose(f);

    const QnnSystemContext_BinaryInfo_t* bin_info = nullptr;
    Qnn_ContextBinarySize_t bin_info_size = 0;
    if (impl->sys_iface.v1_1.systemContextGetBinaryInfo(impl->sys_ctx, buf.data(), (uint64_t)sz,
                                                   &bin_info, &bin_info_size) != QNN_SUCCESS || !bin_info)
    { _last_error = "上下文元数据读取失败"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }

    const char* graph_name = nullptr;
    const Qnn_Tensor_t* meta_inputs = nullptr; uint32_t num_meta_inputs = 0;
    const Qnn_Tensor_t* meta_outputs = nullptr; uint32_t num_meta_outputs = 0;
    if (bin_info->version == QNN_SYSTEM_CONTEXT_BINARY_INFO_VERSION_1)
    {
        if (bin_info->contextBinaryInfoV1.numGraphs < 1 || !bin_info->contextBinaryInfoV1.graphs)
        { _last_error = "上下文无图"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }
        const auto& g = bin_info->contextBinaryInfoV1.graphs[0].graphInfoV1;
        graph_name = g.graphName;
        meta_inputs = g.graphInputs; num_meta_inputs = g.numGraphInputs;
        meta_outputs = g.graphOutputs; num_meta_outputs = g.numGraphOutputs;
    }
    else if (bin_info->version == QNN_SYSTEM_CONTEXT_BINARY_INFO_VERSION_2)
    {
        if (bin_info->contextBinaryInfoV2.numGraphs < 1 || !bin_info->contextBinaryInfoV2.graphs)
        { _last_error = "上下文无图"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }
        const auto& g = bin_info->contextBinaryInfoV2.graphs[0].graphInfoV2;
        graph_name = g.graphName;
        meta_inputs = g.graphInputs; num_meta_inputs = g.numGraphInputs;
        meta_outputs = g.graphOutputs; num_meta_outputs = g.numGraphOutputs;
    }
    else
    { _last_error = "上下文元数据版本不识别"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }

    // —— 后端供给：HTP ——
    const QnnInterface_t** providers = nullptr;
    uint32_t num_providers = 0;
    auto if_get = (Qnn_ErrorHandle_t(*)(const QnnInterface_t***, uint32_t*))
        dlsym(impl->htp_lib, "QnnInterface_getProviders");
    if (!if_get || if_get(&providers, &num_providers) != QNN_SUCCESS || !providers || num_providers == 0)
    { _last_error = "后端供给表为空"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }
    impl->iface = *providers[0];  // libQnnHtp 单供给，取首个（示例同口径按版本匹配）

    // 日志（失败不致命）
    if (impl->iface.v2_19.logCreate)
        impl->iface.v2_19.logCreate(
            [](const char* fmt, QnnLog_Level_t level, uint64_t ts, va_list ap) { (void)fmt; (void)level; (void)ts; (void)ap; },
            QNN_LOG_LEVEL_ERROR, &impl->logger);

    // 建后端
    if (impl->iface.v2_19.backendCreate(impl->logger, nullptr, &impl->backend) != QNN_SUCCESS)
    { _last_error = "后端创建失败"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }

    // 载量化上下文二进制
    if (impl->iface.v2_19.contextCreateFromBinary(impl->backend, nullptr, nullptr, buf.data(), (uint32_t)sz,
                                            &impl->context, nullptr) != QNN_SUCCESS)
    { _last_error = "上下文装载失败"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }

    // 取图（图名以元数据为准）
    if (impl->iface.v2_19.graphRetrieve(impl->context, graph_name, &impl->graph) != QNN_SUCCESS)
    { _last_error = "取图失败"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }

    // 注册输入输出张量（id 由后端分配；维度数组自持；memType=RAW 客户端缓冲）
    auto register_tensors = [&](const Qnn_Tensor_t* metas, uint32_t n, std::vector<Qnn_Tensor_t>& out,
                                std::vector<std::vector<uint32_t>>& dims_store) -> bool {
        out.resize(n);
        dims_store.resize(n);
        for (uint32_t i = 0; i < n; i++)
        {
            uint32_t id = 0, rank = 0; Qnn_TensorType_t type = QNN_TENSOR_TYPE_UNDEFINED;
            Qnn_DataType_t dtype = QNN_DATATYPE_UNDEFINED; const uint32_t* dims_ptr = nullptr;
            if (!read_tensor_meta(metas[i], &id, &type, &dtype, &rank, &dims_ptr))
            { _last_error = "张量元数据版本不识别"; return false; }
            Qnn_Tensor_t t{};
            if (metas[i].version == QNN_TENSOR_VERSION_1) { t.version = QNN_TENSOR_VERSION_1; t.v1 = metas[i].v1; }
            else { t.version = QNN_TENSOR_VERSION_2; t.v2 = metas[i].v2; }
            dims_store[i].assign(dims_ptr, dims_ptr + rank);
            if (t.version == QNN_TENSOR_VERSION_1)
            {
                t.v1.memType = QNN_TENSORMEMTYPE_RAW;
                t.v1.clientBuf = {nullptr, 0};
                t.v1.dimensions = dims_store[i].data();
            }
            else
            {
                t.v2.memType = QNN_TENSORMEMTYPE_RAW;
                t.v2.clientBuf = {nullptr, 0};
                t.v2.dimensions = dims_store[i].data();
            }
            if (impl->iface.v2_19.tensorCreateGraphTensor(impl->graph, &t) != QNN_SUCCESS)
            { _last_error = "张量注册失败"; return false; }
            out[i] = t;  // 注册后 id 已由后端回填
        }
        return true;
    };
    if (!register_tensors(meta_inputs, num_meta_inputs, impl->in_tensors, impl->in_dims) ||
        !register_tensors(meta_outputs, num_meta_outputs, impl->out_tensors, impl->out_dims))
    { TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }

    // 逐张量名与量化参数自持（2026-12-05 音频缓冲契约修复：多入多出图按名对接）
    auto fill_tensor_names = [&](std::vector<Qnn_Tensor_t>& ts, std::vector<std::string>& names,
                                 std::vector<float>& scales, std::vector<int>& offsets) {
        names.resize(ts.size());
        scales.assign(ts.size(), 1.0f);
        offsets.assign(ts.size(), 0);
        for (size_t i = 0; i < ts.size(); i++)
        {
            const char* nm = (ts[i].version == QNN_TENSOR_VERSION_1) ? ts[i].v1.name : ts[i].v2.name;
            names[i] = nm ? nm : "";
            uint32_t id; Qnn_TensorType_t ty; Qnn_DataType_t dt; uint32_t rank; const uint32_t* d;
            if (read_tensor_meta(ts[i], &id, &ty, &dt, &rank, &d) && dt == QNN_DATATYPE_UFIXED_POINT_8)
            {
                const Qnn_QuantizeParams_t& qp = (ts[i].version == QNN_TENSOR_VERSION_1)
                    ? ts[i].v1.quantizeParams : ts[i].v2.quantizeParams;
                if (qp.quantizationEncoding == QNN_QUANTIZATION_ENCODING_SCALE_OFFSET &&
                    qp.scaleOffsetEncoding.scale > 0.f)
                {
                    scales[i] = qp.scaleOffsetEncoding.scale;
                    offsets[i] = qp.scaleOffsetEncoding.offset;
                }
            }
        }
    };
    fill_tensor_names(impl->in_tensors, impl->in_names, impl->in_scales, impl->in_offsets);
    fill_tensor_names(impl->out_tensors, impl->out_names, impl->out_scales, impl->out_offsets);

    // 布局与元素数（按输入元数据判：dims[1]==3 → NCHW，dims[3]==3 → NHWC）；
    // 量化口径：UFIXED_POINT_8 读 scale/offset（real=(q-offset)*scale），FLOAT_32 直通。
    {
        uint32_t id, rank; Qnn_TensorType_t ty; Qnn_DataType_t dt; const uint32_t* d;
        read_tensor_meta(impl->in_tensors[0], &id, &ty, &dt, &rank, &d);
        if (dt != QNN_DATATYPE_FLOAT_32 && dt != QNN_DATATYPE_UFIXED_POINT_8)
        { _last_error = "输入张量类型不识别（非 float32/uint8）"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }
        impl->in_quant = (dt == QNN_DATATYPE_UFIXED_POINT_8);
        impl->in_nchw = (rank >= 4 && d[1] == 3);
        size_t c = impl->in_nchw ? d[1] : d[3];
        size_t hh = impl->in_nchw ? d[2] : d[1];
        size_t ww = impl->in_nchw ? d[3] : d[2];
        impl->in_elems = c * hh * ww;
        if (impl->in_quant)
        {
            const Qnn_QuantizeParams_t& qp = (impl->in_tensors[0].version == QNN_TENSOR_VERSION_1)
                ? impl->in_tensors[0].v1.quantizeParams : impl->in_tensors[0].v2.quantizeParams;
            if (qp.quantizationEncoding != QNN_QUANTIZATION_ENCODING_SCALE_OFFSET || qp.scaleOffsetEncoding.scale <= 0.f)
            { _last_error = "输入量化参数缺失"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }
            impl->in_scale = qp.scaleOffsetEncoding.scale;
            impl->in_offset = qp.scaleOffsetEncoding.offset;
        }
        read_tensor_meta(impl->out_tensors[0], &id, &ty, &dt, &rank, &d);
        if (dt != QNN_DATATYPE_FLOAT_32 && dt != QNN_DATATYPE_UFIXED_POINT_8)
        { _last_error = "输出张量类型不识别（非 float32/uint8）"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }
        impl->out_quant = (dt == QNN_DATATYPE_UFIXED_POINT_8);
        if (impl->out_quant)
        {
            const Qnn_QuantizeParams_t& qp = (impl->out_tensors[0].version == QNN_TENSOR_VERSION_1)
                ? impl->out_tensors[0].v1.quantizeParams : impl->out_tensors[0].v2.quantizeParams;
            if (qp.quantizationEncoding != QNN_QUANTIZATION_ENCODING_SCALE_OFFSET || qp.scaleOffsetEncoding.scale <= 0.f)
            { _last_error = "输出量化参数缺失"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); dispose(); return false; }
            impl->out_scale = qp.scaleOffsetEncoding.scale;
            impl->out_offset = qp.scaleOffsetEncoding.offset;
        }
        size_t oc = (rank >= 4) ? ((d[1] == 3) ? d[1] : d[3]) : 3;
        size_t oh = (rank >= 4) ? ((d[1] == 3) ? d[2] : d[1]) : 0;
        size_t ow = (rank >= 4) ? ((d[1] == 3) ? d[3] : d[2]) : 0;
        impl->out_elems = oc * oh * ow;
        TAOAI_QNN_LOGI("NPU 通路就绪（图=%s，输入 %ux%ux%u %s%s，输出 %zux%zux%zu）",
                       graph_name ? graph_name : "?", (unsigned)c, (unsigned)hh, (unsigned)ww,
                       impl->in_nchw ? "NCHW" : "NHWC", impl->in_quant ? " int8量化" : " float32",
                       oc, oh, ow);
    }

    _ready = true;
    return true;
}

bool TaoAiQnn::super_resolution(const unsigned char* rgba, int w, int h,
                                unsigned char* out_rgba, int out_w, int out_h)
{
    if (!_ready) return false;
    auto* impl = (QnnImpl*)_impl;
    if (w < 1 || h < 1 || !rgba || !out_rgba) return false;
    // 尺寸守卫：上下文固定 256x256→512x512，尺寸不符直接拒（防缓冲越界，调用方回落 ncnn）
    if ((size_t)w * h * 3 != impl->in_elems || (size_t)out_w * out_h * 3 != impl->out_elems)
    { _last_error = "NPU 输入输出尺寸与上下文不符"; return false; }
    taoai_mark_step("npu.enter %dx%d->%dx%d q=%d", w, h, out_w, out_h, (int)impl->in_quant); // 一次性埋点令

    // 输入缓冲：量化=uint8，float32=float。RGBA→RGB 平面化 + /255 归一化。
    std::vector<float> in_f;
    std::vector<unsigned char> in_q;
    void* in_data = nullptr;
    size_t plane = (size_t)w * h;
    if (impl->in_quant)
    {
        in_q.resize(impl->in_elems);
        auto q8 = [&](float v) -> unsigned char {
            int q = (int)lroundf(v / impl->in_scale) + impl->in_offset;
            return (unsigned char)(q < 0 ? 0 : (q > 255 ? 255 : q));
        };
        if (impl->in_nchw)
        {
            for (size_t i = 0; i < plane; i++)
            {
                in_q[i] = q8(rgba[i * 4 + 0] / 255.0f);
                in_q[plane + i] = q8(rgba[i * 4 + 1] / 255.0f);
                in_q[2 * plane + i] = q8(rgba[i * 4 + 2] / 255.0f);
            }
        }
        else
        {
            for (size_t i = 0; i < plane; i++)
            {
                in_q[i * 3 + 0] = q8(rgba[i * 4 + 0] / 255.0f);
                in_q[i * 3 + 1] = q8(rgba[i * 4 + 1] / 255.0f);
                in_q[i * 3 + 2] = q8(rgba[i * 4 + 2] / 255.0f);
            }
        }
        in_data = in_q.data();
    }
    else
    {
        in_f.resize(impl->in_elems);
        if (impl->in_nchw)
        {
            for (size_t i = 0; i < plane; i++)
            {
                in_f[i] = rgba[i * 4 + 0] / 255.0f;
                in_f[plane + i] = rgba[i * 4 + 1] / 255.0f;
                in_f[2 * plane + i] = rgba[i * 4 + 2] / 255.0f;
            }
        }
        else
        {
            for (size_t i = 0; i < plane; i++)
            {
                in_f[i * 3 + 0] = rgba[i * 4 + 0] / 255.0f;
                in_f[i * 3 + 1] = rgba[i * 4 + 1] / 255.0f;
                in_f[i * 3 + 2] = rgba[i * 4 + 2] / 255.0f;
            }
        }
        in_data = in_f.data();
    }
    std::vector<float> out_f;
    std::vector<unsigned char> out_q;
    void* out_data = nullptr;
    if (impl->out_quant) { out_q.resize(impl->out_elems); out_data = out_q.data(); }
    else { out_f.resize(impl->out_elems); out_data = out_f.data(); }

    // 挂客户端缓冲（拷贝注册张量结构，只换数据指针；id 保持后端分配值）
    std::vector<Qnn_Tensor_t> ins = impl->in_tensors;
    std::vector<Qnn_Tensor_t> outs = impl->out_tensors;
    for (auto& t : ins)
    {
        if (t.version == QNN_TENSOR_VERSION_1) { t.v1.clientBuf.data = in_data; t.v1.clientBuf.dataSize = impl->in_elems * (impl->in_quant ? 1 : 4); }
        else { t.v2.clientBuf.data = in_data; t.v2.clientBuf.dataSize = impl->in_elems * (impl->in_quant ? 1 : 4); }
    }
    for (auto& t : outs)
    {
        if (t.version == QNN_TENSOR_VERSION_1) { t.v1.clientBuf.data = out_data; t.v1.clientBuf.dataSize = impl->out_elems * (impl->out_quant ? 1 : 4); }
        else { t.v2.clientBuf.data = out_data; t.v2.clientBuf.dataSize = impl->out_elems * (impl->out_quant ? 1 : 4); }
    }

    taoai_mark_step("npu.exec %dx%d", w, h); // 一次性埋点令
    if (impl->iface.v2_19.graphExecute(impl->graph, ins.data(), (uint32_t)ins.size(),
                                 outs.data(), (uint32_t)outs.size(), nullptr, nullptr) != QNN_SUCCESS)
    { _last_error = "NPU 执行失败"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); return false; }
    taoai_mark_step("npu.exec.done %dx%d", out_w, out_h);

    // →RGBA（0-255，钳位；量化输出反量化 real=(q-offset)*scale）
    size_t out_plane = (size_t)out_w * out_h;
    bool out_nchw = impl->in_nchw;  // 输出布局与输入同侧（通道位次一致）
    auto clamp8 = [](float v) -> unsigned char {
        int x = (int)(v * 255.0f + 0.5f);
        return (unsigned char)(x < 0 ? 0 : (x > 255 ? 255 : x));
    };
    auto deq = [&](size_t idx) -> float {
        return impl->out_quant ? ((float)out_q[idx] - (float)impl->out_offset) * impl->out_scale : out_f[idx];
    };
    for (size_t i = 0; i < out_plane; i++)
    {
        if (out_nchw)
        {
            out_rgba[i * 4 + 0] = clamp8(deq(i));
            out_rgba[i * 4 + 1] = clamp8(deq(out_plane + i));
            out_rgba[i * 4 + 2] = clamp8(deq(2 * out_plane + i));
        }
        else
        {
            out_rgba[i * 4 + 0] = clamp8(deq(i * 3 + 0));
            out_rgba[i * 4 + 1] = clamp8(deq(i * 3 + 1));
            out_rgba[i * 4 + 2] = clamp8(deq(i * 3 + 2));
        }
        out_rgba[i * 4 + 3] = 255;
    }
    taoai_mark_step("npu.pack.done %dx%d", out_w, out_h); // 一次性埋点令
    return true;
}

int TaoAiQnn::out_ratio() const
{
    if (!_ready) return 0;
    auto* impl = (QnnImpl*)_impl;
    if (impl->in_elems == 0 || impl->out_elems == 0) return 0;
    // 倍率=输出边/输入边（元素数比开方：256²·3→512²·3 = 2x）
    return (int)lround(std::sqrt((double)impl->out_elems / (double)impl->in_elems));
}

// —— 通用执行口（2026-12-05 音频接线班）：多输入多输出直连 graphExecute ——
// 桩实现（未接 SDK）恒 false；实装按注册张量挂调用方缓冲后执行。
bool TaoAiQnn::execute_raw(void* const* in_bufs, uint32_t num_in, void* const* out_bufs, uint32_t num_out)
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) { _last_error = "未就绪"; return false; }
    auto* impl = (QnnImpl*)_impl;
    if (num_in != (uint32_t)impl->in_tensors.size() || num_out != (uint32_t)impl->out_tensors.size())
    { _last_error = "执行口缓冲数与上下文不符"; return false; }
    // 空指针闸（2026-12-05 音频缓冲契约修复）：任何一路缓冲为空即拒——空指针挂图=未定义行为
    for (uint32_t i = 0; i < num_in; i++)
        if (!in_bufs || !in_bufs[i]) { _last_error = "执行口输入缓冲为空"; return false; }
    for (uint32_t i = 0; i < num_out; i++)
        if (!out_bufs || !out_bufs[i]) { _last_error = "执行口输出缓冲为空"; return false; }
    // 挂客户端缓冲（拷贝注册张量结构，只换数据指针；id 保持后端分配值）
    std::vector<Qnn_Tensor_t> ins = impl->in_tensors;
    std::vector<Qnn_Tensor_t> outs = impl->out_tensors;
    for (uint32_t i = 0; i < num_in; i++)
    {
        if (ins[i].version == QNN_TENSOR_VERSION_1) ins[i].v1.clientBuf.data = in_bufs[i];
        else ins[i].v2.clientBuf.data = in_bufs[i];
    }
    for (uint32_t i = 0; i < num_out; i++)
    {
        if (outs[i].version == QNN_TENSOR_VERSION_1) outs[i].v1.clientBuf.data = out_bufs[i];
        else outs[i].v2.clientBuf.data = out_bufs[i];
    }
    if (impl->iface.v2_19.graphExecute(impl->graph, ins.data(), (uint32_t)ins.size(),
                                 outs.data(), (uint32_t)outs.size(), nullptr, nullptr) != QNN_SUCCESS)
    { _last_error = "NPU 执行失败"; TAOAI_QNN_LOGE("%s", _last_error.c_str()); return false; }
    return true;
#else
    (void)in_bufs; (void)num_in; (void)out_bufs; (void)num_out;
    _last_error = "QNN 未接 SDK（桩）";
    return false;
#endif
}

size_t TaoAiQnn::in_elems() const
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) return 0;
    auto* impl = (QnnImpl*)_impl;
    size_t total = 0;
    for (size_t i = 0; i < impl->in_dims.size(); i++)
    {
        size_t n = 1;
        for (uint32_t d : impl->in_dims[i]) n *= d;
        total += n;
    }
    return total;
#else
    return 0;
#endif
}

size_t TaoAiQnn::out_elems() const
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) return 0;
    auto* impl = (QnnImpl*)_impl;
    size_t total = 0;
    for (size_t i = 0; i < impl->out_dims.size(); i++)
    {
        size_t n = 1;
        for (uint32_t d : impl->out_dims[i]) n *= d;
        total += n;
    }
    return total;
#else
    return 0;
#endif
}

uint32_t TaoAiQnn::num_inputs() const
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) return 0;
    auto* impl = (QnnImpl*)_impl;
    return (uint32_t)impl->in_tensors.size();
#else
    return 0;
#endif
}

// —— 逐张量规格口（2026-12-05 音频缓冲契约修复）——
size_t TaoAiQnn::in_elems_at(uint32_t idx) const
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) return 0;
    auto* impl = (QnnImpl*)_impl;
    if (idx >= impl->in_dims.size()) return 0;
    size_t n = 1;
    for (uint32_t d : impl->in_dims[idx]) n *= d;
    return n;
#else
    (void)idx; return 0;
#endif
}

size_t TaoAiQnn::out_elems_at(uint32_t idx) const
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) return 0;
    auto* impl = (QnnImpl*)_impl;
    if (idx >= impl->out_dims.size()) return 0;
    size_t n = 1;
    for (uint32_t d : impl->out_dims[idx]) n *= d;
    return n;
#else
    (void)idx; return 0;
#endif
}

const char* TaoAiQnn::in_name(uint32_t idx) const
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) return nullptr;
    auto* impl = (QnnImpl*)_impl;
    return idx < impl->in_names.size() ? impl->in_names[idx].c_str() : nullptr;
#else
    (void)idx; return nullptr;
#endif
}

const char* TaoAiQnn::out_name(uint32_t idx) const
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) return nullptr;
    auto* impl = (QnnImpl*)_impl;
    return idx < impl->out_names.size() ? impl->out_names[idx].c_str() : nullptr;
#else
    (void)idx; return nullptr;
#endif
}

bool TaoAiQnn::in_quant_at(uint32_t idx, float* scale, int* offset) const
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) return false;
    auto* impl = (QnnImpl*)_impl;
    if (idx >= impl->in_names.size()) return false;
    uint32_t id; Qnn_TensorType_t ty; Qnn_DataType_t dt; uint32_t rank; const uint32_t* d;
    if (!read_tensor_meta(impl->in_tensors[idx], &id, &ty, &dt, &rank, &d) ||
        dt != QNN_DATATYPE_UFIXED_POINT_8) return false;
    if (scale) *scale = impl->in_scales[idx];
    if (offset) *offset = impl->in_offsets[idx];
    return true;
#else
    (void)idx; (void)scale; (void)offset; return false;
#endif
}

bool TaoAiQnn::out_quant_at(uint32_t idx, float* scale, int* offset) const
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) return false;
    auto* impl = (QnnImpl*)_impl;
    if (idx >= impl->out_names.size()) return false;
    uint32_t id; Qnn_TensorType_t ty; Qnn_DataType_t dt; uint32_t rank; const uint32_t* d;
    if (!read_tensor_meta(impl->out_tensors[idx], &id, &ty, &dt, &rank, &d) ||
        dt != QNN_DATATYPE_UFIXED_POINT_8) return false;
    if (scale) *scale = impl->out_scales[idx];
    if (offset) *offset = impl->out_offsets[idx];
    return true;
#else
    (void)idx; (void)scale; (void)offset; return false;
#endif
}

uint32_t TaoAiQnn::num_outputs() const
{
#ifdef TAOAI_WITH_QNN
    if (!_ready) return 0;
    auto* impl = (QnnImpl*)_impl;
    return (uint32_t)impl->out_tensors.size();
#else
    return 0;
#endif
}

void TaoAiQnn::dispose()
{
    if (!_impl) return;
    auto* impl = (QnnImpl*)_impl;
    if (impl->iface.v2_19.contextFree && impl->context) impl->iface.v2_19.contextFree(impl->context, nullptr);
    if (impl->iface.v2_19.backendFree && impl->backend) impl->iface.v2_19.backendFree(impl->backend);
    if (impl->iface.v2_19.logFree && impl->logger) impl->iface.v2_19.logFree(impl->logger);
    if (impl->sys_iface.v1_1.systemContextFree && impl->sys_ctx) impl->sys_iface.v1_1.systemContextFree(impl->sys_ctx);
    if (impl->htp_lib) dlclose(impl->htp_lib);
    if (impl->htp_stub) dlclose(impl->htp_stub);
    if (impl->htp_skel) dlclose(impl->htp_skel);
    if (impl->sys_lib) dlclose(impl->sys_lib);
    if (impl->log_lib) dlclose(impl->log_lib);
    delete impl;
    _impl = nullptr;
    _ready = false;
}

} // namespace taoai

#else
// —— 桩实现（未接 SDK：恒不可用，内核自动走 ncnn 路径，零行为差异） ——
namespace taoai {

TaoAiQnn::~TaoAiQnn() = default;

bool TaoAiQnn::init(const char*, const char*)
{
    _last_error = "QNN 未接 SDK（桩）";
    return false;
}

bool TaoAiQnn::super_resolution(const unsigned char*, int, int, unsigned char*, int, int)
{
    return false;
}

int TaoAiQnn::out_ratio() const
{
    return 0;
}

void TaoAiQnn::dispose() {}

} // namespace taoai
#endif // TAOAI_WITH_QNN
