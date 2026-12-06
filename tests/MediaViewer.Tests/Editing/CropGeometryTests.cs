using MediaViewer.Core.Editing;

namespace MediaViewer.Tests.Editing;

/// <summary>トリミングの範囲の計算（仕様決定事項 D27・D28）。画像は 1600×1000 を使う。</summary>
[TestClass]
public sealed class CropGeometryTests
{
    private const int W = 1600;
    private const int H = 1000;

    [TestMethod]
    public void 縦横比は約分して持つ()
    {
        var a = CropAspect.Of(new CropBox(0, 0, 1600, 900));
        Assert.AreEqual(16, a.Width);
        Assert.AreEqual(9, a.Height);
        Assert.AreEqual(CropAspect.Landscape, a);
    }

    [TestMethod]
    public void 正方形_横長_縦長は画像に収まるいちばん大きな範囲を中心に置く()
    {
        Assert.AreEqual(new CropBox(300, 0, 1000, 1000), CropGeometry.Preset(W, H, CropAspect.Square));
        Assert.AreEqual(new CropBox(0, 50, 1600, 900), CropGeometry.Preset(W, H, CropAspect.Landscape));
        // 9:16 は比をぴったり保つため、9・16 の倍数にする（558×992）
        var portrait = CropGeometry.Preset(W, H, CropAspect.Portrait);
        Assert.AreEqual(new CropBox(521, 4, 558, 992), portrait);
        Assert.AreEqual(9 * portrait.Height, 16 * portrait.Width);
    }

    [TestMethod]
    public void 縦長の画像でも中心に置く()
    {
        Assert.AreEqual(new CropBox(0, 700, 1000, 1000), CropGeometry.Preset(1000, 2400, CropAspect.Square));
        // 16:9 の倍数で収まるいちばん大きな 992×558
        Assert.AreEqual(new CropBox(4, 921, 992, 558), CropGeometry.Preset(1000, 2400, CropAspect.Landscape));
    }

    [TestMethod]
    public void 比の単位より小さい画像では近い大きさにする()
    {
        // 10×10 に 16:9 の倍数は入らないので、幅 10・高さ 6（10 ÷ 16 × 9 ≒ 5.6）にする
        Assert.AreEqual(new CropBox(0, 2, 10, 6), CropGeometry.Preset(10, 10, CropAspect.Landscape));
        Assert.AreEqual(new CropBox(0, 0, 1, 1), CropGeometry.Preset(1, 1, CropAspect.Portrait));
    }

    [TestMethod]
    public void サイズ指定は今の範囲の中心に置き_画像の中に収める()
    {
        var current = new CropBox(300, 0, 1000, 1000);
        Assert.AreEqual(new CropBox(600, 350, 400, 300), CropGeometry.Sized(current, 400, 300, W, H));
        // 画像より大きい指定は画像の大きさまで
        Assert.AreEqual(new CropBox(0, 0, 1600, 1000), CropGeometry.Sized(current, 5000, 5000, W, H));
        // 端の近くでは、はみ出さないようにずらす
        Assert.AreEqual(new CropBox(0, 0, 400, 300), CropGeometry.Sized(new CropBox(0, 0, 100, 100), 400, 300, W, H));
        Assert.AreEqual(new CropBox(1200, 700, 400, 300), CropGeometry.Sized(new CropBox(1500, 900, 100, 100), 400, 300, W, H));
        // 0 以下の指定は 1 画素
        Assert.AreEqual(1, CropGeometry.Sized(current, 0, -5, W, H).Width);
    }

    [TestMethod]
    public void 移動は大きさを変えず画像の中に収める()
    {
        var origin = new CropBox(100, 100, 400, 300);
        Assert.AreEqual(new CropBox(150, 80, 400, 300), CropGeometry.Move(origin, 50.4, -20.2, W, H));
        Assert.AreEqual(new CropBox(0, 700, 400, 300), CropGeometry.Move(origin, -500, 900, W, H));
        Assert.AreEqual(new CropBox(1200, 0, 400, 300), CropGeometry.Move(origin, 5000, -5000, W, H));
    }

    [TestMethod]
    public void Shift_なしの大きさの変更はつまんだ辺だけを動かす()
    {
        var origin = new CropBox(100, 100, 400, 300);
        Assert.AreEqual(new CropBox(100, 100, 500, 300), CropGeometry.Resize(origin, CropEdges.Right, 100, 999, W, H));
        Assert.AreEqual(new CropBox(50, 150, 450, 250), CropGeometry.Resize(origin, CropEdges.Left | CropEdges.Top, -50, 50, W, H));
        // 反対の辺は越えない（1 画素残す）、画像の外へは出ない
        Assert.AreEqual(new CropBox(499, 100, 1, 300), CropGeometry.Resize(origin, CropEdges.Left, 1000, 0, W, H));
        Assert.AreEqual(new CropBox(100, 100, 400, 900), CropGeometry.Resize(origin, CropEdges.Bottom, 0, 5000, W, H));
    }

