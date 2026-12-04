using System.Diagnostics;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using MediaViewer.Imaging.Graphics;
using MediaViewer.Imaging.Svg;
using MediaViewer.Tests.Color;
using Vortice.WIC;

namespace MediaViewer.Tests.Svg;

/// <summary>SVG の読み込みと描画（mvsvg.dll / resvg）。DLL がない環境（build/resvg/build.ps1 未実行）では結論保留にする。</summary>
[TestClass]
public sealed class SvgDocumentTests
{
    private static string s_dir = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        s_dir = Path.Combine(Path.GetTempPath(), "MediaViewerTests", "svg-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(s_dir);
    }

    [ClassCleanup]
    public static void Cleanup()
    {
        try { Directory.Delete(s_dir, true); } catch (IOException) { }
    }

    internal static void RequireSvg()
    {
        if (!SvgDocument.IsAvailable) Assert.Inconclusive("SVG の描画部品（mvsvg.dll）がありません。build/resvg/build.ps1 を実行してください。");
    }

    private static SvgDocument Parse(string svg) => SvgDocument.Parse(Encoding.UTF8.GetBytes(svg), null);

    private static byte[] Render(SvgDocument svg, int w, int h, Matrix3x2 transform)
    {
        var pixels = new byte[w * h * 4];
        svg.Render(pixels, w, h, transform);
        return pixels;
    }

    /// <summary>画素 i の (B, G, R, A)。</summary>
    private static (byte B, byte G, byte R, byte A) Pixel(byte[] bgra, int i) => (bgra[i * 4], bgra[i * 4 + 1], bgra[i * 4 + 2], bgra[i * 4 + 3]);

    private static string Save(string name, byte[] data)
    {
        var path = Path.Combine(s_dir, name);
        File.WriteAllBytes(path, data);
        return path;
    }

    // ---- 色の並び ----

    [TestMethod]
    public void 描いた画素はBGRAの順でアルファ乗算済み()
    {
        RequireSvg();
        using var svg = Parse("""
            <svg xmlns="http://www.w3.org/2000/svg" width="4" height="1">
              <rect x="0" width="1" height="1" fill="#ff0000"/>
              <rect x="1" width="1" height="1" fill="#00ff00"/>
              <rect x="2" width="1" height="1" fill="#0000ff"/>
              <rect x="3" width="1" height="1" fill="#ffffff" fill-opacity="0.5"/>
            </svg>
            """);
        var p = Render(svg, 4, 1, Matrix3x2.Identity);
        Assert.AreEqual(((byte)0, (byte)0, (byte)255, (byte)255), Pixel(p, 0), "赤");
        Assert.AreEqual(((byte)0, (byte)255, (byte)0, (byte)255), Pixel(p, 1), "緑");
        Assert.AreEqual(((byte)255, (byte)0, (byte)0, (byte)255), Pixel(p, 2), "青");
        var half = Pixel(p, 3);
        Assert.AreEqual(128, half.A, 1, "半透明の不透明度");
        Assert.AreEqual(half.A, half.R, "アルファ乗算済み（白×0.5 = 0.5）");
        Assert.AreEqual(half.A, half.G);
        Assert.AreEqual(half.A, half.B);
    }

    [TestMethod]
    public void RGBAからBGRAへの並べ替えはRとBだけを入れ替える()
    {
        // ベクトル化した部分と端数の部分の両方を通るよう、半端な数の画素にする
        var count = Vector<uint>.Count * 3 + 3;
        var rgba = new byte[count * 4];
        for (var i = 0; i < count; i++)
        {
            rgba[i * 4] = (byte)(i + 1);       // R
            rgba[i * 4 + 1] = (byte)(i + 50);  // G
            rgba[i * 4 + 2] = (byte)(i + 100); // B
            rgba[i * 4 + 3] = (byte)(i + 150); // A
        }
        SvgDocument.RgbaToBgra(System.Runtime.InteropServices.MemoryMarshal.Cast<byte, uint>(rgba.AsSpan()));
        for (var i = 0; i < count; i++)
        {
            Assert.AreEqual((byte)(i + 100), rgba[i * 4], $"{i}: B");
            Assert.AreEqual((byte)(i + 50), rgba[i * 4 + 1], $"{i}: G");
            Assert.AreEqual((byte)(i + 1), rgba[i * 4 + 2], $"{i}: R");
            Assert.AreEqual((byte)(i + 150), rgba[i * 4 + 3], $"{i}: A");
        }
    }

