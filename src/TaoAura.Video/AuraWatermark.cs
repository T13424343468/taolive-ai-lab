using System;
using System.IO;
using Android.Graphics;
using Android.Opengl;

namespace TaoAura.Video;

/// <summary>
/// TaoAura 起播水印（杜比同类标版，2026-12-08 老板令定稿落码）：白色标版（屏幕播放图标 + TaoAura 字标）
/// 在起播阶段右下角出现，3 秒后自动消失——0–0.5s 淡入 → 0.5–2.5s 保持（70% 不透明度）→ 2.5–3.0s 淡出，
/// 之后不再出现。版面规格（老板定稿）：右下角、边距 4% 画面宽、标版高 8% 画面高、宽高比跟标版素材走。
/// 时间线锚定（2026-12-08 老板令）：首帧真出画（解码帧实际上屏）后 3 秒才起版——黑屏起播期（首帧未真出来）
/// 水印一律不画，杜绝挂点重建反复重演 3 秒时间线的闪烁；位置不变。
/// 纯引擎层实现：标版随程序集内嵌（EmbeddedResource），零宿主依赖；渲染任何异常静默退场（标版消失），
/// 不挡播放、不置失活旗——水印是装饰，播放是红线。
/// </summary>
internal sealed class AuraWatermark
{
    // 时间线（毫秒，老板定稿）：首帧真出画后 3 秒确认期，再 3 秒一次性展示
    private const long StartDelayMs = 3000;
    private const long FadeInMs = 500;
    private const long HoldEndMs = 2500;
    private const long TotalMs = 3000;
    private const float HoldAlpha = 0.70f;

    // 版面规格（老板定稿）：右下角、水平边距 4% 画面宽（上下边距同口径）、标版高 8% 画面高
    private const float MarginXFrac = 0.04f;
    private const float PlateHFrac = 0.08f;

    // GL 常量（原始值避开绑定名差异，与管线同口径）
    private const int GlBlend = 0x0BE2;
    private const int GlOne = 1;
    private const int GlOneMinusSrcAlpha = 0x0303;
    private const int GlArrayBuffer = 0x8892;
    private const int GlTriangleStrip = 5;
    private const int GlFloat = 0x1406;
    private const int GlRgba = 0x1908;
    private const int GlUnsignedByte = 0x1401;

    private const string ResourceName = "TaoAura.Video.AuraWatermark.png";

    private const string VertexSrc = @"
attribute vec2 aPos;
uniform vec4 uRect;   // 裁剪空间 (x, y, w, h)
varying vec2 vUv;
void main() {
    vUv = vec2(aPos.x, 1.0 - aPos.y);   // 位图上传行序自上而下，v 翻转画面正立
    gl_Position = vec4(uRect.xy + aPos * uRect.zw, 0.0, 1.0);
}";

    private const string FragSrc = @"
precision mediump float;
uniform sampler2D uTex;
uniform float uAlpha;
varying vec2 vUv;
void main() {
    vec4 c = texture2D(uTex, vUv);
    gl_FragColor = vec4(c.rgb * uAlpha, c.a * uAlpha);   // 位图解码已预乘（rgb 已含 a），整体再乘 uAlpha 即可，二次乘 a 边缘发暗
}";

    private int _program, _tex, _quadBuf;
    private int _locRect, _locAlpha, _locTex;
    private float _aspect = 1267f / 464f;  // 标版素材宽高比（内嵌资源实际尺寸，装载时校准）
    private long _firstFrameMs = -1;       // 时间线起点（首帧出画时刻）
    private bool _ready;                   // GL 资源就绪
    private bool _done;                    // 展示完毕（3 秒到/装载失败/异常退场，恒直通零开销）

    /// <summary>真帧上屏通知（管线在解码帧成功上屏后调）：时间线锚点，黑屏空转期不通知=水印不画。</summary>
    public void NotifyRealFrame()
    {
        if (_firstFrameMs < 0) _firstFrameMs = Environment.TickCount64;
    }

