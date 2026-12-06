using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using MediaViewer.Core.Conversion;
using MediaViewer.Core.Diagnostics;
using MediaViewer.Imaging.Decoding;
using MediaViewer.Imaging.Svg;
using Vortice.WIC;
using PixelFormat = Vortice.WIC.PixelFormat;

namespace MediaViewer.Imaging.Conversion;

/// <summary>
/// 画像 → SVG の変換（仕様決定事項 D25）。作り方は2通り。
/// <list type="bullet">
/// <item>埋め込み：画像をそのまま SVG の中に入れる（画質は変わらない）。PNG・JPEG・GIF・WebP で向きの補正が要らない1枚の画像は、
/// 元のファイルの中身をそのまま入れる（撮影日時などの情報も残る）。それ以外は、向きを補正し、色の情報（ICC）を残した PNG にして入れる。</item>
/// <item>輪郭をなぞる：色の境目をなぞって図形にする（拡大しても粗くならないが、細部や色の段階は元の画像と変わる）。
/// sRGB の画素にしてから、大きな画像は約 400 万画素まで縮小してなぞる（時間とメモリを抑えるため）。表示の大きさは元の画像と同じにする。</item>
/// </list>
/// </summary>
public static partial class ImageConverter
{
    /// <summary>輪郭をなぞる画像の画素数の上限（これより大きい画像は縮小してからなぞる）。</summary>
    public const long MaxTracePixels = 4_000_000;

    /// <summary>埋め込む画像を書き込む単位（バイト）。この単位ごとに中断を確かめ、進み具合を報告する。</summary>
    private const int EmbedChunkBytes = 3 * 1024 * 1024;

    private static readonly Guid WebPContainerGuid = new("e094b0e2-67f2-45b3-b0ea-115337ca7cf3");

    private static async Task ExportSvgAsync(ImageConversionPreparation prep, string path, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        if (SvgDocument.IsSvgPath(prep.InputPath)) throw new NotSupportedException("SVG から SVG への変換はできません。");
        if (prep.SvgMethod == SvgExportMethod.Embed)
        {
            await Task.Run(() => WriteEmbeddedSvg(prep, path, progress, cancellationToken), cancellationToken);
        }
        else
        {
            await Task.Run(() => WriteTracedSvg(prep, path, progress, cancellationToken), cancellationToken);
        }
    }

    // ---- 埋め込み ----

    private static void WriteEmbeddedSvg(ImageConversionPreparation prep, string path, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var (mime, data) = EmbeddableImage(prep, cancellationToken);
        progress?.Report(0.3);

        var w = prep.OutputWidth.ToString(CultureInfo.InvariantCulture);
        var h = prep.OutputHeight.ToString(CultureInfo.InvariantCulture);
        var header = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n"
            + $"<svg xmlns=\"http://www.w3.org/2000/svg\" xmlns:xlink=\"http://www.w3.org/1999/xlink\" version=\"1.1\" width=\"{w}\" height=\"{h}\" viewBox=\"0 0 {w} {h}\">\n"
            + $"<image width=\"{w}\" height=\"{h}\" xlink:href=\"data:{mime};base64,";
        const string footer = "\"/>\n</svg>\n";

        using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        stream.Write(Encoding.ASCII.GetBytes(header));
        using (var base64 = new CryptoStream(stream, new ToBase64Transform(), CryptoStreamMode.Write, leaveOpen: true))
        {
            for (var offset = 0; offset < data.Length; offset += EmbedChunkBytes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var count = Math.Min(EmbedChunkBytes, data.Length - offset);
                base64.Write(data, offset, count);
                progress?.Report(0.3 + (offset + count) / (double)data.Length * 0.65);
            }
        }
        stream.Write(Encoding.ASCII.GetBytes(footer));
        progress?.Report(1.0);
    }

