using System.Numerics;
using System.Runtime.InteropServices;
using MediaViewer.Imaging.Color;
using MediaViewer.Imaging.Decoding;
using MediaViewer.Imaging.Graphics;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.Mathematics;

namespace MediaViewer.Imaging.Svg;

/// <summary>
/// SVG を Direct2D のビットマップへ描く。表示では、まず全体を画面に合う解像度で描き（土台）、
/// 拡大したときは見えている範囲だけを画面の解像度で描き直す（詳細）。呼び出し側のスレッドで同期的に処理する。
/// </summary>
public static class SvgRaster
{
    /// <summary>土台のビットマップの画素数の上限（約 1,600 万画素、64 MB）。</summary>
    public const long MaxBasePixels = 16L * 1024 * 1024;

    /// <summary>SVG の色は sRGB と決まっている（SVG の仕様）。</summary>
    public static SourceColor Color { get; } = new(SourceColorKind.Svg, null);

    /// <summary>
    /// SVG を読み込み、全体を pixelsPerUnit(幅, 高さ)（SVG の 1px あたりの画素数。SVG の大きさから決める）で描いた
    /// 土台の画像を作る。画素数が上限を超える場合は倍率を下げる。
    /// </summary>
    public static LoadedImage Load(GraphicsDevice device, string path, Func<double, double, double> pixelsPerUnit, CancellationToken cancellationToken)
    {
        var document = SvgDocument.Load(path, cancellationToken);
        try
        {
            using var ctx = device.CreateDeviceContext();
            var scale = FitScale(document, pixelsPerUnit(document.Width, document.Height), (int)ctx.MaximumBitmapSize, MaxBasePixels);
            var (width, height) = document.PixelSize(scale);
            cancellationToken.ThrowIfCancellationRequested();
            var bitmap = RenderBitmap(ctx, document, Matrix3x2.CreateScale((float)scale), width, height);
            return new LoadedImage
            {
                Image = bitmap,
                PixelWidth = width,
                PixelHeight = height,
                Orientation = ExifOrientation.Normal,
                Color = Color,
                IsHighBitDepth = false,
                FrameCount = 1,
                Vector = document,
                RasterScale = scale,
            };
        }
        catch
        {
            document.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 倍率 requested を、描いた結果が1辺 maxSide 画素・全体 maxPixels 画素に収まるよう下げた値。
    /// </summary>
    public static double FitScale(SvgDocument document, double requested, int maxSide, long maxPixels)
    {
        var scale = double.IsFinite(requested) && requested > 0 ? requested : 1.0;
        var limited = Math.Min(scale, maxSide / (double)Math.Max(document.Width, document.Height));
        var area = (double)document.Width * document.Height * limited * limited;
        if (area > maxPixels) limited *= Math.Sqrt(maxPixels / area);
        // 上限で下げたときは、端数の切り上げで上限を超えないよう、わずかに余裕を持たせる
        return limited < scale ? limited * 0.999 : scale;
    }

    /// <summary>SVG を svgToPixels で width×height のビットマップ（BGRA、アルファ乗算済み）へ描く。</summary>
    public static unsafe ID2D1Bitmap1 RenderBitmap(ID2D1DeviceContext ctx, SvgDocument document, Matrix3x2 svgToPixels, int width, int height)
    {
        var bytes = (nuint)width * (nuint)height * 4;
        // 画面1枚分（数十MB）になることがあるため、ガベージコレクションの対象にならない領域を使い、使い終えたらすぐ返す
        var pixels = (byte*)NativeMemory.AllocZeroed(bytes);
        try
        {
            document.Render(pixels, width, height, svgToPixels);
            return ctx.CreateBitmap(new SizeI(width, height), (nint)pixels, (uint)width * 4, new BitmapProperties1(
                new PixelFormat(Vortice.DXGI.Format.B8G8R8A8_UNorm, AlphaMode.Premultiplied), 96, 96, BitmapOptions.None));
        }
        finally
        {
            NativeMemory.Free(pixels);
        }
    }
}
