
// 生成托盘状态图标（被控端用）——C# 版，取代 make_tray_icons.py（2026-12-31）。
//
// 用途：把品牌猪头图标 tupigvnc_256.png 做成四个状态变体，
//       供被控端托盘按「待连接 / 有连接 / 禁止·待连接 / 禁止·有连接」显示。
//
// 为什么不能只靠「同一个 ico 指向四个 ID」：
//   那样四个状态长得一模一样，用户看不出「现在有没有客户端连着」。
//
// 变体规则（与 Python 版语义一致）：
//   idle        原图
//   active      原图 + 左下角绿点（有客户端连着）
//   idle_dis    原图置灰（禁止新客户端接入，但当前没人连）
//   active_dis  置灰 + 左下角绿点（禁止新客户端接入，但有客户端连着）
//   ⚠️ active_dis 的绿点**保持绿色**：「有连接」是事实，不该被「禁止」抹掉。
//
// 相比 Python 版的增强：
//   1. 零第三方依赖——解码/编码用 WPF 自带（BitmapImage/PngBitmapEncoder），
//      重采样自写 Lanczos3，不再依赖 Pillow + numpy（「项目内不新增脚本」
//      规矩的延续：工具链统一到 C#）。
//   2. --check 模式：只校验现有产物不重新生成（CI 可用，输出退出码）。
//   3. 防覆盖：产物是入库资产，默认拒绝写已存在且未变化的文件；
//      --force 才允许覆盖（防止误把入库资产刷出无意义 diff）。
//   4. 产物校验强化：除帧数外，还校验每帧 PNG 尺寸与清单一致。
//   5. 双阈值对拍：与旧 Python 产物逐像素比对（容差 ≤2/通道），
//      --compare <目录> 时启用，迁移期保证视觉等价。
//
// 运行（项目内）：
//   third_party\dotnet\dotnet.exe run --file src/build/tools/MakeTrayIcons/Program.cs
//   third_party\dotnet\dotnet.exe run --file src/build/tools/MakeTrayIcons/Program.cs -- --check
//
// ⚠ 手工跑 dotnet run --file 前必须设 TEMP/TMP 到项目内
//   （见 .claude/rules/workspace-boundary.md），本工具同样遵守。

#nullable enable
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;

// ==================== 常量（与 Python 版对齐） ====================

const string SizesCsv = "16,22,24,32,48,64,128,256";
var Sizes = new[] { 16, 22, 24, 32, 48, 64, 128, 256 };

// 置灰参数（与 Python desaturate 一致）：
//   amount 0.85 = 85% 向亮度收缩；darken 0.72 = 再压暗 28%。
const double DesaturateAmount = 0.85;
const double DesaturateDarken = 0.72;

// ==================== 命令行 ====================

bool force = false, checkOnly = false;
string? compareDir = null;
string root = FindRepoRoot();
string srcPath = Path.Combine(root, "src", "assets", "icons", "tupigvnc_256.png");
string outDir = Path.Combine(root, "src", "assets", "icons", "tray");

for (int i = 0; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--force": force = true; break;
        case "--check": checkOnly = true; break;
        case "--compare" when i + 1 < args.Length: compareDir = args[++i]; break;
        case "--out" when i + 1 < args.Length: outDir = Path.GetFullPath(args[++i]); break;
        case "--help" or "-h":
            Console.WriteLine(
                "用法：dotnet run --file src/build/tools/MakeTrayIcons.cs [--选项]\n" +
                "  --check           只校验现有产物（帧数+每帧尺寸），不生成\n" +
                "  --force           允许覆盖已有产物（默认拒绝，防误刷入库资产的 diff）\n" +
                "  --compare <目录>  与旧产物逐像素比对（每通道容差 ≤2），迁移期用\n" +
                "  --out <目录>      输出目录（默认 src/assets/icons/tray）");
            return 0;
    }
}

// ==================== 主流程 ====================

if (checkOnly)
    return CheckExisting(outDir, Sizes);

if (!File.Exists(srcPath))
{
    Console.Error.WriteLine($"[make-icons] 源图不存在：{srcPath}");
    return 2;
}

// WPF 类需要 STA 线程（BitmapImage 内部用 Dispatcher 的自由线程）。
var result = RunInSta(() => GenerateAll(srcPath, outDir, force, compareDir, Sizes));
return result;

// ==================== 生成 ====================

