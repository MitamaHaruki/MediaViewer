using MediaViewer.Core.Conversion;
using MediaViewer.Imaging.Conversion;
using MediaViewer.Imaging.Decoding;
using MediaViewer.Tests.Color;
using SharpGen.Runtime;
using Vortice.WIC;

namespace MediaViewer.Tests.Conversion;

/// <summary>トリミングの保存・上書き・コピー（仕様決定事項 D27）。</summary>
[TestClass]
public sealed class CropTests
{
    private static string s_dir = null!;
    private static IWICImagingFactory s_wic = null!;

    [ClassInitialize]
    public static void Init(TestContext _)
    {
        s_wic = new IWICImagingFactory();
        s_dir = Path.Combine(Path.GetTempPath(), "MediaViewerTests", "crop-" + Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(s_dir);
    }

    [ClassCleanup]
    public static void Cleanup()
    {
        s_wic.Dispose();
        try { Directory.Delete(s_dir, true); } catch (IOException) { }
    }

    private static string Save(byte[] file, string ext)
    {
        var path = Path.Combine(s_dir, Guid.NewGuid().ToString("N")[..8] + ext);
        File.WriteAllBytes(path, file);
        return path;
    }

    /// <summary>4×2 マスの色ブロック（1マス cell 画素）の BGR。左上から 赤・緑・青・黄 ／ 黒・白・水色・紫。</summary>
    private static readonly (byte R, byte G, byte B)[,] Colors =
    {
        { (255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 0) },
        { (0, 0, 0), (255, 255, 255), (0, 255, 255), (255, 0, 255) },
    };

    private static byte[] Blocks(int cell)
    {
        var (w, h) = (4 * cell, 2 * cell);
        var bgr = new byte[w * h * 3];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var c = Colors[y / cell, x / cell];
                var i = (y * w + x) * 3;
                (bgr[i], bgr[i + 1], bgr[i + 2]) = (c.B, c.G, c.R);
            }
        return bgr;
    }

    private static (int W, int H, byte[] Bgra) ReadPixels(string path)
    {
        using var decoder = s_wic.CreateDecoderFromFileName(path, FileAccess.Read, DecodeOptions.CacheOnLoad);
        using var frame = decoder.GetFrame(0);
        return ReadPixels(frame);
    }

    private static (int W, int H, byte[] Bgra) ReadPixels(byte[] file)
    {
        using var stream = new MemoryStream(file);
        using var decoder = s_wic.CreateDecoderFromStream(stream, DecodeOptions.CacheOnLoad);
        using var frame = decoder.GetFrame(0);
        return ReadPixels(frame);
    }

    private static (int W, int H, byte[] Bgra) ReadPixels(IWICBitmapFrameDecode frame)
    {
        using var converter = s_wic.CreateFormatConverter();
        converter.Initialize(frame, PixelFormat.Format32bppBGRA, BitmapDitherType.None, null, 0, BitmapPaletteType.Custom);
        var (w, h) = (converter.Size.Width, converter.Size.Height);
        var pixels = new byte[w * h * 4];
        converter.CopyPixels((uint)(w * 4), pixels);
        return (w, h, pixels);
    }

    private static void AssertColor((byte R, byte G, byte B) expected, byte[] bgra, int w, int x, int y, string message)
    {
        var i = (y * w + x) * 4;
        Assert.AreEqual(expected.R, bgra[i + 2], 40, message + " R");
        Assert.AreEqual(expected.G, bgra[i + 1], 40, message + " G");
        Assert.AreEqual(expected.B, bgra[i], 40, message + " B");
    }