    // ---- 大きさ ----

    [TestMethod]
    [DataRow("width=\"120\" height=\"80\"", 120f, 80f)]
    [DataRow("viewBox=\"0 0 50 30\"", 50f, 30f)]
    [DataRow("width=\"200\" viewBox=\"0 0 50 30\"", 200f, 120f)]
    [DataRow("width=\"10mm\" height=\"5mm\"", 37.795277f, 18.897638f)]
    public void 大きさはwidth_height_viewBox_単位から決まる(string attributes, float width, float height)
    {
        RequireSvg();
        using var svg = Parse($"<svg xmlns=\"http://www.w3.org/2000/svg\" {attributes}><rect width=\"1\" height=\"1\"/></svg>");
        Assert.AreEqual(width, svg.Width, 0.01f);
        Assert.AreEqual(height, svg.Height, 0.01f);
    }

    [TestMethod]
    public void 画素数は端数を切り上げる()
    {
        RequireSvg();
        using var svg = Parse("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"100.5\" height=\"50\"/>");
        Assert.AreEqual((101, 50), svg.PixelSize(1));
        Assert.AreEqual((201, 100), svg.PixelSize(2));
        Assert.AreEqual((1, 1), svg.PixelSize(0.001), "最低 1 画素");
    }

    // ---- 変換（位置・倍率） ----

    [TestMethod]
    public void 範囲と倍率を指定して描ける()
    {
        RequireSvg();
        using var svg = Parse("""
            <svg xmlns="http://www.w3.org/2000/svg" width="100" height="100">
              <rect x="0" width="50" height="100" fill="#ff0000"/>
              <rect x="50" width="50" height="100" fill="#0000ff"/>
            </svg>
            """);
        // SVG の x=50〜60 を 2 倍で 20×20 に描く → すべて青
        var p = Render(svg, 20, 20, Matrix3x2.CreateTranslation(-50, -10) * Matrix3x2.CreateScale(2));
        for (var i = 0; i < 400; i++) Assert.AreEqual(((byte)255, (byte)0, (byte)0, (byte)255), Pixel(p, i), $"画素 {i}");
    }

    [TestMethod]
    public void 変換の行列の要素を正しい順で渡す()
    {
        RequireSvg();
        // 左が赤・右が青の 2×1 を、x と y を入れ替える行列で 1×2 に描く → 上が赤・下が青
        using var svg = Parse("""
            <svg xmlns="http://www.w3.org/2000/svg" width="2" height="1">
              <rect x="0" width="1" height="1" fill="#ff0000"/>
              <rect x="1" width="1" height="1" fill="#0000ff"/>
            </svg>
            """);
        var p = Render(svg, 1, 2, new Matrix3x2(0, 1, 1, 0, 0, 0));
        Assert.AreEqual(((byte)0, (byte)0, (byte)255, (byte)255), Pixel(p, 0), "上は赤");
        Assert.AreEqual(((byte)255, (byte)0, (byte)0, (byte)255), Pixel(p, 1), "下は青");
    }

    // ---- 書き方の対応 ----

    [TestMethod]
    public void style要素のCSSクラスとrgbaの色を使える()
    {
        RequireSvg();
        using var svg = Parse("""
            <svg xmlns="http://www.w3.org/2000/svg" width="2" height="1">
              <style>.blue { fill: #0000ff } #second { fill: rgba(0, 255, 0, 1) }</style>
              <rect class="blue" x="0" width="1" height="1" fill="#ff0000"/>
              <rect id="second" x="1" width="1" height="1"/>
            </svg>
            """);
        var p = Render(svg, 2, 1, Matrix3x2.Identity);
        Assert.AreEqual(((byte)255, (byte)0, (byte)0, (byte)255), Pixel(p, 0), "クラスの指定が fill 属性より優先");
        Assert.AreEqual(((byte)0, (byte)255, (byte)0, (byte)255), Pixel(p, 1));
    }

    [TestMethod]
    public void 文字をPCのフォントで描き_文字を含むことがわかる()
    {
        RequireSvg();
        using var svg = Parse("""
            <svg xmlns="http://www.w3.org/2000/svg" width="80" height="60">
              <text x="5" y="50" font-family="Arial, sans-serif" font-size="48" fill="#000">Ag</text>
            </svg>
            """);
        Assert.IsTrue(svg.HasText);
        var p = Render(svg, 80, 60, Matrix3x2.Identity);
        var painted = Enumerable.Range(0, 80 * 60).Count(i => p[i * 4 + 3] > 0);
        Assert.IsTrue(painted > 100, $"文字の画素が描かれる（{painted}）");

        using var noText = Parse("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"1\" height=\"1\"><rect width=\"1\" height=\"1\"/></svg>");
        Assert.IsFalse(noText.HasText);
    }