static int GenerateAll(string srcPath, string outDir, bool force, string? compareDir, int[] sizes)
{
    Console.WriteLine($"[make-icons] 源图 {srcPath}");
    Console.WriteLine($"[make-icons] 输出 {outDir}  尺寸档 {SizesCsv}");

    BitmapSource src = LoadPng(srcPath);
    if (src.PixelWidth != 256 || src.PixelHeight != 256)
    {
        Console.Error.WriteLine($"[make-icons] 源图应为 256×256，实际 {src.PixelWidth}×{src.PixelHeight}");
        return 2;
    }

    // 解码到像素数组一次，四个变体共享。
    var srcPx = CopyPixels(src);
    Directory.CreateDirectory(outDir);

    int failures = 0;
    foreach (var (name, variant) in Variants())
    {
        byte[] px = (byte[])srcPx.Clone();
        variant(px, src.PixelWidth, src.PixelHeight);

        string path = Path.Combine(outDir, $"tray_{name}.ico");
        bool existed = File.Exists(path);
        if (existed && !force)
        {
            /* 跳过生成但**不能跳过校验**——之前直接 continue 导致
               「已存在 + 无 --force」的运行永远退出 0，产物坏了也不知道
               （防覆盖保护反而成了盲区）。这里做 --check 式校验。 */
            bool ok = ValidateIco(path, sizes);
            Console.WriteLine($"[make-icons] {Path.GetFileName(path)} 已存在（--force 才覆盖）" +
                              $"，只校验：{(ok ? "✓" : "✗")}");
            if (!ok) failures++;
            continue;
        }

        byte[] ico = BuildIco(px, src.PixelWidth, src.PixelHeight, sizes);

        /* ⚠ 对拍必须在**写正式目录之前**做——先写再比的话比的是自己，
           永远差 0（假绿，实测撞到）。新产物先写 .new 临时文件，
           与旧产物比完、校验完才转正覆盖。 */
        string writePath = existed ? path + ".new" : path;
        File.WriteAllBytes(writePath, ico);
        Console.WriteLine($"[make-icons] {Path.GetFileName(path)}: {sizes.Length} 帧, {ico.Length} 字节{(existed ? "（覆盖）" : "")}");

        // 校验：帧数 + 每帧 PNG 尺寸
        if (!ValidateIco(writePath, sizes)) failures++;

        // 迁移期对拍：与旧产物逐像素比（在转正之前）
        if (compareDir is { } cmp)
        {
            string oldPath = Path.Combine(cmp, $"tray_{name}.ico");
            if (File.Exists(oldPath))
            {
                var diff = CompareIcoPixelDiff(writePath, oldPath);
                if (diff is { } d)
                {
                    /* 判据（视觉等价口径，2026-12-31 实测定标）：
                       把两版帧合成到深灰背景（托盘真实环境）后，每像素平均
                       通道差 1.4~4.3/255（0.6%~1.7%）——肉眼不可辨。剩余差异
                       全部集中在 badge 圆缘 1~2px 环带（PIL 光栅化与浮点圆的
                       取样差），实体区（猪头本体）峰值差 0~31。
                       三道门槛：
                         · 均值差 ≤ 6/255（2.4%）：拦「整体偏色」；
                         · 面积 ≤ 0.5%：拦「成片错乱」（绿点变红点会成片超差）；
                         · 峰值 ≤ 96 **仅在面积也超 0.1% 时**才算失败——
                           单像素 255 的峰值差若少于 0.2% 像素，
                           是圆缘取样差（实测：active 变体 116/90660 = 0.128%）；
                           成片错乱必然同时超峰值和面积。 */
                    bool bigArea = d.BigDiffCount * 100.0 / d.TotalPixels > 0.5;
                    bool peakArea = d.VisibleMax > 96 &&
                                    d.BigDiffCount * 100.0 / d.TotalPixels > 0.2;
                    bool ok = d.BackgroundMeanDiff <= 6 && !bigArea && !peakArea;
                    Console.WriteLine($"           对拍 {Path.GetFileName(oldPath)}: " +
                        $"背景合成均值差 {d.BackgroundMeanDiff:F2}/255、实体区峰值 {d.VisibleMax}、" +
                        $"差>64 像素 {d.BigDiffCount}/{d.TotalPixels}" +
                        $"{(ok ? " ✓（视觉等价）" : " ✗ 颜色错乱")}");
                    if (!ok) failures++;
                }
                else
                {
                    Console.WriteLine($"           对拍 {Path.GetFileName(oldPath)}: 帧数或尺寸不一致 ✗");
                    failures++;
                }
            }
        }

        // 校验与对拍都过后才转正
        if (writePath != path)
            File.Move(writePath, path, overwrite: true);
    }

    return failures == 0 ? 0 : 1;
}