    [TestMethod]
    public void Shift_ありで角をつまむと反対の角を基準に縦横比を保つ()
    {
        var origin = new CropBox(0, 50, 1600, 900); // 16:9
        var keep = CropAspect.Of(origin);
        var r = CropGeometry.Resize(origin, CropEdges.Right | CropEdges.Bottom, -800, -450, W, H, keep);
        Assert.AreEqual(new CropBox(0, 50, 800, 450), r);

        // 左上の角：右下の角を動かさない
        r = CropGeometry.Resize(origin, CropEdges.Left | CropEdges.Top, 800, 450, W, H, keep);
        Assert.AreEqual(new CropBox(800, 500, 800, 450), r);

        // 縦と横で望む大きさが違うときは大きい方に合わせる（比はぴったり 16:9）
        r = CropGeometry.Resize(origin, CropEdges.Right | CropEdges.Bottom, -1000, -300, W, H, keep);
        Assert.AreEqual(16 * r.Height, 9 * r.Width);
        Assert.AreEqual(0, r.X);
        Assert.AreEqual(50, r.Y);
        Assert.IsTrue(r.Height >= 600 - 9 && r.Height <= 600 + 9, $"高さ {r.Height}");
    }

    [TestMethod]
    public void Shift_ありでも画像の外へは広げない()
    {
        var square = new CropBox(300, 0, 1000, 1000);
        var r = CropGeometry.Resize(square, CropEdges.Right | CropEdges.Bottom, 500, 500, W, H, CropAspect.Of(square));
        Assert.AreEqual(square, r);

        var small = new CropBox(1000, 600, 300, 300);
        r = CropGeometry.Resize(small, CropEdges.Right | CropEdges.Bottom, 900, 900, W, H, CropAspect.Of(small));
        Assert.AreEqual(new CropBox(1000, 600, 400, 400), r); // 下の余白 400 までで止まる
    }

    [TestMethod]
    public void Shift_ありで辺をつまむと反対の辺と中央を基準に縦横比を保つ()
    {
        var origin = new CropBox(0, 50, 1600, 900);
        var keep = CropAspect.Of(origin);
        // 右の辺を左へ：幅 800、高さ 450 を上下の中央（500）に置く
        Assert.AreEqual(new CropBox(0, 275, 800, 450), CropGeometry.Resize(origin, CropEdges.Right, -800, 0, W, H, keep));
        // 下の辺を上へ：高さ 450、幅 800 を左右の中央（800）に置く
        Assert.AreEqual(new CropBox(400, 50, 800, 450), CropGeometry.Resize(origin, CropEdges.Bottom, 0, -450, W, H, keep));
        // 広げるときは、画像の高さに収まる幅まで
        var narrow = new CropBox(0, 275, 800, 450);
        Assert.AreEqual(new CropBox(0, 50, 1600, 900), CropGeometry.Resize(narrow, CropEdges.Right, 5000, 0, W, H, keep));
    }

    [TestMethod]
    public void 比の項が大きい縦横比は丸めて近い比にする()
    {
        var origin = new CropBox(100, 100, 1013, 810); // 約分できない比
        var r = CropGeometry.Resize(origin, CropEdges.Right | CropEdges.Bottom, -506, 0, W, H, CropAspect.Of(origin));
        Assert.AreEqual(origin, r); // 望む大きさのうち大きい方（高さ 810 のまま）に合わせるので変わらない
        r = CropGeometry.Resize(origin, CropEdges.Right | CropEdges.Bottom, -506, -405, W, H, CropAspect.Of(origin));
        Assert.AreEqual(507, r.Width);
        Assert.AreEqual(405, r.Height);
    }

    [TestMethod]
    public void 新しい範囲は_Shift_なしなら2点を角にする()
    {
        Assert.AreEqual(new CropBox(100, 100, 300, 150), CropGeometry.New(100, 100, 400, 250, W, H));
        Assert.AreEqual(new CropBox(300, 400, 200, 100), CropGeometry.New(500, 500, 300, 400, W, H));
        Assert.AreEqual(new CropBox(1500, 0, 100, 1000), CropGeometry.New(1500, -50, 2000, 1200, W, H));
    }

    [TestMethod]
    public void 新しい範囲は_Shift_ありなら始めの点から縦横比を保って広げる()
    {
        Assert.AreEqual(new CropBox(100, 100, 300, 300), CropGeometry.New(100, 100, 400, 250, W, H, CropAspect.Square));
        Assert.AreEqual(new CropBox(300, 300, 200, 200), CropGeometry.New(500, 500, 300, 400, W, H, CropAspect.Square));
        // 画像の端で止まる
        Assert.AreEqual(new CropBox(1400, 800, 200, 200), CropGeometry.New(1400, 800, 2000, 900, W, H, CropAspect.Square));
        // 横長（16:9）
        var r = CropGeometry.New(0, 0, 320, 10, W, H, CropAspect.Landscape);
        Assert.AreEqual(new CropBox(0, 0, 320, 180), r);
    }

    [TestMethod]
    public void 画像の端から外へ向けて描き始めても範囲は画像の中にできる()
    {
        var r = CropGeometry.New(1600, 1000, 1700, 1100, W, H, CropAspect.Square);
        Assert.IsTrue(r.X >= 0 && r.Y >= 0 && r.Right <= W && r.Bottom <= H, r.ToString());
        Assert.AreEqual(r.Width, r.Height);
        r = CropGeometry.New(1600, 500, 1700, 500, W, H);
        Assert.IsTrue(r.Right <= W && r.Width >= 1, r.ToString());
    }
}
