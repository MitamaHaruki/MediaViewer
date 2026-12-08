using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace MediaViewer.App.SelfTest;

/// <summary>
/// 枠のある部品（ボタン・選択欄など）の中で、文字・アイコンが真ん中にあるかを画素で確かめる（共通事項「画面UIについて」）。
/// 部品だけを描いた画像（RenderTargetBitmap）で測るので、後ろにある画像や線の影響を受けない。
/// 背景（いちばん多い色）と違う画素を「文字・アイコン」とみなし、その範囲の左右・上下の余白を比べる。
/// 字の形（濁点・下に出る線・かっこ）で 1 画素ほどずれて測られることがあるので、1 画素までは真ん中とみなす。
/// </summary>
internal sealed partial class SelfTestRunner
{
    [Flags]
    private enum Axis
    {
        Horizontal = 1,
        Vertical = 2,
        Both = Horizontal | Vertical,
    }

    /// <summary>
    /// 部品 frame の中（region を指定すれば、frame の中のその範囲。座標は frame の中の DIP）で、
    /// 文字・アイコンが axis の向きに真ん中にあるかを確かめる。
    /// inset は、枠の線・角の丸みを避けるため、外側から何画素を数えないか。threshold は背景と違うとみなす色の差。
    /// </summary>
    private async Task CheckCentered(string label, FrameworkElement frame, Axis axis = Axis.Both, Rect? region = null, int inset = 3, int threshold = 60)
    {
        if (frame.ActualWidth <= 0 || frame.ActualHeight <= 0)
        {
            Check(false, $"真ん中：{label}（部品が表示されていない）");
            return;
        }
        RenderTargetBitmap bitmap;
        byte[] pixels;
        try
        {
            bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(frame);
            pixels = (await bitmap.GetPixelsAsync()).ToArray();
        }
        catch (Exception ex)
        {
            Note($"真ん中：{label} は描けないので測りません（{ex.Message}）");
            return;
        }
        var width = bitmap.PixelWidth;
        var height = bitmap.PixelHeight;
        if (width <= 0 || height <= 0)
        {
            Note($"真ん中：{label} は描けないので測りません");
            return;
        }
        // 部品の外へはみ出して描く子（選択欄の強調の枠など）があると、画像は部品より大きく、左上も部品の左上より外になる。
        // そこで、はみ出しを含めた範囲から、画像の中での部品の位置を求める
        var scale = frame.XamlRoot?.RasterizationScale ?? 1.0;
        var drawn = DrawnBounds(frame);
        var (ox, oy) = (-drawn.X * scale, -drawn.Y * scale);
        if (Math.Abs(drawn.Width * scale - width) > 2 || Math.Abs(drawn.Height * scale - height) > 2)
        {
            // 求めた範囲が画像と合わないときは、画像が部品ちょうどの大きさだとみなす
            (scale, ox, oy) = (width / frame.ActualWidth, 0, 0);
        }
        var r = region ?? new Rect(0, 0, frame.ActualWidth, frame.ActualHeight);
        var x0 = Math.Clamp((int)Math.Round(r.X * scale + ox), 0, width);
        var y0 = Math.Clamp((int)Math.Round(r.Y * scale + oy), 0, height);
        var x1 = Math.Clamp((int)Math.Round((r.X + r.Width) * scale + ox), x0, width);
        var y1 = Math.Clamp((int)Math.Round((r.Y + r.Height) * scale + oy), y0, height);
        await SaveCenteringPicture(label, pixels, width, height);

        if (MeasureInk(pixels, width, x0, y0, x1, y1, inset, threshold) is not { } ink)
        {
            Check(false, $"真ん中：{label}（文字・アイコンが見つからない）");
            return;
        }
        var left = ink.Left - x0;
        var right = x1 - 1 - ink.Right;
        var top = ink.Top - y0;
        var bottom = y1 - 1 - ink.Bottom;
        var dx = (left - right) / 2.0;
        var dy = (top - bottom) / 2.0;
        var tolerance = Math.Max(1.0, scale);
        var okX = !axis.HasFlag(Axis.Horizontal) || Math.Abs(dx) <= tolerance;
        var okY = !axis.HasFlag(Axis.Vertical) || Math.Abs(dy) <= tolerance;
        var parts = new List<string>();
        if (axis.HasFlag(Axis.Horizontal)) parts.Add($"左 {left}・右 {right}");
        if (axis.HasFlag(Axis.Vertical)) parts.Add($"上 {top}・下 {bottom}");
        Check(okX && okY, $"真ん中：{label}（{string.Join("、", parts)} 画素）");
    }

