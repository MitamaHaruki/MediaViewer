using System.Text;
using MediaViewer.Core.Conversion;
using MediaViewer.Imaging.Conversion;
using MediaViewer.Tests.Svg;
using Vortice.WIC;

namespace MediaViewer.Tests.Conversion;

/// <summary>SVG → 画像の変換（仕様決定事項 D22）。</summary>
[TestClass]
public sealed class SvgConversionTests
{
    private static string s_dir = null!;

    // 透明な背景に、左半分が赤・右半分が青の 20×10
    private const string HalfAndHalf = """
        <svg xmlns="http://www.w3.org/2000/svg" width="20" height="10">
          <rect x="0" y="2" width="10" height="6" fill="#ff0000"/>
          <rect x="10" y="2" width="10" height="6" fill="#0000ff"/>
        </svg>
        """;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        s_dir = Path.Combine(Path.GetTempPath(), "MediaViewerTests", "svgconv-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(s_dir);
    }

    [ClassCleanup]
    public static void Cleanup()
    {
        try { Directory.Delete(s_dir, true); } catch (IOException) { }
    }

    private static string SaveSvg(string text, string ext = ".svg")
    {
        var path = Path.Combine(s_dir, Guid.NewGuid().ToString("N")[..8] + ext);
        File.WriteAllText(path, text, new UTF8Encoding(false));
        return path;
    }

    private static async Task<(string Output, ImageConversionPreparation Prep)> Convert(string input, ConversionFormat target, double scale)
    {
        var prep = ImageConverter.Prepare(input, target, scale, CancellationToken.None);
        var output = ConversionPaths.Suggest(input, target);
        await ImageConverter.ExecuteAsync(prep, output, overwrite: true, FfmpegTools.Locate(), null, CancellationToken.None);
        Assert.IsTrue(File.Exists(output));
        return (output, prep);
    }

    /// <summary>出力を BGRA（ストレートアルファ）で読み戻す。</summary>
    private static (int W, int H, byte[] Bgra) ReadPixels(string path)
    {
        using var wic = new IWICImagingFactory();
        using var decoder = wic.CreateDecoderFromFileName(path, FileAccess.Read, DecodeOptions.CacheOnLoad);
        using var frame = decoder.GetFrame(0);
        using var converter = wic.CreateFormatConverter();
        converter.Initialize(frame, PixelFormat.Format32bppBGRA, BitmapDitherType.None, null, 0, BitmapPaletteType.Custom);
        var (w, h) = (converter.Size.Width, converter.Size.Height);
        var pixels = new byte[w * h * 4];
        converter.CopyPixels((uint)(w * 4), pixels);
        return (w, h, pixels);
    }

