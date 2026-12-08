using ZXing;
using ZXing.Common;
using ZXing.QrCode;
using ZXing.QrCode.Internal;

namespace MediaViewer.Core.Session;

/// <summary>
/// 接続用の QR コードを作る・読む（ZXing.Net、Apache-2.0）。
/// 作るときは点（モジュール）の並びだけを求め、画面の画素にきっちり合わせて描くのは呼ぶ側
/// （<see cref="RenderBgra"/>）で行う（拡大でにじむと読み取りにくくなるため）。
/// </summary>
public static class SessionQrCode
{
    /// <summary>QR コードの周りに空ける余白（点の数）。規格の推奨は 4。</summary>
    public const int QuietZone = 4;

    /// <summary>点の並び（true が黒）。余白は含まない。</summary>
    public static bool[,] Encode(string text)
    {
        var hints = new Dictionary<EncodeHintType, object>
        {
            [EncodeHintType.ERROR_CORRECTION] = ErrorCorrectionLevel.M,
            [EncodeHintType.MARGIN] = 0,
        };
        var matrix = new QRCodeWriter().encode(text, BarcodeFormat.QR_CODE, 0, 0, hints);
        var modules = new bool[matrix.Width, matrix.Height];
        for (var y = 0; y < matrix.Height; y++)
        {
            for (var x = 0; x < matrix.Width; x++) modules[x, y] = matrix[x, y];
        }
        return modules;
    }

    /// <summary>
    /// 点の並びを、1 点を <paramref name="scale"/> 画素の正方形にして、周りに余白を付けた画像にする
    /// （BGRA の順の 8 ビット、不透明。黒と白なので色の並びの違いは出ない）。
    /// </summary>
    public static (byte[] Pixels, int Size) RenderBgra(bool[,] modules, int scale)
    {
        var count = modules.GetLength(0);
        var size = (count + QuietZone * 2) * scale;
        var pixels = new byte[size * size * 4];
        for (var py = 0; py < size; py++)
        {
            var my = py / scale - QuietZone;
            for (var px = 0; px < size; px++)
            {
                var mx = px / scale - QuietZone;
                var dark = mx >= 0 && my >= 0 && mx < count && my < count && modules[mx, my];
                var value = dark ? (byte)0 : (byte)255;
                var i = (py * size + px) * 4;
                pixels[i] = value;
                pixels[i + 1] = value;
                pixels[i + 2] = value;
                pixels[i + 3] = 255;
            }
        }
        return (pixels, size);
    }

    /// <summary>画像（BGRA の順の 8 ビット）から QR コードを探して中身を読む。見つからなければ null。</summary>
    public static string? Decode(byte[] bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length < width * height * 4) return null;
        var source = new RGBLuminanceSource(bgra, width, height, RGBLuminanceSource.BitmapFormat.BGRA32);
        var bitmap = new BinaryBitmap(new HybridBinarizer(source));
        var hints = new Dictionary<DecodeHintType, object>
        {
            [DecodeHintType.TRY_HARDER] = true,
            [DecodeHintType.POSSIBLE_FORMATS] = new List<BarcodeFormat> { BarcodeFormat.QR_CODE },
        };
        try
        {
            return new QRCodeReader().decode(bitmap, hints)?.Text;
        }
        catch (ReaderException)
        {
            return null;
        }
    }
}