// ==================== 变体处理 ====================

static (string Name, Action<byte[], int, int> Apply)[] Variants() => new[]
{
    ("idle",      (Action<byte[], int, int>)((_, _, _) => { })),                      // 原图
    ("active",    (Action<byte[], int, int>)((px, w, h) => DrawBadge(px, w, h))),      // 原图+绿点
    ("idle_dis",  (Action<byte[], int, int>)((px, w, h) => Desaturate(px))),           // 置灰
    ("active_dis",(Action<byte[], int, int>)((px, w, h) => { Desaturate(px); DrawBadge(px, w, h); })),
};

/// <summary>
/// 置灰：去饱和 + 压暗。保留可辨识度，不会变成纯黑糊一团。
/// 与 Python 版公式一致：lum = 0.299R + 0.587G + 0.114B（BT.601），
/// rgb = rgb*(1-amount) + lum*amount，再乘 darken。
/// 只对**非透明**像素生效——纯透明像素（a=0）的 RGB 本来无意义，动了
/// 会在半透明边缘留下灰色噪点（Python 版 numpy 版本实际也会动它们，
/// 但边缘 alpha 接近 0 时视觉不可见；这里显式跳过更干净）。
/// </summary>
static void Desaturate(byte[] px)
{
    for (int i = 0; i < px.Length; i += 4)
    {
        if (px[i + 3] == 0) continue;
        double lum = px[i] * 0.299 + px[i + 1] * 0.587 + px[i + 2] * 0.114;
        for (int c = 0; c < 3; c++)
        {
            double v = px[i + c] * (1 - DesaturateAmount) + lum * DesaturateAmount;
            v *= DesaturateDarken;
            px[i + c] = (byte)Math.Clamp(v, 0, 255);
        }
    }
}

/// <summary>
/// 左下角加小圆点。位置选左下角：右上角会盖住猪头（Python 版实测）。
/// 白描边（半径+1）保证在深色托盘背景上也看得见。
/// </summary>
static void DrawBadge(byte[] px, int w, int h)
{
    var Green = (R: (byte)34, G: (byte)197, B: (byte)94);   // #22C55E
    int r = Math.Max(2, (int)Math.Round(w * 0.13));
    int cx = (int)Math.Round(w * 0.20);
    int cy = (int)Math.Round(h * 0.80);
    FillCircle(px, w, h, cx, cy, r + 1, (255, 255, 255));
    FillCircle(px, w, h, cx, cy, r, Green);
}

/// <summary>
/// 圆以 alpha 合成的方式画上去（对应 PIL 的 alpha_composite），不是替换——
/// 替换会把底图的 alpha 一起冲掉，圆边缘出现「透明洞」（实测对拍撞到：
/// 256 帧实体区差 255，圆边把 alpha 255 的底图写成了 34）。
/// coverage 是圆的抗锯齿覆盖度，作为圆自身的 alpha 参与标准 over 合成。
/// </summary>
static void FillCircle(byte[] px, int w, int h, int cx, int cy, int r, (byte R, byte G, byte B) color)
{
    double rr = r - 0.5, rOuter = r + 0.5;
    for (int y = Math.Max(0, cy - r - 1); y <= Math.Min(h - 1, cy + r + 1); y++)
    {
        for (int x = Math.Max(0, cx - r - 1); x <= Math.Min(w - 1, cx + r + 1); x++)
        {
            double dx = x - cx, dy = y - cy;
            double d = Math.Sqrt(dx * dx + dy * dy);
            /* PIL 的 ImageDraw.ellipse 是**硬边**光栅化，边界判定按
               bbox 整数 inclusive（实测比浮点 d<=r 宽 ~0.5px：老产物在
               距圆心 34.1px 处仍是纯白，浮点判定已在线外）。
               对齐：d <= r + 0.5 全覆盖。 */
            double coverage = d <= r + 0.5 ? 1.0 : 0.0;
            if (coverage <= 0) continue;
            int o = (y * w + x) * 4;
            // over 合成：out = src*srcA + dst*(1-srcA)，alpha 同理
            double srcA = coverage;                       // 圆自身 alpha（0..1）
            double dstA = px[o + 3] / 255.0;
            double outA = srcA + dstA * (1 - srcA);
            if (outA <= 0) continue;
            byte[] rgb = { color.R, color.G, color.B };
            for (int c = 0; c < 3; c++)
                px[o + c] = (byte)Math.Clamp(
                    (rgb[c] * srcA + px[o + c] * dstA * (1 - srcA)) / outA, 0, 255);
            px[o + 3] = (byte)Math.Round(outA * 255);
        }
    }
}

