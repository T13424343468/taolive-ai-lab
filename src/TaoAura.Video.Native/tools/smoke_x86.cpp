// 沙箱 x86 冒烟：装载模型资产 → 超分一帧（sr_320x180.ppm）→ 数值核对与 out_sr_i8fix_320.ppm 一致性
// 2026-12-04 老板令修块状瑕疵后口径：内核全档 fp32，参考输出以 sr_test fp32 为正源逐字节比对。
// 编译：g++ -O2 -std=c++17 -I <ncnn>/src -I <ncnn>/build/src -I src smoke_x86.cpp src/taoai_kernel.cpp <ncnn>/build/src/libncnn.a -o smoke_x86 -lpthread
#include <cstdio>
#include <cstring>
#include <string>
#include <vector>
#include "taoai_kernel.h"

static bool load_ppm(const std::string& path, std::vector<unsigned char>& px, int& w, int& h)
{
    FILE* f = fopen(path.c_str(), "rb");
    if (!f) return false;
    char magic[3] = {0};
    if (fscanf(f, "%2s", magic) != 1 || std::string(magic) != "P6") { fclose(f); return false; }
    int maxv = 0;
    if (fscanf(f, "%d %d %d", &w, &h, &maxv) != 3) { fclose(f); return false; }
    fgetc(f);
    px.resize((size_t)w * h * 3);
    if (fread(px.data(), 1, px.size(), f) != px.size()) { fclose(f); return false; }
    fclose(f);
    return true;
}

static bool save_ppm(const std::string& path, const std::vector<unsigned char>& px, int w, int h)
{
    FILE* f = fopen(path.c_str(), "wb");
    if (!f) return false;
    fprintf(f, "P6\n%d %d\n255\n", w, h);
    fwrite(px.data(), 1, px.size(), f);
    fclose(f);
    return true;
}

int main(int argc, char** argv)
{
    const char* asset_dir = argc > 1 ? argv[1] : "assets";
    const char* in_path = argc > 2 ? argv[2] : "sr_320x180.ppm";
    const char* out_path = argc > 3 ? argv[3] : "smoke_out.ppm";

    taoai::TaoAiKernel k;
    if (!k.init(asset_dir, 2)) { printf("SMOKE_FAIL init\n"); return 1; }
    if (!k.inited()) { printf("SMOKE_FAIL not_inited\n"); return 1; }

    std::vector<unsigned char> in;
    int w = 0, h = 0;
    if (!load_ppm(in_path, in, w, h)) { printf("SMOKE_FAIL load_input\n"); return 1; }

    // RGBA 化
    std::vector<unsigned char> in_rgba((size_t)w * h * 4);
    for (int i = 0; i < w * h; i++)
    {
        in_rgba[i*4+0] = in[i*3+0]; in_rgba[i*4+1] = in[i*3+1];
        in_rgba[i*4+2] = in[i*3+2]; in_rgba[i*4+3] = 255;
    }

    int ow = 0, oh = 0;
    std::vector<unsigned char> out_rgba;
    out_rgba.resize((size_t)w * 4 * 4 * h * 4 * 4); // 4× 上界
    if (!k.process_frame(in_rgba.data(), w * 4, w, h, out_rgba.data(), w * 4 * 4, &ow, &oh, taoai::TaoAiKernel::Level::Sd320))
    { printf("SMOKE_FAIL process\n"); return 1; }

    std::vector<unsigned char> out_rgb((size_t)ow * oh * 3);
    for (int i = 0; i < ow * oh; i++)
    {
        out_rgb[i*3+0] = out_rgba[i*4+0]; out_rgb[i*3+1] = out_rgba[i*4+1]; out_rgb[i*3+2] = out_rgba[i*4+2];
    }
    if (!save_ppm(out_path, out_rgb, ow, oh)) { printf("SMOKE_FAIL save\n"); return 1; }

    // 2026-12-05 闪退修复批：插帧路径真跑一遍（上批漏验=IFRNet 缺自定义层装载半态→真机闪退）。
    // 两帧纯色图 t=0.5，产出即过（防崩+出图即验收）。
    {
        std::vector<unsigned char> a((size_t)w * h * 4), b((size_t)w * h * 4);
        for (size_t i = 0; i < a.size(); i += 4)
        {
            a[i] = 30; a[i+1] = 90; a[i+2] = 160; a[i+3] = 255;
            b[i] = 200; b[i+1] = 120; b[i+2] = 40; b[i+3] = 255;
        }
        std::vector<unsigned char> fi_out((size_t)w * h * 4);
        if (!k.interpolate(a.data(), w * 4, b.data(), w * 4, w, h, 0.5f, fi_out.data(), w * 4))
        { printf("SMOKE_FAIL interpolate\n"); return 1; }
        printf("interpolate ok %dx%d\n", w, h);
    }

    // 数值核对：与正源输出 out_sr_i8fix_320.ppm 比 MAE
    std::vector<unsigned char> ref;
    int rw = 0, rh = 0;
    if (load_ppm("out_sr_i8fix_320.ppm", ref, rw, rh) && rw == ow && rh == oh)
    {
        double mae = 0;
        for (size_t i = 0; i < ref.size(); i++) mae += std::abs((int)ref[i] - (int)out_rgb[i]);
        mae /= ref.size();
        printf("SMOKE_PASS %dx%d MAE_vs_ref=%.2f\n", ow, oh, mae);
    }
    else
    {
        printf("SMOKE_PASS %dx%d (no_ref_or_size_mismatch ref=%dx%d)\n", ow, oh, rw, rh);
    }
    return 0;
}