    [TestMethod]
    public void 範囲は画像の中だけで_出力の大きさは切り抜いた大きさになる()
    {
        var input = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Png, PixelFormat.Format24bppBGR, 64, 32, Blocks(16)), ".png");
        var prep = ImageConverter.Prepare(input, ConversionFormat.Png, CancellationToken.None);
        var cropped = prep.WithCrop(new PixelRect(16, 0, 32, 16));
        Assert.AreEqual((32, 16), (cropped.OutputWidth, cropped.OutputHeight));
        Assert.AreEqual(new PixelRect(16, 0, 32, 16), cropped.Crop);
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => prep.WithCrop(new PixelRect(40, 0, 32, 16)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => prep.WithCrop(new PixelRect(-1, 0, 8, 8)));
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => prep.WithCrop(new PixelRect(0, 0, 0, 8)));
        Assert.ThrowsExactly<InvalidOperationException>(() => cropped.WithCrop(new PixelRect(0, 0, 8, 8)));
    }

    [TestMethod]
    [DataRow(ConversionFormat.Png, ".png")]
    [DataRow(ConversionFormat.Jpeg, ".jpg")]
    [DataRow(ConversionFormat.Bmp, ".bmp")]
    [DataRow(ConversionFormat.Tiff, ".tif")]
    public async Task 切り抜いた範囲だけを保存する(ConversionFormat target, string ext)
    {
        var input = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Png, PixelFormat.Format24bppBGR, 64, 32, Blocks(16)), ".png");
        // 2列目〜3列目の上の段（緑・青）
        var prep = ImageConverter.Prepare(input, target, CancellationToken.None).WithCrop(new PixelRect(16, 0, 32, 16));
        var output = Path.Combine(s_dir, Guid.NewGuid().ToString("N")[..8] + ext);
        await ImageConverter.ExecuteAsync(prep, output, overwrite: false, null, null, CancellationToken.None);
        var (w, h, px) = ReadPixels(output);
        Assert.AreEqual((32, 16), (w, h));
        AssertColor(Colors[0, 1], px, w, 8, 8, "左は緑");
        AssertColor(Colors[0, 2], px, w, 24, 8, "右は青");
    }

    [TestMethod]
    public async Task 範囲は表示と同じ向きの座標で切り抜く()
    {
        // 横 64×縦 32 の JPEG に「時計回りに 90 度回して表示」の向き → 表示は横 32×縦 64
        var jpeg = TestImageFiles.Encode(s_wic, ContainerFormat.Jpeg, PixelFormat.Format24bppBGR, 64, 32, Blocks(16));
        var input = Save(TestImageFiles.InsertJpegExif(jpeg, (ushort)ExifOrientation.Rotate90, 1, null), ".jpg");
        var prep = ImageConverter.Prepare(input, ConversionFormat.Png, CancellationToken.None);
        Assert.AreEqual((32, 64), (prep.OutputWidth, prep.OutputHeight));

        // 表示の左上の 16×16 は、元の画像の左下のマス（黒）が回ってきたもの
        var cropped = prep.WithCrop(new PixelRect(0, 0, 16, 16));
        var output = Path.Combine(s_dir, Guid.NewGuid().ToString("N")[..8] + ".png");
        await ImageConverter.ExecuteAsync(cropped, output, overwrite: false, null, null, CancellationToken.None);
        var (w, h, px) = ReadPixels(output);
        Assert.AreEqual((16, 16), (w, h));
        AssertColor(Colors[1, 0], px, w, 8, 8, "表示の左上");
    }

    [TestMethod]
    public async Task 上書き保存は元のファイルを切り抜いた画像に置き換える()
    {
        var input = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Png, PixelFormat.Format24bppBGR, 64, 32, Blocks(16)), ".png");
        Assert.IsTrue(ImageConverter.CanOverwriteWithSameFormat(input));
        var prep = ImageConverter.Prepare(input, ConversionFormat.Png, CancellationToken.None).WithCrop(new PixelRect(48, 16, 16, 16));
        await ImageConverter.ReplaceOriginalAsync(prep, null, CancellationToken.None);
        var (w, h, px) = ReadPixels(input);
        Assert.AreEqual((16, 16), (w, h));
        AssertColor(Colors[1, 3], px, w, 8, 8, "右下のマス（紫）");
        Assert.AreEqual(0, Directory.GetFiles(s_dir, $"~{Path.GetFileNameWithoutExtension(input)}.converting-*").Length, "一時ファイルが残らない");
    }

    [TestMethod]
    public void 上書き保存は範囲と同じ形式が必要()
    {
        var input = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Png, PixelFormat.Format24bppBGR, 64, 32, Blocks(16)), ".png");
        var whole = ImageConverter.Prepare(input, ConversionFormat.Png, CancellationToken.None);
        Assert.ThrowsExactly<InvalidOperationException>(() => ImageConverter.ReplaceOriginalAsync(whole, null, CancellationToken.None));
        var jpeg = ImageConverter.Prepare(input, ConversionFormat.Jpeg, CancellationToken.None).WithCrop(new PixelRect(0, 0, 8, 8));
        Assert.ThrowsExactly<InvalidOperationException>(() => ImageConverter.ReplaceOriginalAsync(jpeg, null, CancellationToken.None));
    }

    [TestMethod]
    public void 複数フレームの画像と書けない形式は上書き保存できない()
    {
        // 2 フレームの GIF
        var path = Path.Combine(s_dir, "two.gif");
        using (var stream = new FileStream(path, FileMode.Create))
        using (var encoder = s_wic.CreateEncoder(ContainerFormat.Gif, stream, BitmapEncoderCacheOption.NoCache))
        {
            for (var n = 0; n < 2; n++)
            {
                using var frame = encoder.CreateNewFrame(out var props);
                frame.Initialize(props);
                props?.Dispose();
                frame.SetSize(4, 4);
                var format = PixelFormat.Format8bppIndexed;
                frame.SetPixelFormat(ref format);
                using var palette = s_wic.CreatePalette();
                palette.InitializePredefined(BitmapPaletteType.FixedBW, false);
                frame.SetPalette(palette);
                frame.WritePixels(4, 4, new byte[16]);
                frame.Commit();
            }
            encoder.Commit();
        }
        using (var decoder = s_wic.CreateDecoderFromFileName(path, FileAccess.Read, DecodeOptions.CacheOnDemand))
        {
            Assert.AreEqual(2u, decoder.FrameCount);
        }
        Assert.IsFalse(ImageConverter.CanOverwriteWithSameFormat(path));

        var ico = Path.Combine(s_dir, "a.ico");
        File.WriteAllBytes(ico, [0, 0, 1, 0]);
        Assert.IsFalse(ImageConverter.CanOverwriteWithSameFormat(ico), "書けない形式");
        Assert.IsFalse(ImageConverter.CanOverwriteWithSameFormat(Path.Combine(s_dir, "broken.png")), "読めないファイル");
    }

    [TestMethod]
    public void コピー用のPNGは切り抜いた範囲のsRGBの画素になる()
    {
        var input = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Png, PixelFormat.Format24bppBGR, 64, 32, Blocks(16)), ".png");
        var png = ImageConverter.EncodeCroppedSrgbPng(input, new PixelRect(0, 16, 32, 16), CancellationToken.None);
        var (w, h, px) = ReadPixels(png);
        Assert.AreEqual((32, 16), (w, h));
        AssertColor(Colors[1, 0], px, w, 8, 8, "左は黒");
        AssertColor(Colors[1, 1], px, w, 24, 8, "右は白");
        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => ImageConverter.EncodeCroppedSrgbPng(input, new PixelRect(60, 0, 8, 8), CancellationToken.None));
    }

    [TestMethod]
    public void コピー用のPNGは透過を保つ()
    {
        var bgra = new byte[8 * 8 * 4];
        for (var i = 0; i < bgra.Length; i += 4) (bgra[i], bgra[i + 1], bgra[i + 2], bgra[i + 3]) = (0, 0, 255, (byte)(i < bgra.Length / 2 ? 0 : 255));
        var input = Save(TestImageFiles.Encode(s_wic, ContainerFormat.Png, PixelFormat.Format32bppBGRA, 8, 8, bgra), ".png");
        var png = ImageConverter.EncodeCroppedSrgbPng(input, new PixelRect(0, 0, 8, 8), CancellationToken.None);
        var (w, _, px) = ReadPixels(png);
        Assert.AreEqual(0, px[(1 * w + 1) * 4 + 3], "上半分は透明");
        Assert.AreEqual(255, px[(6 * w + 1) * 4 + 3], "下半分は不透明");
        Assert.AreEqual(255, px[(6 * w + 1) * 4 + 2], "赤");
    }
}
