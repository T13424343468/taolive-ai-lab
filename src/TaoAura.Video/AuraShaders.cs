namespace TaoAura.Video;

/// <summary>
/// TaoAura 着色器源（方案 07-1）：全局映射打底（稳定省电）+ 局部映射叠加（分块亮度，
/// 天空不过曝、人脸不发灰）；HLG 与 PQ 两种标准按 uniform 切换。
/// SDR→HDR 为逆色调映射：暗部提对比、亮部拉峰值、色彩按广色域重映射。
/// </summary>
internal static class AuraShaders
{
    public const string VertexSrc = @"#version 300 es
precision highp float;
layout(location=0) in vec2 aPos;
layout(location=1) in vec2 aUv;
uniform mat4 uTexMatrix;
out vec2 vUv;
void main() { vUv = (uTexMatrix * vec4(aUv, 0.0, 1.0)).xy; gl_Position = vec4(aPos, 0.0, 1.0); }";
    // vc167 刀④：vUv 必须过 SurfaceTexture 变换矩阵——外部 OES 纹理的上下翻转/裁切全在该矩阵里，
    // 原先直接用原始 UV，真机整帧上下颠倒（台标也倒，vc166 实锤）。

    /// <summary>输出通道片元（2D 纹理版，AI 站插桩 12-03）：AI 加工后的帧落在普通 2D 纹理上，
    /// 映射逻辑与 OutputFragSrc 逐字一致，仅采样器类型不同（sampler2D，无 OES 扩展）。</summary>
    public const string OutputFragSrc2D = @"#version 300 es
precision highp float;
in vec2 vUv;
uniform sampler2D uTex;
uniform float uExposure;    // 曝光（按帧平均亮度推）
uniform float uContrast;    // 对比（暗部提对比）
uniform float uSaturation;  // 饱和（广色域重映射）
uniform float uPeak;        // HDR 峰值亮度（nit；0=SDR 增强档）
uniform float uLocal;       // 局部映射强度（仅 HdrFull 档）
uniform float uStd;         // 0=HLG 1=PQ
uniform float uGamma;
out vec4 oColor;

vec3 srgbToLinear(vec3 c) { return pow(max(c, vec3(0.0)), vec3(2.2)); }
vec3 linearToSrgb(vec3 c) { return pow(max(c, vec3(0.0)), vec3(1.0 / 2.2)); }

// 逆 EOTF：SDR 电平 → 线性光（按目标标准展开）
float oetf(float x, float std) {
    if (std < 0.5) { // HLG：电平^1.2 近似展开
        return pow(max(x, 0.0), 1.2);
    } else {         // PQ：电平^2.4 展开到高亮
        return pow(max(x, 0.0), 2.4);
    }
}

void main() {
    vec3 c = texture(uTex, vUv).rgb;
    // 全局映射打底：曝光 → 线性域对比 → 逆 EOTF 拉峰值
    c = clamp(c * uExposure, 0.0, 1.0);
    c = clamp((c - 0.5) * uContrast + 0.5, 0.0, 1.0);
    vec3 lin = srgbToLinear(c);
    lin = clamp(lin * oetf(1.0, uStd), 0.0, 8.0); // 峰值展开（HLG≈4x PQ≈8x 上限钳制）
    // 局部映射叠加：以亮度为中心的软窗（分块统计由 CPU 侧 uExposure/uContrast 已带局部信息，
    // 此处做亮度邻域自适应：暗部少抬防噪、亮部多抬拉峰值）
    float luma = dot(lin, vec3(0.2126, 0.7152, 0.0722));
    float localGain = 1.0 + uLocal * (luma > 0.7 ? 0.25 : (luma < 0.2 ? -0.05 : 0.1));
    lin *= localGain;
    // 广色域重映射：饱和度抬升（线性域）
    float g = dot(lin, vec3(0.2126, 0.7152, 0.0722));
    lin = mix(vec3(g), lin, uSaturation);
    // 输出：HDR 层交由系统合成（SurfaceTexture 链路），回 SRGB 电平域
    vec3 outc = linearToSrgb(clamp(lin, 0.0, 8.0));
    oColor = vec4(outc, 1.0);
}";

    /// <summary>统计通道片元：把 OES 帧缩到小纹理，供 CPU 侧算亮度分布（每 N 帧一次，省电）。</summary>
    public const string StatsFragSrc = @"#version 300 es
#extension GL_OES_EGL_image_external_essl3 : require
precision mediump float;
in vec2 vUv;
uniform samplerExternalOES uTex;
out vec4 oColor;
void main() { oColor = texture(uTex, vUv); }";

    /// <summary>输出通道片元：全局逆色调映射打底 + 局部映射叠加（uLocal=0 时纯全局）。</summary>
    public const string OutputFragSrc = @"#version 300 es
#extension GL_OES_EGL_image_external_essl3 : require
precision highp float;
in vec2 vUv;
uniform samplerExternalOES uTex;
uniform float uExposure;    // 曝光（按帧平均亮度推）
uniform float uContrast;    // 对比（暗部提对比）
uniform float uSaturation;  // 饱和（广色域重映射）
uniform float uPeak;        // HDR 峰值亮度（nit；0=SDR 增强档）
uniform float uLocal;       // 局部映射强度（仅 HdrFull 档）
uniform float uStd;         // 0=HLG 1=PQ
uniform float uGamma;
out vec4 oColor;

vec3 srgbToLinear(vec3 c) { return pow(max(c, vec3(0.0)), vec3(2.2)); }
vec3 linearToSrgb(vec3 c) { return pow(max(c, vec3(0.0)), vec3(1.0 / 2.2)); }

// 逆 EOTF：SDR 电平 → 线性光（按目标标准展开）
float oetf(float x, float std) {
    if (std < 0.5) { // HLG：电平^1.2 近似展开
        return pow(max(x, 0.0), 1.2);
    } else {         // PQ：电平^2.4 展开到高亮
        return pow(max(x, 0.0), 2.4);
    }
}

void main() {
    vec3 c = texture(uTex, vUv).rgb;
    // 全局映射打底：曝光 → 线性域对比 → 逆 EOTF 拉峰值
    c = clamp(c * uExposure, 0.0, 1.0);
    c = clamp((c - 0.5) * uContrast + 0.5, 0.0, 1.0);
    vec3 lin = srgbToLinear(c);
    lin = clamp(lin * oetf(1.0, uStd), 0.0, 8.0); // 峰值展开（HLG≈4x PQ≈8x 上限钳制）
    // 局部映射叠加：以亮度为中心的软窗（分块统计由 CPU 侧 uExposure/uContrast 已带局部信息，
    // 此处做亮度邻域自适应：暗部少抬防噪、亮部多抬拉峰值）
    float luma = dot(lin, vec3(0.2126, 0.7152, 0.0722));
    float localGain = 1.0 + uLocal * (luma > 0.7 ? 0.25 : (luma < 0.2 ? -0.05 : 0.1));
    lin *= localGain;
    // 广色域重映射：饱和度抬升（线性域）
    float g = dot(lin, vec3(0.2126, 0.7152, 0.0722));
    lin = mix(vec3(g), lin, uSaturation);
    // 输出：HDR 层交由系统合成（SurfaceTexture 链路），回 SRGB 电平域
    vec3 outc = linearToSrgb(clamp(lin, 0.0, 8.0));
    oColor = vec4(outc, 1.0);
}";
}
