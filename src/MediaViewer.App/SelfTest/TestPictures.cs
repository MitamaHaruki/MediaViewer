using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace MediaViewer.App.SelfTest;

/// <summary>
/// 自己試験で使う画像の読み書きと、窓の写真。
/// 読み書きには Windows の部品（Windows.Graphics.Imaging）を使い、アプリの変換の処理（ImageConverter）とは別の道で確かめる。
/// </summary>
internal static partial class TestPictures
{
    /// <summary>色の並び（BGRA、1 画素 4 バイト）の画像を PNG で保存する。</summary>
    public static async Task SavePngAsync(string path, byte[] bgra, int width, int height)
    {
        using var stream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, stream);
        encoder.SetPixelData(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Ignore, (uint)width, (uint)height, 96, 96, bgra);
        await encoder.FlushAsync();
        await using var file = File.Create(path);
        await stream.AsStreamForRead().CopyToAsync(file);
    }

    /// <summary>画像を読み、大きさと色の並び（BGRA、透明度はそのまま）を返す。ファイルは開いたままにしない。</summary>
    public static async Task<Picture> ReadAsync(string path)
    {
        var bytes = await File.ReadAllBytesAsync(path);
        using var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(bytes.AsBuffer());
        stream.Seek(0);
        var decoder = await BitmapDecoder.CreateAsync(stream);
        var data = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8, BitmapAlphaMode.Straight, new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.DoNotColorManage);
        return new Picture((int)decoder.PixelWidth, (int)decoder.PixelHeight, data.DetachPixelData());
    }

    /// <summary>窓を、その窓だけ写す（PrintWindow）。ほかの窓が重なっていても写る。右クリックのメニューなど別の窓のものは写らない。</summary>
    public static Picture? CaptureWindow(nint hwnd)
    {
        if (!GetWindowRect(hwnd, out var r)) return null;
        var width = r.Right - r.Left;
        var height = r.Bottom - r.Top;
        if (width <= 0 || height <= 0) return null;
        var screen = GetDC(0);
        var dc = CreateCompatibleDC(screen);
        var header = new BitmapInfoHeader
        {
            Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
            Width = width,
            Height = -height, // 上から下へ並べる
            Planes = 1,
            BitCount = 32,
        };
        var bitmap = CreateDIBSection(dc, header, 0, out var bits, 0, 0);
        try
        {
            if (bitmap == 0) return null;
            var old = SelectObject(dc, bitmap);
            var ok = PrintWindow(hwnd, dc, 2); // PW_RENDERFULLCONTENT
            SelectObject(dc, old);
            if (!ok) return null;
            var pixels = new byte[width * height * 4];
            Marshal.Copy(bits, pixels, 0, pixels.Length);
            for (var i = 3; i < pixels.Length; i += 4) pixels[i] = 255;
            return new Picture(width, height, pixels);
        }
        finally
        {
            if (bitmap != 0) DeleteObject(bitmap);
            DeleteDC(dc);
            _ = ReleaseDC(0, screen);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect32
    {
        public int Left, Top, Right, Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetWindowRect(nint hwnd, out Rect32 rect);

    [LibraryImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool PrintWindow(nint hwnd, nint hdc, uint flags);

    [LibraryImport("user32.dll")]
    private static partial nint GetDC(nint hwnd);

    [LibraryImport("user32.dll")]
    private static partial int ReleaseDC(nint hwnd, nint hdc);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateCompatibleDC(nint hdc);

    [LibraryImport("gdi32.dll")]
    private static partial nint CreateDIBSection(nint hdc, in BitmapInfoHeader info, uint usage, out nint bits, nint section, uint offset);

    [LibraryImport("gdi32.dll")]
    private static partial nint SelectObject(nint hdc, nint obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteObject(nint obj);

    [LibraryImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DeleteDC(nint hdc);
}

/// <summary>画像の大きさと色の並び（BGRA、1 画素 4 バイト、上の行から）。</summary>
internal sealed record Picture(int Width, int Height, byte[] Bgra)
{
    /// <summary>(x, y) の色を RGBA の順で返す。</summary>
    public (byte R, byte G, byte B, byte A) At(int x, int y)
    {
        var i = (y * Width + x) * 4;
        return (Bgra[i + 2], Bgra[i + 1], Bgra[i], Bgra[i + 3]);
    }

    /// <summary>(x, y) の色が、RGB の各成分で tolerance 以内に (r, g, b) と同じか。</summary>
    public bool IsNear(int x, int y, byte r, byte g, byte b, int tolerance = 8)
    {
        var c = At(x, y);
        return Math.Abs(c.R - r) <= tolerance && Math.Abs(c.G - g) <= tolerance && Math.Abs(c.B - b) <= tolerance;
    }

    public string Describe(int x, int y)
    {
        var c = At(x, y);
        return $"({c.R},{c.G},{c.B})";
    }
}
