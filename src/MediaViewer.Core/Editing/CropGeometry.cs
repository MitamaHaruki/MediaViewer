namespace MediaViewer.Core.Editing;

/// <summary>切り抜く範囲（向きを補正した画像の画素の座標、整数）。</summary>
public readonly record struct CropBox(int X, int Y, int Width, int Height)
{
    public int Right => X + Width;

    public int Bottom => Y + Height;

    public double CenterX => X + Width / 2.0;

    public double CenterY => Y + Height / 2.0;
}

/// <summary>範囲の辺（角をつまむときは2辺）。</summary>
[Flags]
public enum CropEdges
{
    None = 0,
    Left = 1,
    Top = 2,
    Right = 4,
    Bottom = 8,
}

/// <summary>縦横比（幅：高さ）。約分した整数の比で持つ（1600:900 は 16:9）。</summary>
public readonly record struct CropAspect
{
    /// <summary>比の項がこれ以下なら、幅・高さを比の倍数にして比をぴったり保つ（16:9 なら 16 画素ずつ変わる）。</summary>
    private const int ExactLimit = 100;

    public static readonly CropAspect Square = new(1, 1);
    public static readonly CropAspect Landscape = new(16, 9);
    public static readonly CropAspect Portrait = new(9, 16);

    public CropAspect(int width, int height)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(width, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(height, 1);
        var g = Gcd(width, height);
        Width = width / g;
        Height = height / g;
    }

    public int Width { get; }

    public int Height { get; }

    /// <summary>幅 ÷ 高さ。</summary>
    public double Value => (double)Width / Height;

    internal bool IsExact => Width <= ExactLimit && Height <= ExactLimit;

    /// <summary>範囲の今の縦横比。</summary>
    public static CropAspect Of(CropBox box) => new(Math.Max(1, box.Width), Math.Max(1, box.Height));

    private static int Gcd(int a, int b)
    {
        while (b != 0) (a, b) = (b, a % b);
        return a;
    }
}

/// <summary>
/// トリミングの範囲の計算（仕様決定事項 D27・D28）。座標はすべて向きを補正した画像の画素で、範囲は画像の中に収め、1 画素以上にする。
/// 縦横比を保つ（keep）ときは、望む大きさのうち大きい方に合わせ、画像からはみ出さない大きさまでにする。
/// </summary>
public static class CropGeometry
{
    /// <summary>画像全体。</summary>
    public static CropBox Whole(int imageWidth, int imageHeight) => new(0, 0, imageWidth, imageHeight);

    /// <summary>縦横比が aspect の、画像に収まるいちばん大きな範囲を、画像の中心に置く（正方形・横長・縦長）。</summary>
    public static CropBox Preset(int imageWidth, int imageHeight, CropAspect aspect)
    {
        var (w, h) = FitAspect(imageWidth, imageHeight, imageWidth, imageHeight, aspect);
        return new CropBox((imageWidth - w) / 2, (imageHeight - h) / 2, w, h);
    }

    /// <summary>幅・高さを指定した範囲を、今の範囲の中心に置く（画像の大きさまでに縮め、画像の中へずらす）。</summary>
    public static CropBox Sized(CropBox current, int width, int height, int imageWidth, int imageHeight)
    {
        width = Math.Clamp(width, 1, imageWidth);
        height = Math.Clamp(height, 1, imageHeight);
        var x = Math.Clamp((int)Math.Round(current.CenterX - width / 2.0), 0, imageWidth - width);
        var y = Math.Clamp((int)Math.Round(current.CenterY - height / 2.0), 0, imageHeight - height);
        return new CropBox(x, y, width, height);
    }

    /// <summary>範囲を (dx, dy) 動かす（大きさは変えず、画像の中に収める）。</summary>
    public static CropBox Move(CropBox origin, double dx, double dy, int imageWidth, int imageHeight)
    {
        var x = Math.Clamp(origin.X + (int)Math.Round(dx), 0, Math.Max(0, imageWidth - origin.Width));
        var y = Math.Clamp(origin.Y + (int)Math.Round(dy), 0, Math.Max(0, imageHeight - origin.Height));
        return origin with { X = x, Y = y };
    }