    // ---- 外部の画像 ----

    [TestMethod]
    public void 外部の画像は同じフォルダからの相対的な場所だけ読む()
    {
        RequireSvg();
        using var wic = new IWICImagingFactory();
        var png = TestImageFiles.Encode(wic, ContainerFormat.Png, Vortice.WIC.PixelFormat.Format32bppBGRA, 2, 2,
            Enumerable.Repeat(new byte[] { 0, 0, 255, 255 }, 4).SelectMany(b => b).ToArray());
        var dir = Path.Combine(s_dir, "ext-" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(Path.Combine(dir, "sub"));
        var pngPath = Path.Combine(dir, "sub", "red.png");
        File.WriteAllBytes(pngPath, png);

        string Svg(string href) =>
            $"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"4\" height=\"4\"><image href=\"{href}\" width=\"4\" height=\"4\"/></svg>";

        int RedPixels(string name, string href)
        {
            var path = Path.Combine(dir, name);
            File.WriteAllText(path, Svg(href));
            using var svg = SvgDocument.Load(path);
            var p = Render(svg, 4, 4, Matrix3x2.Identity);
            return Enumerable.Range(0, 16).Count(i => Pixel(p, i) == (0, 0, 255, 255));
        }

        Assert.AreEqual(16, RedPixels("relative.svg", "sub/red.png"), "相対的な場所は読む");
        Assert.AreEqual(0, RedPixels("absolute.svg", pngPath), "絶対パスは読まない");
        Assert.AreEqual(0, RedPixels("fileuri.svg", new Uri(pngPath).AbsoluteUri), "file: の URL は読まない");
        Assert.AreEqual(0, RedPixels("unc.svg", @"\\localhost\share\red.png"), "ネットワーク上の場所は読まない");
        Assert.AreEqual(0, RedPixels("slash.svg", "//localhost/share/red.png"), "ネットワーク上の場所は読まない");

        // メモリから読んだ SVG（フォルダなし）は、相対的な場所も読まない
        using var memory = Parse(Svg("sub/red.png"));
        Assert.AreEqual(0, Enumerable.Range(0, 16).Count(i => Pixel(Render(memory, 4, 4, Matrix3x2.Identity), i) == (0, 0, 255, 255)));
    }

    // ---- 壊れた・悪意のある SVG ----

    [TestMethod]
    [DataRow("")]
    [DataRow("これは SVG ではありません")]
    [DataRow("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"><rect")]
    [DataRow("<html><body>svg ではない XML</body></html>")]
    [DataRow("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"0\" height=\"10\"/>")]
    public void 壊れたSVGはSvgExceptionになる(string text)
    {
        RequireSvg();
        var path = Save(Guid.NewGuid().ToString("N")[..8] + ".svg", Encoding.UTF8.GetBytes(text));
        var e = Assert.ThrowsExactly<SvgException>(() => SvgDocument.Load(path));
        Assert.IsFalse(string.IsNullOrWhiteSpace(e.Message));
    }

    [TestMethod]
    public void 深い入れ子でもアプリが落ちない()
    {
        RequireSvg();
        var depth = 20000;
        var text = new StringBuilder("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\">");
        for (var i = 0; i < depth; i++) text.Append("<g>");
        text.Append("<rect width=\"10\" height=\"10\"/>");
        for (var i = 0; i < depth; i++) text.Append("</g>");
        text.Append("</svg>");
        try
        {
            using var svg = Parse(text.ToString());
            Render(svg, 10, 10, Matrix3x2.Identity);
        }
        catch (SvgException)
        {
            // 開けないと伝えるのは正しい動作（落ちないことを確かめる）
        }
    }

    [TestMethod]
    public void 実体参照の大量展開は止める()
    {
        RequireSvg();
        var text = new StringBuilder("<?xml version=\"1.0\"?><!DOCTYPE svg [<!ENTITY a0 \"ははははははははははは\">");
        for (var i = 1; i <= 12; i++) text.Append($"<!ENTITY a{i} \"{string.Concat(Enumerable.Repeat($"&a{i - 1};", 10))}\">");
        text.Append("]><svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\"><text>&a12;</text></svg>");
        var watch = Stopwatch.StartNew();
        try
        {
            using var svg = Parse(text.ToString());
        }
        catch (SvgException)
        {
        }
        Assert.IsTrue(watch.Elapsed < TimeSpan.FromSeconds(10), $"すぐに終わる（{watch.Elapsed}）");
    }

    // ---- SVGZ ----

    [TestMethod]
    public void SVGZを読める()
    {
        RequireSvg();
        var svg = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"30\" height=\"20\"><text y=\"15\">あ</text></svg>";
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true))
        {
            gzip.Write(Encoding.UTF8.GetBytes(svg));
        }
        var path = Save("compressed.svgz", compressed.ToArray());
        using var doc = SvgDocument.Load(path);
        Assert.AreEqual(30f, doc.Width);
        Assert.AreEqual(20f, doc.Height);
        Assert.IsTrue(doc.HasText, "SVGZ の中の文字も見つける");
    }

    [TestMethod]
    public void 壊れたSVGZはSvgExceptionになる()
    {
        RequireSvg();
        var path = Save("broken.svgz", [0x1F, 0x8B, 0x08, 0x00, 1, 2, 3, 4, 5, 6, 7, 8, 9]);
        Assert.ThrowsExactly<SvgException>(() => SvgDocument.Load(path));
    }

    [TestMethod]
    public void 文字の判定はつなぎ目をまたいでも見つける()
    {
        // 展開の区切り（64KB）をまたぐ位置にタグを置く
        var head = new string(' ', 64 * 1024 - 3);
        var svg = Encoding.UTF8.GetBytes($"<svg>{head}<text>x</text></svg>");
        using var compressed = new MemoryStream();
        using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
        {
            gzip.Write(svg);
        }
        Assert.IsTrue(SvgDocument.ContainsText(compressed.ToArray()));
        Assert.IsTrue(SvgDocument.ContainsText(svg));
        Assert.IsFalse(SvgDocument.ContainsText("<svg><rect/><title>text</title></svg>"u8));
    }

    // ---- 表示用のビットマップ ----

    [TestMethod]
    public void 表示用のビットマップは指定の倍率で描きDirect2Dで正しい色になる()
    {
        RequireSvg();
        var path = Save("display.svg", Encoding.UTF8.GetBytes("""
            <svg xmlns="http://www.w3.org/2000/svg" width="3" height="2">
              <rect width="3" height="2" fill="#ff0000"/>
              <rect x="2" width="1" height="2" fill="#0000ff"/>
            </svg>
            """));
        using var device = GraphicsDevice.Create();
        using var image = SvgRaster.Load(device, path, (w, h) => 2.0, CancellationToken.None);
        Assert.AreEqual(6, image.PixelWidth);
        Assert.AreEqual(4, image.PixelHeight);
        Assert.AreEqual(2.0, image.RasterScale);
        Assert.AreEqual(3.0, image.ContentWidth, "表示上の大きさは SVG の大きさ");
        Assert.AreEqual(2.0, image.ContentHeight);
        Assert.AreEqual(0.5f, image.UprightMatrix.M11, 1e-6f, "ビットマップの 1 画素は SVG の 0.5px");

        using var ctx = device.CreateDeviceContext();
        var px = D2DTestRenderer.Draw(ctx, image.Image, 6, 4);
        CollectionAssert.AreEqual(new[] { 1f, 0f, 0f, 1f }, px[0], "左上は赤（R が先頭）");
        CollectionAssert.AreEqual(new[] { 0f, 0f, 1f, 1f }, px[5], "右上は青");
    }

    [TestMethod]
    public void 表示用のビットマップは画素数の上限に収める()
    {
        RequireSvg();
        using var svg = Parse("<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"20000\" height=\"10000\"/>");
        var scale = SvgRaster.FitScale(svg, 1.0, 16384, SvgRaster.MaxBasePixels);
        var (w, h) = svg.PixelSize(scale);
        Assert.IsTrue(w <= 16384 && h <= 16384, $"{w}x{h}");
        Assert.IsTrue((long)w * h <= SvgRaster.MaxBasePixels, $"{w}x{h}");
        Assert.AreEqual(1.5, SvgRaster.FitScale(svg, 1.5, int.MaxValue, long.MaxValue), "上限に掛からなければそのまま");
    }
}