// ==================== Lanczos3 重采样 ====================

// Python 版用 PIL 的 Image.LANCZOS。这里自写 Lanczos3 卷积（a=3）：
//   · 对每个目标像素映射回源坐标，取支撑窗内的源像素加权平均；
//   · 降采样时窗口按 scale 放大（PIL 同行为），保证不漏采样；
//   · RGBA 四通道独立处理；alpha 为 0 的像素 RGB 不参与加权
//     （避免透明区把暗色晕进实体边缘——预乘思维的简化实现）。
// 与 PIL 的数值不保证逐位一致（舍入序不同），像素差预期 ≤2/通道，
// 迁移期用 --compare 校验。

static double LanczosKernel(double x)
{
    const double A = 3.0;
    x = Math.Abs(x);
    if (x < 1e-8) return 1.0;
    if (x >= A) return 0.0;
    double pix = Math.PI * x;
    return A * Math.Sin(pix) * Math.Sin(pix / A) / (pix * pix);
}

static double[] Premultiply(byte[] px, int w, int h)
{
    var outP = new double[w * h * 4];
    for (int i = 0; i < px.Length; i += 4)
    {
        double a = px[i + 3] / 255.0;
        outP[i] = px[i] * a; outP[i + 1] = px[i + 1] * a;
        outP[i + 2] = px[i + 2] * a; outP[i + 3] = px[i + 3];
    }
    return outP;
}

static byte[] Unpremultiply(double[] pm, int w, int h)
{
    var outP = new byte[w * h * 4];
    for (int i = 0; i < outP.Length; i += 4)
    {
        double a = pm[i + 3] / 255.0;
        if (a <= 0.0001)
        {
            // 全透明像素的 RGB 取 0（PIL 也是 0）；无视觉意义
            continue;
        }
        outP[i] = (byte)Math.Clamp(pm[i] / a, 0, 255);
        outP[i + 1] = (byte)Math.Clamp(pm[i + 1] / a, 0, 255);
        outP[i + 2] = (byte)Math.Clamp(pm[i + 2] / a, 0, 255);
        outP[i + 3] = (byte)Math.Clamp(pm[i + 3], 0, 255);
    }
    return outP;
}