    /// <summary>
    /// SVG に埋め込む画像の種類（MIME）と中身。元のファイルをそのまま使えるならそれを、使えなければ PNG に書き直したものを返す。
    /// </summary>
    private static (string Mime, byte[] Data) EmbeddableImage(ImageConversionPreparation prep, CancellationToken cancellationToken)
    {
        string? mime;
        using (var wic = new IWICImagingFactory())
        using (var decoder = wic.CreateDecoderFromFileName(prep.InputPath, FileAccess.Read, DecodeOptions.CacheOnDemand))
        using (var frame = decoder.GetFrame(0))
        {
            var info = Inspect(wic, decoder, frame, prep.InputPath);
            var container = decoder.ContainerFormat;
            mime = decoder.FrameCount > 1 || info.IsCmyk || info.Orientation != ExifOrientation.Normal
                ? null
                : container == ContainerFormatGuids.Png ? "image/png"
                : container == ContainerFormatGuids.Jpeg ? "image/jpeg"
                : container == ContainerFormatGuids.Gif ? "image/gif"
                : container == WebPContainerGuid ? "image/webp"
                : null;
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (mime is not null) return (mime, File.ReadAllBytes(prep.InputPath));

        // 元のファイルをそのまま入れられない画像（BMP・TIFF・向きの補正が要る・CMYK・複数フレーム）：可逆の PNG にして入れる
        var png = Path.Combine(Path.GetTempPath(), $"mediaviewer-svg-{Guid.NewGuid():N}.png");
        try
        {
            EncodeWithWic(prep with { Target = ConversionFormat.Png }, png, progress: null, cancellationToken);
            return ("image/png", File.ReadAllBytes(png));
        }
        finally
        {
            try { if (File.Exists(png)) File.Delete(png); } catch (IOException) { }
        }
    }

    // ---- 輪郭をなぞる ----

    private static void WriteTracedSvg(ImageConversionPreparation prep, string path, IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var bitmap = RenderSrgbRgbaForTrace(prep.InputPath, cancellationToken);
        progress?.Report(0.1);
        var preset = prep.SvgMethod switch
        {
            SvgExportMethod.TracePhoto => SvgTracePreset.Photo,
            SvgExportMethod.TraceMonochrome => SvgTracePreset.Monochrome,
            _ => SvgTracePreset.Illustration,
        };
        var traceProgress = progress is null ? null : new Progress<double>(p => progress.Report(0.1 + p * 0.85));
        var svg = SvgTracer.Trace(bitmap.Pixels, bitmap.Width, bitmap.Height, preset, prep.OutputWidth, prep.OutputHeight,
            traceProgress, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(svg);
        }
        progress?.Report(1.0);
    }

    /// <summary>
    /// 輪郭をなぞるための sRGB の画素（R・G・B・A の順、アルファは乗算していない値）。向きは補正し、
    /// 画素数が <see cref="MaxTracePixels"/> を超える画像は縦横の比を保って縮小する。
    /// </summary>
    internal static SrgbBitmap RenderSrgbRgbaForTrace(string path, CancellationToken cancellationToken)
    {
        using var wic = new IWICImagingFactory();
        using var decoder = wic.CreateDecoderFromFileName(path, FileAccess.Read, DecodeOptions.CacheOnDemand);
        using var frame = decoder.GetFrame(0);
        var info = Inspect(wic, decoder, frame, path);
        var maxDimension = TraceMaxDimension(info.Width, info.Height);
        return RenderSrgb(wic, decoder, frame, info, maxDimension, cancellationToken, PixelFormat.Format32bppRGBA);
    }

    /// <summary>
    /// 画素数が <see cref="MaxTracePixels"/> 以下になる長辺の長さ。縮小後の幅・高さは <see cref="RenderSrgb(IWICImagingFactory, IWICBitmapDecoder, IWICBitmapFrameDecode, SourceInfo, int, CancellationToken, Guid?)"/>
    /// と同じく四捨五入で決まるため、丸めで上限を超えないよう確かめて決める。
    /// </summary>
    internal static int TraceMaxDimension(int width, int height)
    {
        var longSide = Math.Max(width, height);
        var pixels = (double)width * height;
        if (pixels <= MaxTracePixels) return longSide;
        var dimension = Math.Max(1, (int)Math.Floor(longSide * Math.Sqrt(MaxTracePixels / pixels)));
        while (dimension > 1)
        {
            var scale = dimension / (double)longSide;
            var w = Math.Max(1, (long)Math.Round(width * scale));
            var h = Math.Max(1, (long)Math.Round(height * scale));
            if (w * h <= MaxTracePixels) break;
            dimension--;
        }
        return dimension;
    }

    // ---- 確認 ----

    /// <summary>書き出した SVG を読み直し、表示の大きさが正しいことを確かめる。</summary>
    private static void VerifySvg(string path, ImageConversionPreparation prep)
    {
        if (!SvgDocument.IsAvailable)
        {
            AppLog.Warn("SVG の部品がないため、変換結果の読み戻し確認を省略しました");
            return;
        }
        using var svg = SvgDocument.Load(path);
        if (Math.Abs(svg.Width - prep.OutputWidth) > 0.5 || Math.Abs(svg.Height - prep.OutputHeight) > 0.5)
            throw new InvalidDataException($"変換後の SVG の大きさが正しくありません（{svg.Width}x{svg.Height}）。");
    }
}
