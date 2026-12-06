using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using MediaViewer.Core.Conversion;
using MediaViewer.Core.Media;
using MediaViewer.Imaging.Conversion;
using MediaViewer.Imaging.Decoding;
using MediaViewer.Imaging.Svg;
using MediaViewer.Tests.Color;
using MediaViewer.Tests.Svg;
using Vortice.WIC;

namespace MediaViewer.Tests.Conversion;

/// <summary>画像 → SVG の変換（仕様決定事項 D25）と、JPEG の品質（仕様決定事項 D26）。</summary>
[TestClass]
public sealed partial class SvgExportTests
{
    private static string s_dir = null!;
    private static IWICImagingFactory s_wic = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        s_wic = new IWICImagingFactory();
        s_dir = Path.Combine(Path.GetTempPath(), "MediaViewerTests", "svgexport-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(s_dir);
    }

    [ClassCleanup]
    public static void Cleanup()
    {
        s_wic.Dispose();
        try { Directory.Delete(s_dir, true); } catch (IOException) { }
    }

    // ---- ヘルパー ----

    private static string Save(byte[] file, string ext)
    {
        var path = Path.Combine(s_dir, Guid.NewGuid().ToString("N")[..8] + ext);
        File.WriteAllBytes(path, file);
        return path;
    }

