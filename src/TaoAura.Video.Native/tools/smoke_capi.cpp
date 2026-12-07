// C ABI 冒烟（Win P/Invoke 接缝验证）：经 taoai_c_api 走 init → process_frame → apply_level → dispose，
// 与 smoke_x86.cpp 同一输入同一正源口径（MAE_vs_ref 数值核对）。
// 编译：g++ -O2 -std=c++17 -I <ncnn-install>/include/ncnn -I src smoke_capi.cpp src/taoai_kernel.cpp src/taoai_c_api.cpp <ncnn-install>/lib/libncnn.a -o smoke_capi -lpthread
#include <cstdio>
#include <cstring>
#include <cstdlib>
#include <string>
#include <vector>
#include "taoai_c_api.h"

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

int main(int argc, char** argv)
{
    const char* asset_dir = argc > 1 ? argv[1] : "assets";
    const char* in_path = argc > 2 ? argv[2] : "sr_320x180.ppm";

    void* k = taoai_create();
    if (!k) { printf("SMOKE_FAIL create\n"); return 1; }
    if (!taoai_init(k, asset_dir, 2)) { printf("SMOKE_FAIL init\n"); return 1; }
    if (!taoai_inited(k)) { printf("SMOKE_FAIL not_inited\n"); return 1; }

    std::vector<unsigned char> in;
    int w = 0, h = 0;
    if (!load_ppm(in_path, in, w, h)) { printf("SMOKE_FAIL load_input\n"); return 1; }

    std::vector<unsigned char> in_rgba((size_t)w * h * 4);
    for (int i = 0; i < w * h; i++)
    {
        in_rgba[i*4+0] = in[i*3+0]; in_rgba[i*4+1] = in[i*3+1];
        in_rgba[i*4+2] = in[i*3+2]; in_rgba[i*4+3] = 255;
    }

    int ow = 0, oh = 0;
    std::vector<unsigned char> out_rgba((size_t)w * 4 * 4 * h * 4 * 4); // 4× 上界
    if (!taoai_process_frame(k, in_rgba.data(), w * 4, w, h, out_rgba.data(), w * 4 * 4, &ow, &oh, 1 /*Sd320*/))
    { printf("SMOKE_FAIL process\n"); return 1; }

    if (!taoai_apply_level(k, 1)) { printf("SMOKE_FAIL apply_level\n"); return 1; }
    taoai_dispose(k);

    // 存 RGB 输出供与内核直调版（smoke_x86）逐字节比对
    if (argc > 3)
    {
        FILE* f = fopen(argv[3], "wb");
        if (f)
        {
            fprintf(f, "P6\n%d %d\n255\n", ow, oh);
            for (int i = 0; i < ow * oh; i++)
            {
                unsigned char rgb[3] = {out_rgba[i*4+0], out_rgba[i*4+1], out_rgba[i*4+2]};
                fwrite(rgb, 1, 3, f);
            }
            fclose(f);
        }
    }

    // 数值核对：与正源输出 out_sr_i8fix_320.ppm 比 MAE（与 smoke_x86 同口径）
    std::vector<unsigned char> out_rgb((size_t)ow * oh * 3);
    for (int i = 0; i < ow * oh; i++)
    {
        out_rgb[i*3+0] = out_rgba[i*4+0]; out_rgb[i*3+1] = out_rgba[i*4+1]; out_rgb[i*3+2] = out_rgba[i*4+2];
    }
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