    /// <summary>
    /// つまんだ辺（角なら2辺）を (dx, dy) 動かす。反対の辺は動かさず、越えない。
    /// keep を渡すと縦横比を保つ。角は反対の角を、辺は反対の辺とその中央を基準に大きさを変える。
    /// </summary>
    public static CropBox Resize(CropBox origin, CropEdges edges, double dx, double dy, int imageWidth, int imageHeight, CropAspect? keep = null)
    {
        var horizontal = edges & (CropEdges.Left | CropEdges.Right);
        var vertical = edges & (CropEdges.Top | CropEdges.Bottom);
        if (horizontal == CropEdges.None && vertical == CropEdges.None) return origin;

        if (keep is not { } aspect)
        {
            int l = origin.X, t = origin.Y, r = origin.Right, b = origin.Bottom;
            if (edges.HasFlag(CropEdges.Left)) l = Math.Clamp((int)Math.Round(origin.X + dx), 0, r - 1);
            if (edges.HasFlag(CropEdges.Right)) r = Math.Clamp((int)Math.Round(origin.Right + dx), l + 1, imageWidth);
            if (edges.HasFlag(CropEdges.Top)) t = Math.Clamp((int)Math.Round(origin.Y + dy), 0, b - 1);
            if (edges.HasFlag(CropEdges.Bottom)) b = Math.Clamp((int)Math.Round(origin.Bottom + dy), t + 1, imageHeight);
            return new CropBox(l, t, r - l, b - t);
        }

        // 基準（動かさない側）と、広がる向き
        var dirX = horizontal == CropEdges.Left ? -1 : 1;
        var dirY = vertical == CropEdges.Top ? -1 : 1;
        var anchorX = dirX > 0 ? origin.X : origin.Right;
        var anchorY = dirY > 0 ? origin.Y : origin.Bottom;
        var wantW = dirX * ((dirX > 0 ? origin.Right : origin.X) + dx - anchorX);
        var wantH = dirY * ((dirY > 0 ? origin.Bottom : origin.Y) + dy - anchorY);
        var maxW = dirX > 0 ? imageWidth - anchorX : anchorX;
        var maxH = dirY > 0 ? imageHeight - anchorY : anchorY;

        if (horizontal != CropEdges.None && vertical != CropEdges.None)
        {
            var (w, h) = FitAspect(Math.Max(1, wantW), Math.Max(1, wantH), maxW, maxH, aspect);
            return new CropBox(dirX > 0 ? anchorX : anchorX - w, dirY > 0 ? anchorY : anchorY - h, w, h);
        }
        if (horizontal != CropEdges.None)
        {
            // 左右の辺：幅を決め、高さは比から求めて、もとの範囲の上下の中央に置く
            var (w, h) = FitAspect(Math.Max(1, wantW), 0, maxW, imageHeight, aspect);
            var y = Math.Clamp((int)Math.Round(origin.CenterY - h / 2.0), 0, imageHeight - h);
            return new CropBox(dirX > 0 ? anchorX : anchorX - w, y, w, h);
        }
        else
        {
            // 上下の辺：高さを決め、幅は比から求めて、もとの範囲の左右の中央に置く
            var (w, h) = FitAspect(0, Math.Max(1, wantH), imageWidth, maxH, aspect);
            var x = Math.Clamp((int)Math.Round(origin.CenterX - w / 2.0), 0, imageWidth - w);
            return new CropBox(x, dirY > 0 ? anchorY : anchorY - h, w, h);
        }
    }

    /// <summary>
    /// ドラッグの始めの点と今の点を角とする、新しい範囲。keep を渡すと縦横比を保つ（始めの点を基準に、今の点の向きへ広げる）。
    /// </summary>
    public static CropBox New(double startX, double startY, double currentX, double currentY, int imageWidth, int imageHeight, CropAspect? keep = null)
    {
        if (keep is not { } aspect)
        {
            var x0 = Math.Clamp((int)Math.Round(startX), 0, imageWidth);
            var x1 = Math.Clamp((int)Math.Round(currentX), 0, imageWidth);
            var y0 = Math.Clamp((int)Math.Round(startY), 0, imageHeight);
            var y1 = Math.Clamp((int)Math.Round(currentY), 0, imageHeight);
            var (l, r) = (Math.Min(x0, x1), Math.Max(x0, x1));
            var (t, b) = (Math.Min(y0, y1), Math.Max(y0, y1));
            if (r - l < 1) (l, r) = r + 1 <= imageWidth ? (l, l + 1) : (imageWidth - 1, imageWidth);
            if (b - t < 1) (t, b) = b + 1 <= imageHeight ? (t, t + 1) : (imageHeight - 1, imageHeight);
            return new CropBox(l, t, r - l, b - t);
        }

        var sx = Math.Clamp((int)Math.Round(startX), 0, imageWidth);
        var sy = Math.Clamp((int)Math.Round(startY), 0, imageHeight);
        var dirX = currentX >= sx ? 1 : -1;
        var dirY = currentY >= sy ? 1 : -1;
        // 画像の端から外へ向かう場合は、反対の向きに広げる
        if ((dirX > 0 ? imageWidth - sx : sx) < 1) dirX = -dirX;
        if ((dirY > 0 ? imageHeight - sy : sy) < 1) dirY = -dirY;
        var maxW = dirX > 0 ? imageWidth - sx : sx;
        var maxH = dirY > 0 ? imageHeight - sy : sy;
        var (w, h) = FitAspect(Math.Max(1, Math.Abs(currentX - sx)), Math.Max(1, Math.Abs(currentY - sy)), maxW, maxH, aspect);
        return new CropBox(dirX > 0 ? sx : sx - w, dirY > 0 ? sy : sy - h, w, h);
    }

    /// <summary>
    /// 縦横比 aspect で、望む大きさ（幅 wantW・高さ wantH の大きい方に合わせる）を、使える大きさ maxW × maxH に収めた幅と高さ。
    /// 比の項が小さいときは、幅・高さを比の倍数にして比をぴったり保つ。
    /// </summary>
    private static (int Width, int Height) FitAspect(double wantW, double wantH, int maxW, int maxH, CropAspect aspect)
    {
        maxW = Math.Max(1, maxW);
        maxH = Math.Max(1, maxH);
        var w = Math.Max(wantW, wantH * aspect.Value);
        w = Math.Min(w, Math.Min(maxW, maxH * aspect.Value));
        if (aspect.IsExact)
        {
            var kMax = Math.Min(maxW / aspect.Width, maxH / aspect.Height);
            if (kMax >= 1)
            {
                var k = Math.Clamp((int)Math.Round(w / aspect.Width), 1, kMax);
                return (k * aspect.Width, k * aspect.Height);
            }
        }
        var width = Math.Clamp((int)Math.Round(w), 1, maxW);
        var height = Math.Clamp((int)Math.Round(width / aspect.Value), 1, maxH);
        return (width, height);
    }
}