    /// <summary>白地（または透明）の中央に、色 (r, g, b) の四角がある画像の BGRA。</summary>
    private static byte[] SquareBgra(int w, int h, (byte R, byte G, byte B) square, bool transparentBackground = false)
    {
        var px = new byte[w * h * 4];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = (y * w + x) * 4;
                var inside = x >= w / 4 && x < w * 3 / 4 && y >= h / 4 && y < h * 3 / 4;
                if (inside) (px[i], px[i + 1], px[i + 2], px[i + 3]) = (square.B, square.G, square.R, 255);
                else if (transparentBackground) (px[i], px[i + 1], px[i + 2], px[i + 3]) = (0, 0, 0, 0);
                else (px[i], px[i + 1], px[i + 2], px[i + 3]) = (255, 255, 255, 255);
            }
        return px;
    }

    private static string SquarePng(int w, int h, (byte R, byte G, byte B) square, bool transparentBackground = false) =>
        Save(TestImageFiles.Encode(s_wic, ContainerFormat.Png, PixelFormat.Format32bppBGRA, w, h, SquareBgra(w, h, square, transparentBackground)), ".png");

    private static async Task<(string Output, ImageConversionPreparation Prep)> ConvertToSvg(string input, SvgExportMethod method,
        CancellationToken cancellationToken = default)
    {
        var prep = ImageConverter.Prepare(input, ConversionFormat.Svg, CancellationToken.None) with { SvgMethod = method };
        var output = ConversionPaths.Suggest(input, ConversionFormat.Svg);
        await ImageConverter.ExecuteAsync(prep, output, overwrite: true, null, null, cancellationToken);
        Assert.IsTrue(File.Exists(output));
        return (output, prep);
    }

    /// <summary>SVG を表示の大きさで描き、BGRA（アルファ乗算済み）の画素にする。</summary>
    private static (int W, int H, byte[] Bgra) RenderSvg(string path)
    {
        using var svg = SvgDocument.Load(path);
        var (w, h) = svg.PixelSize(1);
        var pixels = new byte[w * h * 4];
        svg.Render(pixels, w, h, Matrix3x2.Identity);
        return (w, h, pixels);
    }

    private static (byte B, byte G, byte R, byte A) At(byte[] bgra, int w, int x, int y)
    {
        var i = (y * w + x) * 4;
        return (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]);
    }

    [GeneratedRegex("data:([a-z/]+);base64,([A-Za-z0-9+/=]+)\"")]
    private static partial Regex DataUri();

    // ---- 形式の一覧 ----

    [TestMethod]
    public void SVGは画像の出力形式で_SVGからSVGは選べない()
    {
        Assert.AreEqual(MediaKind.Image, ConversionFormat.Svg.Kind());
        Assert.AreEqual(MediaKind.Video, ConversionFormat.Mp4.Kind());
        Assert.AreEqual(".svg", ConversionFormat.Svg.Extension());
        Assert.AreEqual("SVG", ConversionFormat.Svg.DisplayName());
        Assert.AreEqual(ConversionFormat.Svg, ConversionFormats.FromPath(@"C:\a\b.SVGZ"));
        CollectionAssert.Contains(ConversionFormats.TargetsFor(MediaKind.Image, @"C:\a\photo.jpg").ToArray(), ConversionFormat.Svg);
        CollectionAssert.DoesNotContain(ConversionFormats.TargetsFor(MediaKind.Image, @"C:\a\icon.svg").ToArray(), ConversionFormat.Svg);
    }

    [TestMethod]
    public void SVGからSVGへの変換は断る()
    {
        SvgDocumentTests.RequireSvg();
        var input = Path.Combine(s_dir, "a.svg");
        File.WriteAllText(input, """<svg xmlns="http://www.w3.org/2000/svg" width="4" height="4"/>""", new UTF8Encoding(false));
        Assert.ThrowsExactly<NotSupportedException>(() => ImageConverter.Prepare(input, ConversionFormat.Svg, CancellationToken.None));
    }

    // ---- 埋め込み ----

    [TestMethod]
    public async Task PNGは元のファイルをそのまま埋め込む()
    {
        SvgDocumentTests.RequireSvg();
        var input = SquarePng(40, 20, (255, 0, 0), transparentBackground: true);
        var (output, _) = await ConvertToSvg(input, SvgExportMethod.Embed);

        var text = File.ReadAllText(output);
        StringAssert.Contains(text, "width=\"40\" height=\"20\" viewBox=\"0 0 40 20\"");
        var m = DataUri().Match(text);
        Assert.IsTrue(m.Success);
        Assert.AreEqual("image/png", m.Groups[1].Value);
        CollectionAssert.AreEqual(File.ReadAllBytes(input), Convert.FromBase64String(m.Groups[2].Value), "元の PNG がそのまま入っている");

        var (w, h, px) = RenderSvg(output);
        Assert.AreEqual((40, 20), (w, h));
        Assert.AreEqual(((byte)0, (byte)0, (byte)255, (byte)255), At(px, w, 20, 10), "中央は赤");
        Assert.AreEqual(0, At(px, w, 1, 1).A, "透明な部分は透明のまま");
    }

    [TestMethod]
    public async Task 向きの補正が要るJPEGとBMPはPNGにして埋め込む()
    {
        SvgDocumentTests.RequireSvg();
        // EXIF の向き（90 度回転）が付いた 48×32 の JPEG → 表示は 32×48
        var bgr = new byte[48 * 32 * 3];
        Array.Fill(bgr, (byte)200);
        var jpeg = TestImageFiles.Encode(s_wic, ContainerFormat.Jpeg, PixelFormat.Format24bppBGR, 48, 32, bgr);
        var rotated = Save(TestImageFiles.InsertJpegExif(jpeg, (ushort)ExifOrientation.Rotate90, 1, null), ".jpg");
        var (output, prep) = await ConvertToSvg(rotated, SvgExportMethod.Embed);
        Assert.AreEqual((32, 48), (prep.OutputWidth, prep.OutputHeight));
        var text = File.ReadAllText(output);
        Assert.AreEqual("image/png", DataUri().Match(text).Groups[1].Value);
        Assert.AreEqual((32, 48), (RenderSvg(output).W, RenderSvg(output).H));

        var bmp = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Bmp, PixelFormat.Format24bppBGR, 48, 32, bgr), ".bmp");
        var (bmpOutput, _) = await ConvertToSvg(bmp, SvgExportMethod.Embed);
        Assert.AreEqual("image/png", DataUri().Match(File.ReadAllText(bmpOutput)).Groups[1].Value);
    }

    [TestMethod]
    public async Task 素のJPEGは元のファイルをそのまま埋め込む()
    {
        SvgDocumentTests.RequireSvg();
        var bgr = new byte[16 * 8 * 3];
        Array.Fill(bgr, (byte)120);
        var input = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Jpeg, PixelFormat.Format24bppBGR, 16, 8, bgr), ".jpg");
        var (output, _) = await ConvertToSvg(input, SvgExportMethod.Embed);
        var m = DataUri().Match(File.ReadAllText(output));
        Assert.AreEqual("image/jpeg", m.Groups[1].Value);
        CollectionAssert.AreEqual(File.ReadAllBytes(input), Convert.FromBase64String(m.Groups[2].Value));
    }

    // ---- 輪郭をなぞる ----

    [TestMethod]
    public async Task イラスト向けになぞると図形のSVGになる()
    {
        SvgDocumentTests.RequireSvg();
        var input = SquarePng(64, 64, (255, 0, 0));
        var (output, _) = await ConvertToSvg(input, SvgExportMethod.TraceIllustration);

        var text = File.ReadAllText(output);
        StringAssert.Contains(text, "<path");
        StringAssert.Contains(text, "width=\"64\" height=\"64\" viewBox=\"0 0 64 64\"");
        Assert.IsFalse(text.Contains("base64"), "画像は埋め込まない");
        var (w, _, px) = RenderSvg(output);
        var center = At(px, w, 32, 32);
        Assert.AreEqual(255, center.R, 8, "中央は赤");
        Assert.AreEqual(0, center.G, 8);
        Assert.AreEqual(0, center.B, 8);
    }

    [TestMethod]
    public async Task 白黒でなぞると透明な部分は描かない()
    {
        SvgDocumentTests.RequireSvg();
        var input = SquarePng(64, 64, (0, 0, 0), transparentBackground: true);
        var (output, _) = await ConvertToSvg(input, SvgExportMethod.TraceMonochrome);
        var (w, _, px) = RenderSvg(output);
        Assert.AreEqual(((byte)0, (byte)0, (byte)0, (byte)255), At(px, w, 32, 32), "中央は黒");
        Assert.AreEqual(0, At(px, w, 2, 2).A, "透明だった部分は黒くならない");
    }

    [TestMethod]
    public async Task 写真向けでもなぞれる()
    {
        SvgDocumentTests.RequireSvg();
        var input = SquarePng(48, 32, (0, 128, 255));
        var (output, _) = await ConvertToSvg(input, SvgExportMethod.TracePhoto);
        StringAssert.Contains(File.ReadAllText(output), "viewBox=\"0 0 48 32\"");
    }

    [TestMethod]
    public void 大きな画像は縮小してなぞり_元の大きさで表示する()
    {
        // 2500×2000 = 500 万画素 → 約 400 万画素に縮小する
        var input = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Png, PixelFormat.Format32bppBGRA, 2500, 2000,
            SquareBgra(2500, 2000, (0, 0, 255))), ".png");
        var bitmap = ImageConverter.RenderSrgbRgbaForTrace(input, CancellationToken.None);
        Assert.IsTrue((long)bitmap.Width * bitmap.Height <= ImageConverter.MaxTracePixels, $"{bitmap.Width}x{bitmap.Height}");
        Assert.AreEqual(2500.0 / 2000, (double)bitmap.Width / bitmap.Height, 0.01, "縦横の比を保つ");
        Assert.IsTrue((long)bitmap.Width * bitmap.Height > ImageConverter.MaxTracePixels * 0.99, "必要以上に小さくしない");
        // R・G・B・A の順（アルファは乗算していない）：中央は青
        var i = (bitmap.Height / 2 * bitmap.Width + bitmap.Width / 2) * 4;
        Assert.AreEqual(((byte)0, (byte)0, (byte)255, (byte)255), (bitmap.Pixels[i], bitmap.Pixels[i + 1], bitmap.Pixels[i + 2], bitmap.Pixels[i + 3]));
    }

    [TestMethod]
    public async Task 縮小してなぞったSVGも元の大きさで表示する()
    {
        SvgDocumentTests.RequireSvg();
        var input = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Png, PixelFormat.Format32bppBGRA, 2500, 2000,
            SquareBgra(2500, 2000, (0, 0, 255))), ".png");
        var (output, _) = await ConvertToSvg(input, SvgExportMethod.TraceIllustration);
        var text = File.ReadAllText(output);
        StringAssert.Contains(text, "width=\"2500\" height=\"2000\" viewBox=\"0 0 ");
        Assert.IsFalse(text.Contains("viewBox=\"0 0 2500 2000\""), "なぞったのは縮小した画像");
        using var svg = SvgDocument.Load(output);
        Assert.AreEqual((2500f, 2000f), (svg.Width, svg.Height));
    }

    [TestMethod]
    public async Task なぞる途中で中断すると出力を残さない()
    {
        SvgDocumentTests.RequireSvg();
        var input = SquarePng(64, 64, (255, 0, 0));
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAsync<OperationCanceledException>(() => ConvertToSvgNoCheck(input, cts.Token));
        Assert.IsFalse(File.Exists(ConversionPaths.Suggest(input, ConversionFormat.Svg)));
        var name = Path.GetFileNameWithoutExtension(input);
        Assert.AreEqual(0, Directory.GetFiles(s_dir, $"~{name}.converting-*").Length, "一時ファイルが残らない");
    }

    private static Task ConvertToSvgNoCheck(string input, CancellationToken cancellationToken)
    {
        var prep = ImageConverter.Prepare(input, ConversionFormat.Svg, CancellationToken.None) with { SvgMethod = SvgExportMethod.TracePhoto };
        return ImageConverter.ExecuteAsync(prep, ConversionPaths.Suggest(input, ConversionFormat.Svg), overwrite: true, null, null, cancellationToken);
    }

    // ---- JPEG の品質 ----

    [TestMethod]
    public async Task JPEGの品質を選べて_既定は92()
    {
        // 細かい模様の画像は品質による大きさの差が出やすい
        var rnd = new Random(1);
        var bgr = new byte[128 * 128 * 3];
        rnd.NextBytes(bgr);
        var input = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Png, PixelFormat.Format24bppBGR, 128, 128, bgr), ".png");
        var prep = ImageConverter.Prepare(input, ConversionFormat.Jpeg, CancellationToken.None);
        Assert.AreEqual(92, prep.JpegQuality);

        var sizes = new Dictionary<int, long>();
        foreach (var quality in new[] { 0, 92, 100 })
        {
            var output = Path.Combine(s_dir, $"q{quality}.jpg");
            await ImageConverter.ExecuteAsync(prep with { JpegQuality = quality }, output, overwrite: true, null, null, CancellationToken.None);
            sizes[quality] = new FileInfo(output).Length;
        }
        Assert.IsTrue(sizes[0] < sizes[92] && sizes[92] < sizes[100], string.Join(", ", sizes.Select(kv => $"{kv.Key}:{kv.Value}")));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => prep with { JpegQuality = 101 });
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => prep with { JpegQuality = -1 });
    }
}
