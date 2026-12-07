/*
 * taoframe.c — 轻量档取帧识别·电脑端原生取帧件（老板 2026-12-04 15:4x 拍板「原生解码取帧」）。
 *
 * 定位：Media Foundation Source Reader 独立读流通道——只拿网址自开一条流取两帧即关，
 * 与播放管线零共享（不碰播放/画面/声音/换台）；网络卡死只挂本调用，超时由壳层管，
 * 播放无感。DLL 缺失/加载失败时调用侧关识别站，播放不受影响（taoai 同款口径）。
 *
 * 导出：
 *   int   taoframe_grab(const wchar_t* url, int* outW, int* outH,
 *                       unsigned char** outA, long long* ptsA,
 *                       unsigned char** outB, long long* ptsB);
 *         成功返回 0；outA/outB 为 BGRA 像素（w*h*4 字节，malloc 分配，taoframe_free 释放）。
 *         双帧口径：第一帧 A 起算，继续读到时间戳 ≥ A+1.0 秒取 B（上限 15 秒/240 帧），
 *         流提前结束则用末帧兜底；两帧间格式变化即弃（宁缺毋滥）。
 *   void  taoframe_free(void* p);
 *
 * 构建：x86_64-w64-mingw32-gcc -O2 -shared -o taoframe.dll taoframe.c
 *       -lmfplat -lmfreadwrite -lmfuuid -lole32
 */

#include <windows.h>
#include <objbase.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mfreadwrite.h>
#include <initguid.h>
#include <wchar.h>
#include <stdlib.h>

/* 输出像素格式：RGB32（BGRA，字节序读作 0xAARRGGBB，与安卓端 GetPixels 同口径） */
static const GUID s_VideoMajor = { 0x73646976, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 } }; /* MFMediaType_Video */
static const GUID s_Rgb32 = { 0x00000016, 0x0000, 0x0010, { 0x80, 0x00, 0x00, 0xAA, 0x00, 0x38, 0x9B, 0x71 } };      /* MFVideoFormat_RGB32 */
static const GUID s_FrameSize = { 0x1652c33d, 0xd6b2, 0x4012, { 0xb8, 0x34, 0x72, 0x03, 0x08, 0x49, 0x2c, 0xb4 } }; /* MF_MT_FRAME_SIZE */