    /// <summary>文字・アイコンのある範囲（左・上・右・下の画素の位置。右・下は含む）。見つからなければ null。</summary>
    private static (int Left, int Top, int Right, int Bottom)? MeasureInk(byte[] bgra, int stride, int x0, int y0, int x1, int y1, int inset, int threshold)
    {
        var xs = x0 + inset;
        var ys = y0 + inset;
        var xe = x1 - inset;
        var ye = y1 - inset;
        if (xe <= xs || ye <= ys) return null;
        // 背景：数える範囲でいちばん多い色
        var counts = new Dictionary<uint, int>();
        for (var y = ys; y < ye; y++)
        {
            for (var x = xs; x < xe; x++)
            {
                var c = BitConverter.ToUInt32(bgra, (y * stride + x) * 4);
                counts[c] = counts.GetValueOrDefault(c) + 1;
            }
        }
        var background = counts.MaxBy(kv => kv.Value).Key;
        int minX = int.MaxValue, minY = int.MaxValue, maxX = -1, maxY = -1;
        for (var y = ys; y < ye; y++)
        {
            for (var x = xs; x < xe; x++)
            {
                if (ColorDistance(BitConverter.ToUInt32(bgra, (y * stride + x) * 4), background) <= threshold) continue;
                minX = Math.Min(minX, x);
                maxX = Math.Max(maxX, x);
                minY = Math.Min(minY, y);
                maxY = Math.Max(maxY, y);
            }
        }
        return maxX < 0 ? null : (minX, minY, maxX, maxY);
    }

    /// <summary>2 つの色の差（B・G・R・透明度のうち、いちばん大きい差）。</summary>
    private static int ColorDistance(uint a, uint b)
    {
        var d = 0;
        for (var shift = 0; shift < 32; shift += 8)
        {
            d = Math.Max(d, Math.Abs((int)((a >> shift) & 0xFF) - (int)((b >> shift) & 0xFF)));
        }
        return d;
    }

    private async Task SaveCenteringPicture(string label, byte[] premultiplied, int width, int height)
    {
        var folder = Path.Combine(_folder, "centering");
        Directory.CreateDirectory(folder);
        var name = string.Concat(label.Select(c => Path.GetInvalidFileNameChars().Contains(c) || c is ' ' or '：' ? '_' : c));
        // 透明な所は黒として保存する（後ろの色の上に重ねた見た目に近い）
        await TestPictures.SavePngAsync(Path.Combine(folder, name + ".png"), premultiplied, width, height);
    }

    /// <summary>部品 frame と、その中の表示されている子をすべて含む範囲（frame の中の座標、DIP）。</summary>
    private static Rect DrawnBounds(FrameworkElement frame)
    {
        double left = 0, top = 0, right = frame.ActualWidth, bottom = frame.ActualHeight;
        var stack = new Stack<DependencyObject>();
        stack.Push(frame);
        while (stack.Count > 0)
        {
            var e = stack.Pop();
            if (e is UIElement { Visibility: Visibility.Collapsed }) continue;
            if (e is FrameworkElement { ActualWidth: > 0, ActualHeight: > 0 } child && !ReferenceEquals(child, frame))
            {
                var b = BoundsIn(child, frame);
                left = Math.Min(left, b.X);
                top = Math.Min(top, b.Y);
                right = Math.Max(right, b.X + b.Width);
                bottom = Math.Max(bottom, b.Y + b.Height);
            }
            var count = VisualTreeHelper.GetChildrenCount(e);
            for (var i = 0; i < count; i++) stack.Push(VisualTreeHelper.GetChild(e, i));
        }
        return new Rect(left, top, right - left, bottom - top);
    }

    /// <summary>部品 part の範囲を、部品 frame の中の座標（DIP）で返す。</summary>
    private static Rect BoundsIn(FrameworkElement part, FrameworkElement frame) =>
        part.TransformToVisual(frame).TransformBounds(new Rect(0, 0, part.ActualWidth, part.ActualHeight));

    /// <summary>選択欄（ComboBox）の、選んだ文字と右の矢印が、欄の枠の中で縦の真ん中にあるか。</summary>
    private async Task CheckComboCentered(string label, ComboBox box)
    {
        var background = FindByName<FrameworkElement>(box, "Background");
        var glyph = FindByName<FrameworkElement>(box, "DropDownGlyph");
        if (background is null || glyph is null)
        {
            Note($"真ん中：{label} の枠・矢印の部品が見つからないので測りません");
            return;
        }
        var frame = BoundsIn(background, box);
        var arrow = BoundsIn(glyph, box);
        await CheckCentered($"{label}（文字）", box, Axis.Vertical, new Rect(frame.X, frame.Y, Math.Max(0, arrow.X - frame.X), frame.Height));
        await CheckCentered($"{label}（矢印）", box, Axis.Vertical, new Rect(arrow.X, frame.Y, arrow.Width, frame.Height));
    }

    /// <summary>数字の欄（NumberBox）の、数字と増減のボタンの矢印が、欄の中で真ん中にあるか。</summary>
    private async Task CheckNumberBoxCentered(string label, NumberBox box)
    {
        var input = FindByName<FrameworkElement>(box, "InputBox");
        var up = FindByName<FrameworkElement>(box, "UpSpinButton");
        if (input is null || up is null)
        {
            Note($"真ん中：{label} の欄・増減のボタンが見つからないので測りません");
            return;
        }
        var frame = BoundsIn(input, box);
        var spin = BoundsIn(up, box);
        var textRight = spin.X > frame.X ? spin.X : frame.X + frame.Width;
        await CheckCentered($"{label}（数字）", box, Axis.Vertical, new Rect(frame.X, frame.Y, textRight - frame.X, frame.Height));
        await CheckCentered($"{label}（増やすボタン）", up, inset: 1);
    }
}
