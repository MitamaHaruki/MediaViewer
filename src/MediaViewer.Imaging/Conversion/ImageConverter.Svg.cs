using System.Numerics;
using MediaViewer.Core.Conversion;
using MediaViewer.Imaging.Svg;
using Vortice.WIC;
using PixelFormat = Vortice.WIC.PixelFormat;

namespace MediaViewer.Imaging.Conversion;

/// <summary>
/// SVG → 画像の変換（仕様決定事項 D22）。SVG を選んだ倍率で描いて画素にし、あとは画像と同じ書き出しを使う。
/// SVG の色は sRGB なので ICC は埋め込まない。メタデータ・向きの情報はない。
/// </summary>
public static partial class ImageConverter
{
    /// <summary>SVG の変換で選べる倍率。</summary>
    public static IReadOnlyList<double> SvgScales { get; } = [1, 2, 4, 8];

    /// <summary>SVG の変換の出力の1辺の上限（画素）。</summary>
    public const int MaxSvgOutputSide = 16384;

    /// <summary>SVG の変換の出力の画素数の上限（約 6,700 万画素、作業用のメモリが約 256 MB になる）。</summary>
    public const long MaxSvgOutputPixels = 64L * 1024 * 1024;

    /// <summary>透過があるかの見積もりに描く画素数（変換の前の調査を速くするため、小さく描いて調べる）。</summary>
    private const double SvgTransparencyProbePixels = 1_000_000;

    /// <summary>SVG を <see cref="SvgScales"/> の各倍率で描いたときの出力の大きさ。変換の画面で倍率の選択肢に添えて見せる。</summary>
    public static IReadOnlyList<(int Width, int Height)> SvgOutputSizes(string inputPath, CancellationToken cancellationToken)
    {
        using var svg = SvgDocument.Load(inputPath, cancellationToken);
        return SvgScales.Select(svg.PixelSize).ToList();
    }

    private static ImageConversionPreparation PrepareSvg(string inputPath, ConversionFormat target, double scale, CancellationToken cancellationToken)
    {
        if (!(scale > 0) || !double.IsFinite(scale)) throw new ArgumentOutOfRangeException(nameof(scale));
        if (target == ConversionFormat.Svg) throw new NotSupportedException("SVG から SVG への変換はできません。");
        using var svg = SvgDocument.Load(inputPath, cancellationToken);
        var (w, h) = svg.PixelSize(scale);
        if (Math.Max(w, h) > MaxSvgOutputSide || (long)w * h > MaxSvgOutputPixels)
        {
            throw new NotSupportedException($"出力の画像（{w:N0}×{h:N0} ピクセル）が大きすぎます。倍率を下げてください"
                + $"（1辺 {MaxSvgOutputSide:N0} ピクセル・全体で約 {Math.Round(MaxSvgOutputPixels / 1_000_000.0) * 100:N0} 万画素まで）。");
        }
        if (target == ConversionFormat.WebP && Math.Max(w, h) > WebPMaxDimension)
        {
            throw new NotSupportedException($"WebP は {WebPMaxDimension} ピクセルを超える画像を保存できません。倍率を下げてください。");
        }

        var notices = new List<string>
        {
            $"SVG を {w:N0}×{h:N0} ピクセル（{scale:0.##} 倍）の画像として描いて保存します。",
        };
        var hasTransparency = EstimateSvgTransparency(svg, scale);
        AddFormatNotices(notices, target, hasTransparency, losslessSource: true);
        if (svg.HasText)
        {
            notices.Add("SVG の文字は、この PC にあるフォントで描きます。指定されたフォントがない場合は、別のフォントになります。");
        }
        return new ImageConversionPreparation(inputPath, target, w, h, hasTransparency, notices, scale);
    }

    /// <summary>
    /// 透過のある画像になるかを、小さく描いて見積もる（事前の通知用。実際の書き出しでは描いた画素で判断する）。
    /// 出力の右端・下端が SVG の大きさの端数で一部しか覆われない場合は、透過ありとする。
    /// </summary>
    private static bool EstimateSvgTransparency(SvgDocument svg, double scale)
    {
        if (HasFraction(svg.Width * scale) || HasFraction(svg.Height * scale)) return true;
        var probe = Math.Min(scale, Math.Sqrt(SvgTransparencyProbePixels / ((double)svg.Width * svg.Height)));
        var (w, h) = svg.PixelSize(probe);
        var pixels = new byte[w * h * 4];
        svg.Render(pixels, w, h, Matrix3x2.CreateScale((float)probe));
        // 見積もりの縮尺での端数（一部だけ覆われる端の画素）は、出力では覆われるので数えない
        var fullW = HasFraction(svg.Width * probe) ? Math.Max(1, w - 1) : w;
        var fullH = HasFraction(svg.Height * probe) ? Math.Max(1, h - 1) : h;
        for (var y = 0; y < fullH; y++)
        {
            var row = pixels.AsSpan(y * w * 4, fullW * 4);
            for (var i = 3; i < row.Length; i += 4)
            {
                if (row[i] != 255) return true;
            }
        }
        return false;
    }

    private static bool HasFraction(double length) => Math.Abs(length - Math.Round(length)) > 1e-4;

    /// <summary>
    /// SVG を出力の大きさで描き、WIC の画素（32bppPBGRA、アルファ乗算済み）にする。描いた画素に透過があるかも返す。
    /// 戻り値の画素は owned に加わる（呼び出し側で破棄する）。
    /// </summary>
    private static (IWICBitmapSource Source, bool HasTransparency) RenderSvgSource(IWICImagingFactory wic, ImageConversionPreparation prep,
        List<IDisposable> owned, CancellationToken cancellationToken)
    {
        using var svg = SvgDocument.Load(prep.InputPath, cancellationToken);
        var (w, h) = (prep.OutputWidth, prep.OutputHeight);
        var pixels = new byte[checked(w * h * 4)];
        svg.Render(pixels, w, h, Matrix3x2.CreateScale((float)prep.SvgScale));
        cancellationToken.ThrowIfCancellationRequested();
        var transparent = false;
        for (var i = 3; i < pixels.Length; i += 4)
        {
            if (pixels[i] != 255)
            {
                transparent = true;
                break;
            }
        }
        var bitmap = wic.CreateBitmapFromMemory((uint)w, (uint)h, PixelFormat.Format32bppPBGRA, pixels, (uint)(w * 4));
        owned.Add(bitmap);
        return (bitmap, transparent);
    }

    /// <summary>印刷・サムネイル用：SVG を長辺 maxDimension 画素で描く（小さな SVG も拡大して描くので粗くならない）。</summary>
    private static SrgbBitmap RenderSvgSrgb(string path, int maxDimension, CancellationToken cancellationToken)
    {
        using var svg = SvgDocument.Load(path, cancellationToken);
        var scale = maxDimension / (double)Math.Max(svg.Width, svg.Height);
        var (w, h) = svg.PixelSize(scale);
        var pixels = new byte[w * h * 4];
        cancellationToken.ThrowIfCancellationRequested();
        svg.Render(pixels, w, h, Matrix3x2.CreateScale((float)scale));
        return new SrgbBitmap(w, h, pixels);
    }
}