    private static (byte B, byte G, byte R, byte A) At(byte[] bgra, int w, int x, int y)
    {
        var i = (y * w + x) * 4;
        return (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]);
    }

    [TestMethod]
    public void 倍率ごとの出力の大きさを求める()
    {
        SvgDocumentTests.RequireSvg();
        var input = SaveSvg(HalfAndHalf);
        CollectionAssert.AreEqual(new[] { (20, 10), (40, 20), (80, 40), (160, 80) },
            ImageConverter.SvgOutputSizes(input, CancellationToken.None).ToArray());
        CollectionAssert.AreEqual(new[] { 1.0, 2.0, 4.0, 8.0 }, ImageConverter.SvgScales.ToArray());
    }

    [TestMethod]
    public async Task PNGへは選んだ倍率で描き透過を保つ()
    {
        SvgDocumentTests.RequireSvg();
        var input = SaveSvg(HalfAndHalf);
        var (output, prep) = await Convert(input, ConversionFormat.Png, 2);
        Assert.AreEqual((40, 20), (prep.OutputWidth, prep.OutputHeight));
        Assert.IsTrue(prep.HasTransparency, "背景が透明");
        Assert.IsTrue(prep.Notices.Any(n => n.Contains("40×20") && n.Contains("2 倍")), string.Join(" / ", prep.Notices));

        var (w, h, px) = ReadPixels(output);
        Assert.AreEqual((40, 20), (w, h));
        Assert.AreEqual(((byte)0, (byte)0, (byte)255, (byte)255), At(px, w, 5, 10), "左は赤");
        Assert.AreEqual(((byte)255, (byte)0, (byte)0, (byte)255), At(px, w, 35, 10), "右は青");
        Assert.AreEqual(0, At(px, w, 5, 1).A, "上の余白は透明");
    }

    [TestMethod]
    public async Task JPEGへは透明な部分を白で塗り事前に知らせる()
    {
        SvgDocumentTests.RequireSvg();
        var input = SaveSvg(HalfAndHalf);
        var (output, prep) = await Convert(input, ConversionFormat.Jpeg, 1);
        Assert.IsTrue(prep.Notices.Any(n => n.Contains("白で塗りつぶします")), string.Join(" / ", prep.Notices));
        var (w, _, px) = ReadPixels(output);
        var corner = At(px, w, 0, 0);
        Assert.IsTrue(corner.R > 245 && corner.G > 245 && corner.B > 245, $"余白は白（{corner}）");
        var red = At(px, w, 4, 5);
        Assert.IsTrue(red.R > 220 && red.G < 40 && red.B < 40, $"赤のまま（{red}）");
    }

    [TestMethod]
    public async Task 不透明なSVGは透過なしで保存する()
    {
        SvgDocumentTests.RequireSvg();
        var input = SaveSvg("""
            <svg xmlns="http://www.w3.org/2000/svg" width="8" height="8">
              <rect width="8" height="8" fill="#00ff00"/>
            </svg>
            """);
        var (output, prep) = await Convert(input, ConversionFormat.Png, 4);
        Assert.IsFalse(prep.HasTransparency);
        using var wic = new IWICImagingFactory();
        using var decoder = wic.CreateDecoderFromFileName(output, FileAccess.Read, DecodeOptions.CacheOnLoad);
        using var frame = decoder.GetFrame(0);
        Assert.AreEqual(PixelFormat.Format24bppBGR, frame.PixelFormat, "アルファのない形式で保存");
    }

    [TestMethod]
    public void 大きすぎる倍率は理由を添えて断る()
    {
        SvgDocumentTests.RequireSvg();
        // 1辺の上限（16384）を超える
        var wide = SaveSvg("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"3000\" height=\"1000\"/>");
        var e = Assert.ThrowsExactly<NotSupportedException>(() => ImageConverter.Prepare(wide, ConversionFormat.Png, 8, CancellationToken.None));
        StringAssert.Contains(e.Message, "倍率を下げて");
        Assert.AreEqual(12000, ImageConverter.Prepare(wide, ConversionFormat.Png, 4, CancellationToken.None).OutputWidth, "4 倍なら収まる");

        // 1辺は収まるが、全体の画素数の上限（約 6,700 万）を超える
        var square = SaveSvg("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"3000\" height=\"3000\"/>");
        e = Assert.ThrowsExactly<NotSupportedException>(() => ImageConverter.Prepare(square, ConversionFormat.Png, 4, CancellationToken.None));
        StringAssert.Contains(e.Message, "6,700 万画素");

        // WebP は 16383 画素まで
        var webp = SaveSvg("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"2048\" height=\"100\"/>");
        Assert.ThrowsExactly<NotSupportedException>(() => ImageConverter.Prepare(webp, ConversionFormat.WebP, 8, CancellationToken.None));
        Assert.AreEqual(16384, ImageConverter.Prepare(webp, ConversionFormat.Png, 8, CancellationToken.None).OutputWidth);
    }

    [TestMethod]
    public void 文字を含むSVGはフォントについて知らせる()
    {
        SvgDocumentTests.RequireSvg();
        var input = SaveSvg("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"40\" height=\"20\"><text y=\"15\">abc</text></svg>");
        var prep = ImageConverter.Prepare(input, ConversionFormat.Png, 1, CancellationToken.None);
        Assert.IsTrue(prep.Notices.Any(n => n.Contains("フォント")), string.Join(" / ", prep.Notices));
    }

    /// <summary>
    /// WebP の変換には FFmpeg、変換後の確認（読み戻し）には WIC の WebP デコーダーが要る。
    /// Windows Server（GitHub Actions など）には WebP のデコーダーが無いことがあるので、そのときは結論保留にする。
    /// </summary>
    private static void RequireWebPSupport()
    {
        if (FfmpegTools.Locate() is null) Assert.Inconclusive("FFmpeg が見つかりません");
        var probe = Path.Combine(s_dir, Guid.NewGuid().ToString("N")[..8] + ".webp");
        File.WriteAllBytes(probe, System.Convert.FromBase64String(ImageConverterTests.TinyWebP));
        try
        {
            ReadPixels(probe);
        }
        catch (Exception e) when (e is SharpGen.Runtime.SharpGenException or InvalidDataException)
        {
            Assert.Inconclusive($"この環境の WIC は WebP を読めません（{e.Message}）");
        }
    }

    [TestMethod]
    public async Task WebPへは可逆圧縮で保存する()
    {
        SvgDocumentTests.RequireSvg();
        RequireWebPSupport();
        var input = SaveSvg(HalfAndHalf);
        var (output, prep) = await Convert(input, ConversionFormat.WebP, 2);
        Assert.IsFalse(prep.Notices.Any(n => n.Contains("非可逆")), "SVG は可逆圧縮で保存する");
        var head = File.ReadAllBytes(output).AsSpan(0, 12);
        Assert.IsTrue(head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WEBP"u8), "WebP のファイル");
    }

    [TestMethod]
    public void 印刷とサムネイル用には小さなSVGも長辺に合わせて拡大して描く()
    {
        SvgDocumentTests.RequireSvg();
        var input = SaveSvg(HalfAndHalf);
        var bitmap = ImageConverter.RenderSrgb(input, 400, CancellationToken.None);
        Assert.AreEqual((400, 200), (bitmap.Width, bitmap.Height));
        var i = (100 * 400 + 100) * 4;
        Assert.AreEqual(((byte)0, (byte)0, (byte)255, (byte)255), (bitmap.Pixels[i], bitmap.Pixels[i + 1], bitmap.Pixels[i + 2], bitmap.Pixels[i + 3]), "BGRA の赤");
    }

    [TestMethod]
    public void SVGはすべての画像形式へ変換できる()
    {
        CollectionAssert.AreEquivalent(
            new[] { ConversionFormat.Png, ConversionFormat.Jpeg, ConversionFormat.Bmp, ConversionFormat.Gif, ConversionFormat.WebP, ConversionFormat.Tiff },
            ConversionFormats.TargetsFor(Core.Media.MediaKind.Image, @"C:\a\icon.svg").ToArray());
    }
}