    /// <summary>画水印层（每帧出画后调；出口尺寸用管线实查值）。任何异常一次性退场，不重试不刷日志。</summary>
    public void Draw(int outW, int outH)
    {
        if (_done || _firstFrameMs < 0 || outW < 1 || outH < 1) return;   // 首帧未真出画：一律不画（黑屏期零出现）
        try
        {
            if (!_ready && !EnsureResources()) { _done = true; return; }
            long now = Environment.TickCount64;
            long t = now - _firstFrameMs;
            if (t < StartDelayMs) return;                 // 稳定出画 3 秒确认期：不起版（老板 12-08 令）
            long ct = t - StartDelayMs;
            if (ct >= TotalMs) { _done = true; return; }

            // 透明度包络（相对起版点）：0–0.5s 淡入 → 0.5–2.5s 保持 70% → 2.5–3.0s 淡出
            float alpha = ct <= FadeInMs ? HoldAlpha * (ct / (float)FadeInMs)
                : ct <= HoldEndMs ? HoldAlpha
                : HoldAlpha * ((TotalMs - ct) / (float)(TotalMs - HoldEndMs));

            // 版面：右下角、边距 4% 画面宽、标版高 8% 画面高；极窄出口钳宽防越界
            float plateH = PlateHFrac * outH;
            float plateW = plateH * _aspect;
            float marginX = MarginXFrac * outW;
            float marginY = MarginXFrac * outW;
            if (plateW > outW - 2f * marginX) plateW = MathF.Max(1f, outW - 2f * marginX);
            float x0 = outW - marginX - plateW, y0 = marginY;
            float rx = x0 / outW * 2f - 1f, ry = y0 / outH * 2f - 1f;
            float rw = plateW / outW * 2f, rh = plateH / outH * 2f;

            GLES20.GlUseProgram(_program);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GLES20.GlTexture2d, _tex);
            GLES20.GlUniform1i(_locTex, 0);
            GLES20.GlUniform4f(_locRect, rx, ry, rw, rh);
            GLES20.GlUniform1f(_locAlpha, alpha);

            // 水印混合：预乘输出 + (ONE, ONE_MINUS_SRC_ALPHA)，画完关混合还原管线状态
            GLES20.GlEnable(GlBlend);
            GLES20.GlBlendFunc(GlOne, GlOneMinusSrcAlpha);
            GLES20.GlBindBuffer(GlArrayBuffer, _quadBuf);
            GLES20.GlVertexAttribPointer(0, 2, GlFloat, false, 8, 0);
            GLES20.GlEnableVertexAttribArray(0);
            GLES20.GlDrawArrays(GlTriangleStrip, 0, 4);
            GLES20.GlDisableVertexAttribArray(0);
            GLES20.GlBindBuffer(GlArrayBuffer, 0);
            GLES20.GlDisable(GlBlend);
            GLES20.GlActiveTexture(GLES20.GlTexture0);
            GLES20.GlBindTexture(GLES20.GlTexture2d, 0);
        }
        catch
        {
            // 水印是装饰：任何异常一次性退场（标版消失），不挡播放、不置失活旗
            _done = true;
        }
    }

    /// <summary>退场释放 GL 对象（渲染线程调，幂等）。</summary>
    public void Shutdown()
    {
        _done = true;
        try
        {
            if (_tex != 0) { GLES20.GlDeleteTextures(1, new[] { _tex }, 0); _tex = 0; }
            if (_quadBuf != 0) { GLES20.GlDeleteBuffers(1, new[] { _quadBuf }, 0); _quadBuf = 0; }
            if (_program != 0) { GLES20.GlDeleteProgram(_program); _program = 0; }
        }
        catch { /* GL 上下文已失等边界：退场竞态无害 */ }
        _ready = false;
    }

    /// <summary>装载 GL 资源（渲染线程一次）：内嵌标版解码上传 + 着色程序 + 单位四边形。失败返回 false 一次性退场。</summary>
    private bool EnsureResources()
    {
        try
        {
            using var stream = typeof(AuraWatermark).Assembly.GetManifestResourceStream(ResourceName);
            if (stream is null) return false;
            var opts = new BitmapFactory.Options { InPreferredConfig = Bitmap.Config.Argb8888! };
            using var bmp = BitmapFactory.DecodeStream(stream, null, opts) ?? throw new InvalidOperationException("水印标版解码失败");
            _aspect = bmp.Width / (float)bmp.Height;

            // 位图像素手动上传（绑定无 GLUtils 位图重载，不赌）：ARGB_8888 解码 + CopyPixelsToBuffer，
            // 解码默认预乘 alpha，rgb 已乘 a，正配 (ONE, ONE_MINUS_SRC_ALPHA) 预乘混合
            int bw = bmp.Width, bh = bmp.Height;
            var pixBb = Java.Nio.ByteBuffer.AllocateDirect(bw * bh * 4)!.Order(Java.Nio.ByteOrder.NativeOrder()!);
            bmp.CopyPixelsToBuffer(pixBb);
            pixBb.Position(0);

            int[] tex = new int[1];
            GLES20.GlGenTextures(1, tex, 0);
            _tex = tex[0];
            GLES20.GlBindTexture(GLES20.GlTexture2d, _tex);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMinFilter, GLES20.GlLinear);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureMagFilter, GLES20.GlLinear);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureWrapS, GLES20.GlClampToEdge);
            GLES20.GlTexParameteri(GLES20.GlTexture2d, GLES20.GlTextureWrapT, GLES20.GlClampToEdge);
            GLES20.GlTexImage2D(GLES20.GlTexture2d, 0, GLES20.GlRgba, bw, bh, 0, GlRgba, GlUnsignedByte, pixBb);
            GLES20.GlBindTexture(GLES20.GlTexture2d, 0);

            _program = BuildProgram(VertexSrc, FragSrc);
            _locRect = GLES20.GlGetUniformLocation(_program, "uRect");
            _locAlpha = GLES20.GlGetUniformLocation(_program, "uAlpha");
            _locTex = GLES20.GlGetUniformLocation(_program, "uTex");

            // 单位四边形（0..1），位置由 uRect 裁剪空间矩形给出，三角带 4 顶点
            float[] verts = { 0f, 0f, 1f, 0f, 0f, 1f, 1f, 1f };
            int[] buf = new int[1];
            GLES20.GlGenBuffers(1, buf, 0);
            _quadBuf = buf[0];
            GLES20.GlBindBuffer(GlArrayBuffer, _quadBuf);
            var bb = Java.Nio.ByteBuffer.AllocateDirect(verts.Length * 4)!.Order(Java.Nio.ByteOrder.NativeOrder()!);
            var fb = bb.AsFloatBuffer();
            fb.Put(verts);
            fb.Position(0);
            GLES20.GlBufferData(GlArrayBuffer, verts.Length * 4, fb, GLES20.GlStaticDraw);
            GLES20.GlBindBuffer(GlArrayBuffer, 0);

            _ready = true;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static int BuildProgram(string vsrc, string fsrc)
    {
        int vs = GLES20.GlCreateShader(GLES20.GlVertexShader);
        GLES20.GlShaderSource(vs, vsrc);
        GLES20.GlCompileShader(vs);
        CheckShader(vs, "vertex");
        int fs = GLES20.GlCreateShader(GLES20.GlFragmentShader);
        GLES20.GlShaderSource(fs, fsrc);
        GLES20.GlCompileShader(fs);
        CheckShader(fs, "fragment");
        int prog = GLES20.GlCreateProgram();
        GLES20.GlAttachShader(prog, vs);
        GLES20.GlAttachShader(prog, fs);
        GLES20.GlBindAttribLocation(prog, 0, "aPos"); // 属性槽位显式绑定，不赌链接器默认分配
        GLES20.GlLinkProgram(prog);
        int[] ok = new int[1];
        GLES20.GlGetProgramiv(prog, GLES20.GlLinkStatus, ok, 0);
        if (ok[0] == 0)
            throw new InvalidOperationException($"水印着色器链接失败：{GLES20.GlGetProgramInfoLog(prog)}");
        GLES20.GlDeleteShader(vs);
        GLES20.GlDeleteShader(fs);
        return prog;
    }

    private static void CheckShader(int shader, string what)
    {
        int[] ok = new int[1];
        GLES20.GlGetShaderiv(shader, GLES20.GlCompileStatus, ok, 0);
        if (ok[0] == 0)
            throw new InvalidOperationException($"水印{what}着色器编译失败：{GLES20.GlGetShaderInfoLog(shader)}");
    }
}