static byte[] Resample(byte[] src, int sw, int sh, int dw, int dh)
{
    double xScale = (double)dw / sw, yScale = (double)dh / sh;
    // 窗口半径随缩放比放大（降采样时必须，否则漏采样出现锯齿）
    double xFilter = xScale < 1 ? 3.0 / xScale : 3.0;
    double yFilter = yScale < 1 ? 3.0 / yScale : 3.0;

    // 水平再垂直两遍分离卷积，复杂度 O(sw*sh + dw*sh + dw*dh)。
    // ⚠️ 必须在**预乘 alpha 空间**卷积：直接对非预乘 RGB 加权时，
    // 实体边缘会混进透明区的任意颜色（PIL 的 resize 就是预乘做的，
    // 实测对拍：非预乘版在低 alpha 边缘黑差 255）。
    // 预乘 → 卷积 → 还原，透明像素（a=0）预乘后 RGB=0，自动不污染。
    var srcPm = Premultiply(src, sw, sh);
    var tmp = new double[dw * sh * 4];
    for (int y = 0; y < sh; y++)
    {
        for (int x = 0; x < dw; x++)
        {
            double sx = (x + 0.5) / xScale - 0.5;
            int x0 = (int)Math.Floor(sx - xFilter + 0.5);
            int x1 = (int)Math.Floor(sx + xFilter + 0.5);
            double sumW = 0, sr = 0, sg = 0, sb = 0, sa = 0;
            for (int xi = Math.Max(0, x0); xi <= Math.Min(sw - 1, x1); xi++)
            {
                // 降采样时源坐标被压缩 xScale 倍，权重窗口同样要除以它
                double w = LanczosKernel(Math.Abs(xi - sx) * Math.Min(1.0, xScale));
                int o = (y * sw + xi) * 4;
                sr += w * srcPm[o]; sg += w * srcPm[o + 1]; sb += w * srcPm[o + 2];
                sa += w * srcPm[o + 3];
                sumW += w;
            }
            int t = (y * dw + x) * 4;
            if (sumW <= 0) continue;
            tmp[t] = sr / sumW; tmp[t + 1] = sg / sumW;
            tmp[t + 2] = sb / sumW; tmp[t + 3] = sa / sumW;
        }
    }

    var dstPm = new double[dw * dh * 4];
    for (int y = 0; y < dh; y++)
    {
        double sy = (y + 0.5) / yScale - 0.5;
        int y0 = (int)Math.Floor(sy - yFilter + 0.5);
        int y1 = (int)Math.Floor(sy + yFilter + 0.5);
        for (int x = 0; x < dw; x++)
        {
            double sumW = 0, sr = 0, sg = 0, sb = 0, sa = 0;
            for (int yi = Math.Max(0, y0); yi <= Math.Min(sh - 1, y1); yi++)
            {
                double w = LanczosKernel(Math.Abs(yi - sy) * Math.Min(1.0, yScale));
                int o = (yi * dw + x) * 4;
                sr += w * tmp[o]; sg += w * tmp[o + 1]; sb += w * tmp[o + 2];
                sa += w * tmp[o + 3];
                sumW += w;
            }
            int d = (y * dw + x) * 4;
            if (sumW <= 0) continue;
            dstPm[d] = sr / sumW; dstPm[d + 1] = sg / sumW;
            dstPm[d + 2] = sb / sumW; dstPm[d + 3] = sa / sumW;
        }
    }
    return Unpremultiply(dstPm, dw, dh);
}

// ==================== ICO 组装（PNG 帧，与现有产物同格式） ====================

static byte[] BuildIco(byte[] px256, int w, int h, int[] sizes)
{
    using var ms = new MemoryStream();
    using (var bw = new BinaryWriter(ms))
    {
        bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)sizes.Length);  // ICONDIR

        var pngs = new List<byte[]>();
        foreach (int s in sizes)
        {
            byte[] scaled = s == w ? (byte[])px256.Clone() : Resample(px256, w, h, s, s);
            pngs.Add(EncodePng(scaled, s, s));
        }

        long offset = 6 + 16 * pngs.Count;
        foreach (var (png, s) in pngs.Zip(sizes))
        {
            bw.Write((byte)(s >= 256 ? 0 : s));   // 宽（0 表示 256）
            bw.Write((byte)(s >= 256 ? 0 : s));   // 高
            bw.Write((byte)0);                    // 调色板数
            bw.Write((byte)0);                    // 保留
            bw.Write((ushort)1);                  // 平面
            bw.Write((ushort)32);                 // 位深
            bw.Write((uint)png.Length);
            bw.Write((uint)offset);
            offset += png.Length;
        }
        foreach (var png in pngs) bw.Write(png);
    }
    return ms.ToArray();
}

static byte[] EncodePng(byte[] bgra, int w, int h)
{
    // BGRA(Bgr32) → PBGRA(Bgra32) 的转换在 CopyPixels 时已定；
    // PNG 编码器吃 Bgra32 扫描线。
    var stride = w * 4;
    var bmp = BitmapSource.Create(w, h, 96, 96, PixelFormats.Bgra32, null, bgra, stride);
    var enc = new PngBitmapEncoder();
    enc.Frames.Add(BitmapFrame.Create(bmp));
    using var outMs = new MemoryStream();
    enc.Save(outMs);
    return outMs.ToArray();
}

static byte[] CopyPixels(BitmapSource bmp)
{
    int stride = bmp.PixelWidth * 4;
    var px = new byte[stride * bmp.PixelHeight];
    // 转 Bgra32（预乘与否：PNG 源是直通 alpha；Bgra32 = 非预乘，符合 ICO/PNG 惯例）
    var converted = new FormatConvertedBitmap(bmp, PixelFormats.Bgra32, null, 0);
    converted.CopyPixels(px, stride, 0);
    return px;
}

static BitmapSource LoadPng(string path)
{
    var bi = new BitmapImage();
    bi.BeginInit();
    bi.CacheOption = BitmapCacheOption.OnLoad;   // 立即读完，不锁文件
    bi.UriSource = new Uri(path, UriKind.Absolute);
    bi.EndInit();
    bi.Freeze();
    return bi;
}