/* 取一帧样本：成功返回 S_OK 并交出 sample（调用方负责释放）；流结束返回 1；失败返回负值 */
static HRESULT ReadOneFrame(IMFSourceReader* reader, IMFSample** outSample, long long* outPts, DWORD* outFlags)
{
    *outSample = NULL;
    DWORD actualIndex = 0; /* mingw 头文件多一个 actualindex 出参，实流索引不关心 */
    HRESULT hr = reader->lpVtbl->ReadSample(reader, (DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, 0,
                                            &actualIndex, outFlags, outPts, outSample);
    if (FAILED(hr)) return hr;
    if (*outSample == NULL) return 1; /* 流结束/格式跳变等：无样本 */
    return S_OK;
}

/* 样本 → 连续 BGRA 缓冲（malloc，调用方 free）；返回像素数或负错误 */
static long SampleToPixels(IMFSample* sample, unsigned char** outBuf)
{
    *outBuf = NULL;
    IMFMediaBuffer* contiguous = NULL;
    IMFMediaBuffer* buf = NULL;
    BYTE* data = NULL;
    DWORD dataLen = 0;
    long result = -1;

    /* mingw 头：ConvertToContiguousBuffer 出参是 IMFMediaBuffer*，直接就是可 Lock 的连续缓冲 */
    HRESULT hr = sample->lpVtbl->ConvertToContiguousBuffer(sample, &contiguous);
    if (FAILED(hr)) return -2;
    buf = contiguous;
    contiguous = NULL; /* 所有权移交 buf，统一在 done 处 Release */
    hr = buf->lpVtbl->Lock(buf, &data, NULL, &dataLen);
    if (FAILED(hr)) { result = -4; goto done; }
    *outBuf = (unsigned char*)malloc(dataLen);
    if (*outBuf == NULL) { result = -5; goto unlock; }
    memcpy(*outBuf, data, dataLen);
    result = (long)dataLen;
unlock:
    buf->lpVtbl->Unlock(buf);
done:
    if (buf) buf->lpVtbl->Release(buf);
    if (contiguous) contiguous->lpVtbl->Release(contiguous);
    return result;
}

/* 从媒体类型读帧宽高（MF_MT_FRAME_SIZE：高 32 位宽、低 32 位高） */
static HRESULT GetFrameSize(IMFSourceReader* reader, UINT32* outW, UINT32* outH)
{
    IMFMediaType* type = NULL;
    HRESULT hr = reader->lpVtbl->GetCurrentMediaType(reader, (DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, &type);
    if (FAILED(hr)) return hr;
    UINT64 packed = 0;
    hr = type->lpVtbl->GetUINT64(type, &s_FrameSize, &packed);
    if (SUCCEEDED(hr)) { *outW = (UINT32)(packed >> 32); *outH = (UINT32)(packed & 0xFFFFFFFF); }
    type->lpVtbl->Release(type);
    return hr;
}

__declspec(dllexport) int __cdecl taoframe_grab(const wchar_t* url, int* outW, int* outH,
                                                unsigned char** outA, long long* ptsA,
                                                unsigned char** outB, long long* ptsB)
{
    *outW = 0; *outH = 0; *outA = NULL; *outB = NULL; *ptsA = 0; *ptsB = 0;
    if (url == NULL || url[0] == 0) return -10;

    HRESULT hr = CoInitializeEx(NULL, COINIT_MULTITHREADED);
    BOOL comInit = SUCCEEDED(hr);
    if (comInit && hr == RPC_E_CHANGED_MODE) comInit = FALSE; /* 已在别的套间：不重复初始化 */

    IMFSourceReader* reader = NULL;
    unsigned char* pixA = NULL;
    unsigned char* pixB = NULL;
    long pixLenA = 0;
    int rc = -11;
    UINT32 w = 0, h = 0;

    do
    {
        hr = MFStartup(MF_VERSION, MFSTARTUP_LITE);
        if (FAILED(hr)) { rc = -12; break; }

        hr = MFCreateSourceReaderFromURL(url, NULL, (IMFSourceReader**)&reader);
        if (FAILED(hr) || reader == NULL) { rc = -13; break; }

        /* 输出类型定 RGB32：解码器直接出 BGRA，零转换 */
        IMFMediaType* type = NULL;
        hr = MFCreateMediaType(&type);
        if (FAILED(hr)) { rc = -14; break; }
        type->lpVtbl->SetGUID(type, &MF_MT_MAJOR_TYPE, &s_VideoMajor);
        type->lpVtbl->SetGUID(type, &MF_MT_SUBTYPE, &s_Rgb32);
        hr = reader->lpVtbl->SetCurrentMediaType(reader, (DWORD)MF_SOURCE_READER_FIRST_VIDEO_STREAM, NULL, type);
        type->lpVtbl->Release(type);
        if (FAILED(hr)) { rc = -15; break; }

        /* 帧宽高（RGB32 每像素 4 字节，整缓冲拷贝无需显式步长） */
        hr = GetFrameSize(reader, &w, &h);
        if (FAILED(hr) || w == 0 || h == 0) { rc = -16; break; }

        /* 第一帧 A */
        IMFSample* sample = NULL;
        long long pts = 0;
        DWORD flags = 0;
        hr = ReadOneFrame(reader, &sample, &pts, &flags);
        if (hr != S_OK) { rc = -17; break; }
        pixLenA = SampleToPixels(sample, &pixA);
        sample->lpVtbl->Release(sample);
        if (pixLenA < (long)((long long)w * h * 4)) { rc = -18; break; }
        *ptsA = pts;

        /* 第二帧 B：读到时间戳 ≥ A+1.0 秒（上限 15 秒/240 帧），流结束用末帧兜底 */
        long long target = pts + 10000000LL; /* 100ns 单位：1 秒 */
        long long lastPts = pts;
        unsigned char* lastPix = NULL;
        long lastLen = 0;
        for (int i = 0; i < 240; i++)
        {
            sample = NULL; pts = 0; flags = 0;
            hr = ReadOneFrame(reader, &sample, &pts, &flags);
            if (hr != S_OK) break; /* 流结束/出错：用已有末帧兜底 */
            if (flags & MF_SOURCE_READERF_CURRENTMEDIATYPECHANGED)
            { /* 格式跳变：弃 B，宁缺毋滥 */
                sample->lpVtbl->Release(sample);
                break;
            }
            unsigned char* pix = NULL;
            long len = SampleToPixels(sample, &pix);
            if (pts >= 0) lastPts = pts;
            if (pix != NULL)
            {
                free(lastPix); lastPix = NULL;
                lastPix = pix; lastLen = len;
            }
            sample->lpVtbl->Release(sample);
            if (lastPts >= target) break;
            if (lastPts - *ptsA > 150000000LL) break; /* 15 秒上限 */
        }
        if (lastPix != NULL && lastLen >= (long)((long long)w * h * 4))
        {
            pixB = lastPix; lastPix = NULL;
            *ptsB = lastPts;
        }
        if (pixB == NULL)
        {
            /* 没取到第二帧：整次放弃（双帧口径，宁缺毋滥） */
            rc = -19;
            break;
        }

        *outW = (int)w; *outH = (int)h;
        *outA = pixA; pixA = NULL;
        *outB = pixB; pixB = NULL;
        rc = 0;
    } while (0);

    if (pixA) free(pixA);
    if (pixB) free(pixB);
    if (reader) reader->lpVtbl->Release(reader);
    MFShutdown();
    if (comInit) CoUninitialize();
    return rc;
}

__declspec(dllexport) void __cdecl taoframe_free(void* p)
{
    if (p) free(p);
}

/* DLL 进程入口：无特殊需求，置空即可 */
BOOL WINAPI DllMain(HINSTANCE inst, DWORD reason, LPVOID reserved)
{
    (void)inst; (void)reserved;
    return reason == DLL_PROCESS_ATTACH || reason == DLL_THREAD_ATTACH || reason == DLL_THREAD_DETACH || reason == DLL_PROCESS_DETACH;
}
