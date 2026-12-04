using System.Numerics;
using MediaViewer.Imaging.Color;
using MediaViewer.Imaging.Svg;
using Vortice.Direct2D1;

namespace MediaViewer.Imaging.Decoding;

/// <summary>
/// GPUへ転送済みの画像。デコード済みのCPU側コピーは転送後に解放する（仕様 §5.1：不要なフル解像度コピーを増やさない）。
/// SVG の場合は、Image が全体を <see cref="RasterScale"/> 倍で描いた土台で、<see cref="Vector"/> から任意の倍率で描き直せる。
/// </summary>
public sealed class LoadedImage : IDisposable
{
    public required ID2D1Image Image { get; init; }
    public required int PixelWidth { get; init; }
    public required int PixelHeight { get; init; }
    public required ExifOrientation Orientation { get; init; }
    public required SourceColor Color { get; init; }
    public required bool IsHighBitDepth { get; init; }
    public required int FrameCount { get; init; }

    /// <summary>SVG のとき、描き直しに使う解釈済みの SVG（この画像と一緒に破棄する）。</summary>
    public SvgDocument? Vector { get; init; }

    /// <summary>SVG のとき、<see cref="Image"/> の画素数 ÷ SVG の大きさ（px）。</summary>
    public double RasterScale { get; init; } = 1.0;

    /// <summary>正しい向きに直した後の幅（ピクセル）。</summary>
    public int UprightWidth => Orientation.SwapsAxes() ? PixelHeight : PixelWidth;

    /// <summary>正しい向きに直した後の高さ（ピクセル）。</summary>
    public int UprightHeight => Orientation.SwapsAxes() ? PixelWidth : PixelHeight;

    /// <summary>表示上の幅（倍率・位置の計算に使う単位）。画像はピクセル、SVG は SVG の大きさ（px）。</summary>
    public double ContentWidth => Vector?.Width ?? UprightWidth;

    /// <summary>表示上の高さ。</summary>
    public double ContentHeight => Vector?.Height ?? UprightHeight;

    /// <summary><see cref="Image"/> のピクセル座標 → 表示上の座標（<see cref="ContentWidth"/> の単位、正しい向き）の変換。</summary>
    public Matrix3x2 UprightMatrix => Vector is not null
        ? Matrix3x2.CreateScale((float)(1.0 / RasterScale))
        : Orientation.ToUprightMatrix(PixelWidth, PixelHeight);

    public void Dispose()
    {
        Image.Dispose();
        Vector?.Dispose();
    }
}
