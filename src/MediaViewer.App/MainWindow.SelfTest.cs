using MediaViewer.Core.Editing;
using MediaViewer.Core.Session;
using Microsoft.UI.Xaml.Controls;
using Windows.Foundation;

namespace MediaViewer.App;

/// <summary>
/// 自己試験（--self-test、SelfTest/SelfTestRunner）から使う入口。
/// 試験は本物の窓の上で、画面の部品を部品の仕組み（UI オートメーションと同じ道）で押して進める。
/// マウスのドラッグは擬似入力を使わず、ふだんのドラッグと同じ処理に位置を直接渡す（ここの Test… の関数）。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>ドラッグの試験で、マウスをつかんだことにする印（本物のポインターの番号とは重ならない）。</summary>
    private const uint SelfTestPointerId = uint.MaxValue;

    private string? _selfTestSavePath;

    /// <summary>セッションで届いたファイルを、保存の画面を出さずに保存するフォルダ（自己試験のときだけ使う）。</summary>
    private string? _selfTestReceiveFolder;

    /// <summary>自己試験の最中か。更新を扱わない・ほかの窓を前面に出さない。</summary>
    internal static bool SelfTestMode { get; set; }

    internal Task OpenForTestAsync(string path) => OpenAsync(path);

    internal string? TestCurrentPath => _currentPath;

    internal bool TestCanCrop => CanCrop;

    internal bool TestIsCropping => _cropping;

    internal CropBox TestCrop => _crop;

    /// <summary>表示中の画像の大きさ（向きを補正した画素数）。</summary>
    internal (int Width, int Height) TestImageSize => CropImageSize();

    internal ConversionWindow? TestConversionWindow => _conversionWindow;

    /// <summary>画像の画素の位置を、トリミングの層（ビューワー）の座標にする。</summary>
    internal Point TestImageToLayer(double x, double y) =>
        new(x * _viewport.Scale + _viewport.OffsetX, y * _viewport.Scale + _viewport.OffsetY);

    /// <summary>トリミングの枠の今の位置（層の座標）。</summary>
    internal Rect TestCropScreenRect => CropToScreen(_crop);

    /// <summary>ビューワーの中心を基準に、表示の倍率を factor 倍にする（ホイールで拡大したのと同じ）。</summary>
    internal void TestZoom(double factor) =>
        _viewport.ZoomTo(_viewport.Scale * factor, _viewport.ViewportWidth / 2, _viewport.ViewportHeight / 2);

    internal void TestFit() => _viewport.ResetToFit();

    // ---- トリミングのドラッグ（左ボタンを押す・動かす・離すのと同じ処理） ----

    internal bool TestCropPress(Point p)
    {
        if (!_cropping || _cropBusy || _cropPointer is not null) return false;
        BeginCropDrag(p, CropGrabMouse);
        _cropPointer = SelfTestPointerId;
        return true;
    }

    internal void TestCropMove(Point p, bool shift)
    {
        if (_cropPointer == SelfTestPointerId) MoveCropDrag(p, shift);
    }

    /// <summary>ドラッグの途中で Shift を押した・離した（キーを押したときと同じ処理）。</summary>
    internal void TestCropShift(bool down) => OnCropShiftChanged(down);

    internal void TestCropRelease()
    {
        if (_cropPointer == SelfTestPointerId) EndCropDrag();
    }

    /// <summary>次の「名前を付けて保存」で、保存の画面を出さずにこの場所へ保存する（1 回だけ）。</summary>
    internal void SetSelfTestSavePath(string path) => _selfTestSavePath = path;

    internal void SetSelfTestReceiveFolder(string folder) => _selfTestReceiveFolder = folder;

    internal SessionConnectDialog? TestSessionDialog => _sessionDialog;

    internal SessionConnection? TestSession => _session;

    internal bool TestSessionSending => _sessionSending;

    internal ListViewBase TestActiveSidebarList => ActiveSidebarList;

    internal Task TestSendSelectedAsync() => SendSelectedFilesAsync();

    private string? TakeSelfTestSavePath()
    {
        var path = _selfTestSavePath;
        _selfTestSavePath = null;
        return SelfTestMode ? path : null;
    }
}