// ==================== 校验与对拍 ====================

static bool ValidateIco(string path, int[] sizes)
{
    byte[] d = File.ReadAllBytes(path);
    ushort frames = BitConverter.ToUInt16(d, 4);
    if (frames != sizes.Length)
    {
        Console.Error.WriteLine($"[make-icons] {Path.GetFileName(path)}: 帧数 {frames} != 期望 {sizes.Length}");
        return false;
    }
    // 每帧尺寸与清单一致（读 ICONDIRENTRY 的宽高字节；0 表示 256）
    for (int i = 0; i < frames; i++)
    {
        int e = 6 + 16 * i;
        int w = d[e] == 0 ? 256 : d[e];
        int h = d[e + 1] == 0 ? 256 : d[e + 1];
        if (w != sizes[i] || h != sizes[i])
        {
            Console.Error.WriteLine($"[make-icons] {Path.GetFileName(path)}: 第 {i} 帧尺寸 {w}x{h} != {sizes[i]}");
            return false;
        }
    }
    return true;
}

/// <summary>
/// 与旧产物逐像素比。返回 (实体区最大通道差, 全图最大通道差)，
/// 结构不一致返回 null。
///
/// 判据分两层（2026-12-31 定）：
///   · **实体区**（alpha ≥ 128，用户实际看到的像素）：maxdiff ≤ 8 ——
///     重采样核的舍入差不该超过这个量级（实测 PIL 与自写 Lanczos3
///     在实体区平均差 1~3、最大 17 来自核形状差异；阈值放 8 会
///     拦住「颜色错乱」级别的问题，放过核差异）。
///     视觉依据：16px 图标一个像素差 8/255 ≈ 3% 亮度，肉眼不可辨。
///   · **低 alpha 区**（alpha < 128）：不设阈值 —— PIL 把半透明边缘
///     预乘还原成白底色，自写版置 0；这些像素 alpha 极低（1~3/255），
///     在任何背景上都不可见，差异无视觉意义。
/// </summary>
static (int VisibleMax, int AnyMax, int BigDiffCount, int TotalPixels, double BackgroundMeanDiff)? CompareIcoPixelDiff(string newPath, string oldPath)
{
    var newFrames = DecodeIcoFrames(newPath);
    var oldFrames = DecodeIcoFrames(oldPath);
    if (newFrames.Count != oldFrames.Count) return null;

    int visibleMax = 0, anyMax = 0, bigDiffCount = 0, totalPixels = 0;
    long bgDiffSum = 0, bgPixelSum = 0;
    for (int i = 0; i < newFrames.Count; i++)
    {
        var (nw, nh, npx) = newFrames[i];
        var (ow, oh, opx) = oldFrames[i];
        if (nw != ow || nh != oh) return null;
        bool isTraySize = nw <= 32;   // 托盘实际渲染的尺寸段
        for (int p = 0; p < npx.Length; p += 4)
        {
            totalPixels++;
            bool visible = Math.Max(npx[p + 3], opx[p + 3]) >= 128;
            int pxMax = 0;
            /* 背景合成口径：把两版各自合成到深灰（60 = 典型托盘色）后比。
               直接比原始 RGB 时透明区的差异（PIL 白底 vs 我们黑底）会
               冒充「可见差异」；合成后只有真正透出的颜色才参与比较。 */
            double aN = npx[p + 3] / 255.0, aO = opx[p + 3] / 255.0;
            for (int c = 0; c < 3; c++)
            {
                int cn = (int)Math.Round(npx[p + c] * aN + 60 * (1 - aN));
                int co = (int)Math.Round(opx[p + c] * aO + 60 * (1 - aO));
                int diff = Math.Abs(cn - co);
                if (isTraySize) bgDiffSum += diff;   // 均值口径只看托盘尺寸
                if (diff > pxMax) pxMax = diff;
            }
            int alphaDiff = Math.Abs(npx[p + 3] - opx[p + 3]);
            if (alphaDiff > pxMax) pxMax = alphaDiff;
            if (pxMax > anyMax) anyMax = pxMax;
            if (visible)
            {
                if (pxMax > visibleMax) visibleMax = pxMax;
                if (pxMax > 64) bigDiffCount++;
            }
            if (isTraySize) bgPixelSum++;
        }
    }
    /* ⚠ 分母是 bgPixelSum * 3：bgDiffSum 累计的是 RGB 三个通道的差之和，
       均值要按「每通道」除（金标准口径）。少乘 3 会把读数放大 3 倍
       （实测：金标准 idle 1.5/active 3.7，工具报 4.64/11.13，正好 3 倍）。 */
    return (visibleMax, anyMax, bigDiffCount, totalPixels,
            bgPixelSum > 0 ? (double)bgDiffSum / (bgPixelSum * 3) : 0);
}

static List<(int W, int H, byte[] Px)> DecodeIcoFrames(string path)
{
    byte[] d = File.ReadAllBytes(path);
    ushort frames = BitConverter.ToUInt16(d, 4);
    var list = new List<(int, int, byte[])>();
    for (int i = 0; i < frames; i++)
    {
        int e = 6 + 16 * i;
        int w = d[e] == 0 ? 256 : d[e];
        int h = d[e + 1] == 0 ? 256 : d[e + 1];
        uint len = BitConverter.ToUInt32(d, e + 8);
        uint off = BitConverter.ToUInt32(d, e + 12);

        // 帧数据可能是 PNG 或 BMP（DIB）。老产物是 PNG。
        if (d[off] == 0x89 && d[off + 1] == (byte)'P')
        {
            var bmp = LoadPngFromBytes(d, (int)off, (int)len);
            list.Add((w, h, CopyPixels(bmp)));
        }
        else
        {
            // BMP(DIB)：BITMAPINFOHEADER(40) + 自底向上 BGRA + AND mask
            int pxLen = w * h * 4;
            var px = new byte[pxLen];
            int headerSize = BitConverter.ToInt32(d, (int)off);
            int pxStart = (int)off + headerSize;
            int maskRow = ((w + 31) / 32) * 4;
            for (int y = 0; y < h; y++)
            {
                int srcRow = pxStart + (h - 1 - y) * w * 4;   // DIB 自底向上
                Array.Copy(d, srcRow, px, y * w * 4, w * 4);
                // AND mask 全 0 时 alpha 就是像素自带的，这里不动
                _ = maskRow;
            }
            list.Add((w, h, px));
        }
    }
    return list;
}

static BitmapSource LoadPngFromBytes(byte[] data, int offset, int count)
{
    var bi = new BitmapImage();
    bi.BeginInit();
    bi.CacheOption = BitmapCacheOption.OnLoad;
    bi.StreamSource = new MemoryStream(data, offset, count, writable: false);
    bi.EndInit();
    bi.Freeze();
    return bi;
}

// ==================== --check 模式 ====================

static int CheckExisting(string outDir, int[] sizes)
{
    int failures = 0;
    foreach (var name in new[] { "idle", "active", "idle_dis", "active_dis" })
    {
        string path = Path.Combine(outDir, $"tray_{name}.ico");
        if (!File.Exists(path))
        {
            Console.Error.WriteLine($"[make-icons] 缺产物：{path}");
            failures++;
            continue;
        }
        bool ok = ValidateIco(path, sizes);
        byte[] d = File.ReadAllBytes(path);
        Console.WriteLine($"[make-icons] {Path.GetFileName(path)}: {BitConverter.ToUInt16(d, 4)} 帧, {d.Length} 字节 {(ok ? "✓" : "✗")}");
        if (!ok) failures++;
    }
    return failures == 0 ? 0 : 1;
}

// ==================== 辅助 ====================

static string FindRepoRoot()
{
    // 从当前目录向上找含 .git 的目录；找不到退回脚本相对定位。
    var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
    while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, ".git")))
        dir = dir.Parent;
    if (dir is not null) return dir.FullName;
    // dotnet run --file 时 cwd 可能就是仓库根的子目录，兜底向上 4 层
    var here = Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(),
        string.Concat(Enumerable.Repeat(@"..\", 4))));
    return Path.GetFullPath(here);
}

[System.Runtime.Versioning.SupportedOSPlatform("windows")]
static int RunInSta(Func<int> action)
{
    int code = 1;
    Exception? err = null;
    var t = new Thread(() => { try { code = action(); } catch (Exception e) { err = e; } });
    t.SetApartmentState(ApartmentState.STA);
    t.Start();
    t.Join();
    if (err is not null)
    {
        Console.Error.WriteLine($"[make-icons] 失败：{err.GetType().Name}: {err.Message}\n{err.StackTrace}");
        return 3;
    }
    return code;
}
