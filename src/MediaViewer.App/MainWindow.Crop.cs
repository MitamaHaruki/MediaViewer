using System.Runtime.InteropServices.WindowsRuntime;
using MediaViewer.Core.Conversion;
using MediaViewer.Core.Diagnostics;
using MediaViewer.Core.Editing;
using MediaViewer.Core.Media;
using MediaViewer.Imaging.Conversion;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;
using Microsoft.Windows.Storage.Pickers;
using Windows.ApplicationModel.DataTransfer;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.System;
using PointerDeviceType = Microsoft.UI.Input.PointerDeviceType;

namespace MediaViewer.App;

/// <summary>
/// トリミング（仕様決定事項 D27・D28）。右クリックメニューの「トリミング」で始め、切り抜く範囲を枠とつまみで決める。
/// Shift を押しながら大きさを変える（新しく描く）と、縦横比を保つ。
/// 編集中の右クリック（長押し）は編集用のメニュー（正方形・横長・縦長・サイズ指定・リセット・キャンセル）になる。
/// 右下のボタンで、名前を付けて保存・上書き保存（確認してから）・クリップボードにコピーができる。
/// 範囲は向きを補正した画像の画素の座標で持ち、表示の倍率・位置が変わっても同じ範囲を指す（ホイールでの拡大縮小もできる）。
/// 範囲の計算は <see cref="CropGeometry"/> で行う。
/// 対象は画素の画像だけ（SVG・HDR の画像・アルバムアートは対象外）。Esc・メニューの「キャンセル」・ファイルの切り替えでやめる。
/// </summary>
public sealed partial class MainWindow
{
    private const double CropHandleSize = 10;       // つまみの大きさ（DIP）
    private const double CropGrabMouse = 8;         // 枠・つまみをつかめる距離（DIP、マウス）
    private const double CropGrabTouch = 16;        // 同（タッチ・ペン）
    private const double CropNewThreshold = 3;      // 新しい範囲を描き始める移動量（DIP）

    private enum CropDragMode
    {
        None,
        Move,
        Resize,
        New,
        Pan,
    }

    /// <summary>8つのつまみが動かす辺（左上から時計回り）。</summary>
    private static readonly CropEdges[] CropHandleEdges =
    [
        CropEdges.Left | CropEdges.Top, CropEdges.Top, CropEdges.Right | CropEdges.Top, CropEdges.Right,
        CropEdges.Right | CropEdges.Bottom, CropEdges.Bottom, CropEdges.Left | CropEdges.Bottom, CropEdges.Left,
    ];

    private readonly Rectangle[] _cropHandles = new Rectangle[8];
    private bool _cropping;
    private bool _cropBusy;
    private bool _cropCanOverwrite;
    private int _cropGeneration;
    private CropBox _crop;              // 切り抜く範囲（向きを補正した画像の画素の座標）
    private CropDragMode _cropDrag;
    private CropEdges _cropEdges;
    private uint? _cropPointer;
    private Point _cropStartScreen;
    private Point _cropStartContent;
    private Point _cropLastScreen;      // ドラッグ中の最後の位置（Shift の押し離しで計算し直すため）
    private Point _cropPanLast;
    private CropBox _cropOrigin;        // ドラッグを始めたときの範囲

    /// <summary>表示中のものをトリミングできるか（画素の画像で、SVG・HDR ではない）。</summary>
    private bool CanCrop =>
        _currentKind == MediaKind.Image && _currentPath is not null && _image is { Vector: null } image && !image.Color.IsHdr && _viewport.HasContent;

    private void InitializeCrop()
    {
        for (var i = 0; i < _cropHandles.Length; i++)
        {
            _cropHandles[i] = new Rectangle
            {
                Width = CropHandleSize,
                Height = CropHandleSize,
                Fill = new SolidColorBrush(Microsoft.UI.Colors.White),
                Stroke = new SolidColorBrush(Windows.UI.Color.FromArgb(0xC0, 0, 0, 0)),
                StrokeThickness = 1,
            };
            CropCanvas.Children.Add(_cropHandles[i]);
        }
    }

    /// <summary>画像の大きさ（向きを補正した画素数）。</summary>
    private (int Width, int Height) CropImageSize() =>
        ((int)Math.Round(_viewport.ContentWidth), (int)Math.Round(_viewport.ContentHeight));

    private void OnContextCropClick(object sender, RoutedEventArgs e)
    {
        if (CtxCrop.IsChecked) StartCrop();
        else EndCrop();
    }

    private void StartCrop()
    {
        if (_cropping) return;
        if (!CanCrop || _currentPath is not { } path)
        {
            CtxCrop.IsChecked = false;
            return;
        }
        if (_autoPlay) SetAutoPlay(false);
        _cropping = true;
        _cropBusy = false;
        _cropCanOverwrite = false;
        var generation = ++_cropGeneration;
        var (imageWidth, imageHeight) = CropImageSize();
        _crop = CropGeometry.Whole(imageWidth, imageHeight);
        _cropDrag = CropDragMode.None;
        CropLayer.Visibility = CropActions.Visibility = Visibility.Visible;
        CropLayer.SetCursor(InputSystemCursorShape.Cross);
        UpdateCropButtons();
        UpdateCropOverlay();
        FocusViewer();
        CheckCropOverwritable(path, generation);
    }

    /// <summary>トリミングをやめる（保存せずに枠を消す）。</summary>
    private void EndCrop()
    {
        if (!_cropping) return;
        _cropping = false;
        _cropGeneration++;
        if (_cropPointer is not null)
        {
            CropLayer.ReleasePointerCaptures();
            _cropPointer = null;
        }
        _cropDrag = CropDragMode.None;
        CropLayer.Visibility = CropActions.Visibility = Visibility.Collapsed;
        CtxCrop.IsChecked = false;
    }

    /// <summary>上書き保存できる画像か（形式と、1枚だけの画像か）を裏で調べ、ボタンに反映する。</summary>
    private async void CheckCropOverwritable(string path, int generation)
    {
        bool can;
        try
        {
            can = await Task.Run(() => ImageConverter.CanOverwriteWithSameFormat(path));
        }
        catch (Exception ex)
        {
            AppLog.Warn("上書き保存できるかを調べられませんでした", ex);
            can = false;
        }
        if (generation != _cropGeneration) return;
        _cropCanOverwrite = can;
        UpdateCropButtons();
    }

    private void UpdateCropButtons()
    {
        CropSaveAsButton.IsEnabled = CropCopyButton.IsEnabled = !_cropBusy;
        CropSaveButton.IsEnabled = !_cropBusy && _cropCanOverwrite;
    }

    // ---- 表示 ----

    private void OnCropLayerSizeChanged(object sender, SizeChangedEventArgs e)
    {
        // 拡大して枠が画面の外へ出ても、題名の帯などへはみ出して描かないよう、層の大きさで切り取る
        CropLayer.Clip = new RectangleGeometry { Rect = new Rect(0, 0, e.NewSize.Width, e.NewSize.Height) };
        UpdateCropOverlay();
    }

    /// <summary>範囲の外を暗くし、枠・つまみ・大きさの表示を今の倍率・位置に合わせて置き直す。</summary>
    private void UpdateCropOverlay()
    {
        if (!_cropping) return;
        var width = Math.Max(0, CropLayer.ActualWidth);
        var height = Math.Max(0, CropLayer.ActualHeight);
        CropShadeOuter.Rect = new Rect(0, 0, width, height);
        var r = CropToScreen(_crop);
        // 暗くしない穴は層の中に収める（外へはみ出た部分は偶奇の塗り分けで逆に暗くなるため）
        var holeLeft = Math.Clamp(r.Left, 0, width);
        var holeTop = Math.Clamp(r.Top, 0, height);
        CropShadeInner.Rect = new Rect(holeLeft, holeTop, Math.Clamp(r.Right, 0, width) - holeLeft, Math.Clamp(r.Bottom, 0, height) - holeTop);
        foreach (var frame in new[] { CropFrame, CropFrameShadow })
        {
            Canvas.SetLeft(frame, r.X);
            Canvas.SetTop(frame, r.Y);
            frame.Width = r.Width;
            frame.Height = r.Height;
        }
        for (var i = 0; i < _cropHandles.Length; i++)
        {
            var edges = CropHandleEdges[i];
            var x = edges.HasFlag(CropEdges.Left) ? r.Left : edges.HasFlag(CropEdges.Right) ? r.Right : (r.Left + r.Right) / 2;
            var y = edges.HasFlag(CropEdges.Top) ? r.Top : edges.HasFlag(CropEdges.Bottom) ? r.Bottom : (r.Top + r.Bottom) / 2;
            Canvas.SetLeft(_cropHandles[i], x - CropHandleSize / 2);
            Canvas.SetTop(_cropHandles[i], y - CropHandleSize / 2);
        }
        CropSizeText.Text = $"{_crop.Width:N0} × {_crop.Height:N0}";
        // 大きさの表示は枠の左上の外側に置く（上に余裕がなければ内側）
        Canvas.SetLeft(CropSizeBadge, Math.Max(0, r.X) + (r.X >= 0 ? 0 : 8));
        Canvas.SetTop(CropSizeBadge, r.Y >= 30 ? r.Y - 28 : Math.Max(0, r.Y) + 8);
    }

    private Rect CropToScreen(CropBox content)
    {
        var s = _viewport.Scale;
        return new Rect(content.X * s + _viewport.OffsetX, content.Y * s + _viewport.OffsetY, content.Width * s, content.Height * s);
    }

    private Point ScreenToContent(Point p)
    {
        var s = _viewport.Scale > 0 ? _viewport.Scale : 1;
        return new Point((p.X - _viewport.OffsetX) / s, (p.Y - _viewport.OffsetY) / s);
    }

    // ---- マウス・タッチ ----

    private void OnCropPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        FocusViewer(FocusState.Pointer);
        var point = e.GetCurrentPoint(CropLayer);
        Trace($"crop pressed {e.Pointer.PointerDeviceType} {point.Position} cropping={_cropping} busy={_cropBusy} captured={_cropPointer}");
        if (!_cropping || _cropBusy || _cropPointer is not null) return;
        var mouse = e.Pointer.PointerDeviceType == PointerDeviceType.Mouse;
        if (mouse && point.Properties.IsMiddleButtonPressed)
        {
            // 中ボタンのドラッグで、拡大中の表示を動かす（左ドラッグは範囲の操作に使うため）
            if (_viewport.CanPan && CropLayer.CapturePointer(e.Pointer))
            {
                _cropPointer = e.Pointer.PointerId;
                _cropDrag = CropDragMode.Pan;
                _cropPanLast = point.Position;
                CropLayer.SetCursor(InputSystemCursorShape.SizeAll);
            }
            e.Handled = true;
            return;
        }
        if (mouse && !point.Properties.IsLeftButtonPressed) return; // 右クリックはメニュー

        BeginCropDrag(point.Position, mouse ? CropGrabMouse : CropGrabTouch);
        if (CropLayer.CapturePointer(e.Pointer)) _cropPointer = e.Pointer.PointerId;
        else _cropDrag = CropDragMode.None;
        Trace($"crop drag {_cropDrag} edges={_cropEdges} start={_cropStartContent}");
        e.Handled = true;
    }

    /// <summary>
    /// 位置 p（層の座標）でドラッグを始める。つまみ・枠の線の近くなら大きさを変え、範囲の中なら動かし、
    /// それ以外は新しく範囲を描く。grab は、つまみ・枠の線をつかめる距離。
    /// </summary>
    private void BeginCropDrag(Point p, double grab)
    {
        var screen = CropToScreen(_crop);
        var edges = HitCropEdges(screen, p, grab);
        _cropOrigin = _crop;
        _cropStartScreen = _cropLastScreen = p;
        _cropStartContent = ScreenToContent(p);
        _cropEdges = edges;
        _cropDrag = edges != CropEdges.None ? CropDragMode.Resize
            : screen.Contains(p) && !CropCoversWholeImage() ? CropDragMode.Move
            : CropDragMode.New;
    }

    private void OnCropPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_cropping) return;
        var point = e.GetCurrentPoint(CropLayer);
        if (_cropPointer != e.Pointer.PointerId)
        {
            if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) UpdateCropCursor(point.Position);
            return;
        }
        var p = point.Position;
        if (_cropDrag == CropDragMode.Pan)
        {
            _viewport.Pan(p.X - _cropPanLast.X, p.Y - _cropPanLast.Y);
            _cropPanLast = p;
            e.Handled = true;
            return;
        }
        if (MoveCropDrag(p, e.KeyModifiers.HasFlag(VirtualKeyModifiers.Shift))) e.Handled = true;
    }

    /// <summary>ドラッグ中に位置 p（層の座標）へ動いた。範囲を変えたら true。</summary>
    private bool MoveCropDrag(Point p, bool shift)
    {
        _cropLastScreen = p;
        return ApplyCropDrag(p, shift);
    }

    /// <summary>
    /// ドラッグの今の位置 p（画面の座標）から範囲を求めて表示する。shift なら、ドラッグを始めたときの範囲の縦横比を保つ。
    /// 範囲を変えたら true。
    /// </summary>
    private bool ApplyCropDrag(Point p, bool shift)
    {
        var (imageWidth, imageHeight) = CropImageSize();
        var c = ScreenToContent(p);
        var dx = c.X - _cropStartContent.X;
        var dy = c.Y - _cropStartContent.Y;
        var keep = shift ? CropAspect.Of(_cropOrigin) : (CropAspect?)null;
        switch (_cropDrag)
        {
            case CropDragMode.Move:
                _crop = CropGeometry.Move(_cropOrigin, dx, dy, imageWidth, imageHeight);
                break;
            case CropDragMode.Resize:
                _crop = CropGeometry.Resize(_cropOrigin, _cropEdges, dx, dy, imageWidth, imageHeight, keep);
                break;
            case CropDragMode.New:
                if (Math.Abs(p.X - _cropStartScreen.X) < CropNewThreshold && Math.Abs(p.Y - _cropStartScreen.Y) < CropNewThreshold) return false;
                _crop = CropGeometry.New(_cropStartContent.X, _cropStartContent.Y, c.X, c.Y, imageWidth, imageHeight, keep);
                break;
            default:
                return false;
        }
        UpdateCropOverlay();
        return true;
    }

    /// <summary>ドラッグ中に Shift を押した・離したときは、マウスを動かさなくてもすぐ範囲を計算し直す。</summary>
    private void OnCropShiftChanged(bool down)
    {
        if (!_cropping || _cropPointer is null || _cropDrag is not (CropDragMode.Resize or CropDragMode.New)) return;
        ApplyCropDrag(_cropLastScreen, down);
    }

    private void OnCropPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        Trace($"crop released {e.GetCurrentPoint(CropLayer).Position} crop={_crop}");
        if (_cropPointer != e.Pointer.PointerId) return;
        CropLayer.ReleasePointerCapture(e.Pointer);
        EndCropDrag();
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) UpdateCropCursor(e.GetCurrentPoint(CropLayer).Position);
    }

    private void EndCropDrag()
    {
        _cropPointer = null;
        _cropDrag = CropDragMode.None;
    }

    /// <summary>マウスの下にあるもの（つまみ・枠の内側・外側）に合わせてマウスの形を変える。</summary>
    private void UpdateCropCursor(Point position)
    {
        var screen = CropToScreen(_crop);
        var edges = HitCropEdges(screen, position, CropGrabMouse);
        CropLayer.SetCursor(edges switch
        {
            CropEdges.Left | CropEdges.Top or CropEdges.Right | CropEdges.Bottom => InputSystemCursorShape.SizeNorthwestSoutheast,
            CropEdges.Right | CropEdges.Top or CropEdges.Left | CropEdges.Bottom => InputSystemCursorShape.SizeNortheastSouthwest,
            CropEdges.Left or CropEdges.Right => InputSystemCursorShape.SizeWestEast,
            CropEdges.Top or CropEdges.Bottom => InputSystemCursorShape.SizeNorthSouth,
            _ when screen.Contains(position) && !CropCoversWholeImage() => InputSystemCursorShape.SizeAll,
            _ => InputSystemCursorShape.Cross,
        });
    }

    /// <summary>点 p が枠のどの辺（角なら2辺）の近くにあるか。近い方の辺を選ぶ。</summary>
    private static CropEdges HitCropEdges(Rect r, Point p, double grab)
    {
        if (p.X < r.Left - grab || p.X > r.Right + grab || p.Y < r.Top - grab || p.Y > r.Bottom + grab) return CropEdges.None;
        var edges = CropEdges.None;
        var (dl, dr) = (Math.Abs(p.X - r.Left), Math.Abs(p.X - r.Right));
        if (Math.Min(dl, dr) <= grab) edges |= dl <= dr ? CropEdges.Left : CropEdges.Right;
        var (dt, db) = (Math.Abs(p.Y - r.Top), Math.Abs(p.Y - r.Bottom));
        if (Math.Min(dt, db) <= grab) edges |= dt <= db ? CropEdges.Top : CropEdges.Bottom;
        return edges;
    }

    private bool CropCoversWholeImage()
    {
        var (imageWidth, imageHeight) = CropImageSize();
        return _crop.X <= 0 && _crop.Y <= 0 && _crop.Width >= imageWidth && _crop.Height >= imageHeight;
    }

    private PixelRect CropPixels() => new(_crop.X, _crop.Y, _crop.Width, _crop.Height);

    // ---- 編集用のメニュー（仕様決定事項 D28） ----

    private void OnCropContextMenuOpening(object? sender, object e)
    {
        foreach (var item in CropContextMenu.Items) item.IsEnabled = _cropping && !_cropBusy;
    }

    private void OnCropSquareClick(object sender, RoutedEventArgs e) => ApplyCropPreset(CropAspect.Square);

    private void OnCropLandscapeClick(object sender, RoutedEventArgs e) => ApplyCropPreset(CropAspect.Landscape);

    private void OnCropPortraitClick(object sender, RoutedEventArgs e) => ApplyCropPreset(CropAspect.Portrait);

    /// <summary>縦横比の決まった、画像に収まるいちばん大きな範囲を、画像の中心に出す（その後は自由に変えられる）。</summary>
    private void ApplyCropPreset(CropAspect aspect)
    {
        if (!_cropping || _cropBusy) return;
        var (imageWidth, imageHeight) = CropImageSize();
        SetCrop(CropGeometry.Preset(imageWidth, imageHeight, aspect));
    }

    private void OnCropResetClick(object sender, RoutedEventArgs e)
    {
        if (!_cropping || _cropBusy) return;
        var (imageWidth, imageHeight) = CropImageSize();
        SetCrop(CropGeometry.Whole(imageWidth, imageHeight));
    }

    private void OnCropCancelClick(object sender, RoutedEventArgs e) => EndCrop();

    /// <summary>幅・高さ（画素）を入れて範囲を決める。今の範囲の中心に置き、画像の中に収める。</summary>
    private async void OnCropSizeClick(object sender, RoutedEventArgs e)
    {
        if (!_cropping || _cropBusy) return;
        var generation = _cropGeneration;
        var (imageWidth, imageHeight) = CropImageSize();
        var widthBox = CreateCropSizeBox("幅（画素）", _crop.Width, imageWidth);
        var heightBox = CreateCropSizeBox("高さ（画素）", _crop.Height, imageHeight);
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "サイズ指定",
            Content = new StackPanel { Spacing = 12, MinWidth = 240, Children = { widthBox, heightBox } },
            PrimaryButtonText = "決定",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Primary,
            RequestedTheme = ElementTheme.Dark,
        };
        var result = await dialog.ShowAsync();
        if (result != ContentDialogResult.Primary || !_cropping || generation != _cropGeneration) return;
        var width = double.IsNaN(widthBox.Value) ? _crop.Width : (int)Math.Round(widthBox.Value);
        var height = double.IsNaN(heightBox.Value) ? _crop.Height : (int)Math.Round(heightBox.Value);
        SetCrop(CropGeometry.Sized(_crop, width, height, imageWidth, imageHeight));
    }

    private static NumberBox CreateCropSizeBox(string header, int value, int maximum)
    {
        var box = new NumberBox
        {
            Header = header,
            Value = value,
            Minimum = 1,
            Maximum = maximum,
            SmallChange = 1,
            LargeChange = 10,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            ValidationMode = NumberBoxValidationMode.InvalidInputOverwritten,
            NumberFormatter = new Windows.Globalization.NumberFormatting.DecimalFormatter { FractionDigits = 0, IsGrouped = false },
        };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, header);
        return box;
    }

    /// <summary>メニューで決めた範囲を出す（ドラッグの途中なら、それはやめる）。</summary>
    private void SetCrop(CropBox crop)
    {
        if (_cropPointer is not null)
        {
            CropLayer.ReleasePointerCaptures();
            _cropPointer = null;
        }
        _cropDrag = CropDragMode.None;
        _crop = crop;
        UpdateCropOverlay();
        FocusViewer();
    }

    // ---- 保存・コピー ----

    private async void OnCropSaveAsClick(object sender, RoutedEventArgs e)
    {
        if (!_cropping || _cropBusy || _currentPath is not { } path) return;
        var rect = CropPixels();
        var output = await PickCropOutputAsync(path);
        if (string.IsNullOrEmpty(output) || !_cropping || path != _currentPath) return;
        var target = ConversionFormats.FromPath(output);
        if (target is not { } format || !IsCropWritable(format))
        {
            ShowMessage("この形式では保存できません。PNG・JPEG などの画像の形式を選んでください。", InfoBarSeverity.Warning);
            return;
        }
        // 元のファイルを選んだ場合は、保存の画面で上書きを確かめ済みなので、そのまま上書き保存にする
        var replace = ConversionPaths.IsSameFile(path, output);
        if (replace && !_cropCanOverwrite)
        {
            ShowMessage("この画像は上書き保存できません。別の名前で保存してください。", InfoBarSeverity.Warning);
            return;
        }
        await SaveCropAsync(path, rect, output, format, replace);
    }

    /// <summary>保存先を選ぶ画面を出し、選んだファイルの場所を返す（やめたら null）。</summary>
    private async Task<string?> PickCropOutputAsync(string path)
    {
        // 自己試験では、保存の画面（アプリの外の Windows の画面）を出さずに、決めた場所へ保存する
        if (TakeSelfTestSavePath() is { } testPath) return testPath;
        try
        {
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(path) + "_トリミング",
                SuggestedFolder = Path.GetDirectoryName(path) ?? "",
                ShowOverwritePrompt = true,
            };
            // 元と同じ形式（書けるなら）を最初に、ほかの画像の形式を続ける
            var source = ConversionFormats.FromPath(path);
            var formats = new List<ConversionFormat>();
            if (source is { } s && IsCropWritable(s)) formats.Add(s);
            formats.AddRange(CropFormats.Where(f => !formats.Contains(f) && IsCropWritable(f)));
            foreach (var f in formats) picker.FileTypeChoices.Add(f.DisplayName(), CropExtensions(f));
            picker.DefaultFileExtension = formats[0].Extension();
            var result = await picker.PickSaveFileAsync();
            return result?.Path;
        }
        catch (Exception ex)
        {
            ShowMessage($"保存先を選べませんでした：{ex.Message}", InfoBarSeverity.Warning);
            return null;
        }
    }

    private async void OnCropSaveClick(object sender, RoutedEventArgs e)
    {
        if (!_cropping || _cropBusy || !_cropCanOverwrite || _currentPath is not { } path) return;
        if (ConversionFormats.FromPath(path) is not { } format) return;
        var rect = CropPixels();
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "上書き保存",
            Content = $"「{Path.GetFileName(path)}」を、切り抜いた画像で上書きしますか？元の画像には戻せません。",
            PrimaryButtonText = "上書き",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ElementTheme.Dark,
        };
        if (await dialog.ShowAsync() != ContentDialogResult.Primary) return;
        if (!_cropping || path != _currentPath) return;
        await SaveCropAsync(path, rect, path, format, replace: true);
    }

    /// <summary>切り抜いた画像を保存する。上書きなら、保存の後で開き直して切り抜いた画像を表示する。</summary>
    private async Task SaveCropAsync(string input, PixelRect rect, string output, ConversionFormat target, bool replace)
    {
        _cropBusy = true;
        UpdateCropButtons();
        LoadingRing.IsActive = true;
        try
        {
            var tools = target == ConversionFormat.WebP ? FfmpegTools.Locate() : null;
            var prep = await Task.Run(() => ImageConverter.Prepare(input, target, CancellationToken.None).WithCrop(rect));
            if (replace) await ImageConverter.ReplaceOriginalAsync(prep, tools, CancellationToken.None);
            else await ImageConverter.ExecuteAsync(prep, output, overwrite: true, tools, null, CancellationToken.None);
            AppLog.Info($"トリミングを保存しました：{target}（{rect.Width}x{rect.Height}、上書き {replace}）");
        }
        catch (Exception ex)
        {
            AppLog.Error("トリミングの保存に失敗しました", ex);
            ShowMessage(ex switch
            {
                UnauthorizedAccessException => "保存先に書き込む権限がありません。",
                IOException io => $"保存できませんでした：{io.Message}",
                NotSupportedException or InvalidOperationException or InvalidDataException => ex.Message,
                _ => "保存できませんでした。（詳細はログに記録しました）",
            }, InfoBarSeverity.Error);
            return;
        }
        finally
        {
            _cropBusy = false;
            LoadingRing.IsActive = false;
            UpdateCropButtons();
        }
        EndCrop();
        if (replace && _currentPath == input) await OpenAsync(input);
        ShowMessage($"保存しました：{Path.GetFileName(output)}", InfoBarSeverity.Success);
    }

    private async void OnCropCopyClick(object sender, RoutedEventArgs e)
    {
        if (!_cropping || _cropBusy || _currentPath is not { } path) return;
        var rect = CropPixels();
        _cropBusy = true;
        UpdateCropButtons();
        try
        {
            var png = await Task.Run(() => ImageConverter.EncodeCroppedSrgbPng(path, rect, CancellationToken.None));
            var package = new DataPackage();
            // 画像として（多くのアプリ向け）と、透過を保つ PNG として（PNG を読めるアプリ向け）の両方を渡す
            package.SetBitmap(RandomAccessStreamReference.CreateFromStream(await ToStreamAsync(png)));
            package.SetData("PNG", await ToStreamAsync(png));
            Clipboard.SetContent(package);
            Clipboard.Flush();
        }
        catch (Exception ex)
        {
            AppLog.Error("トリミングのコピーに失敗しました", ex);
            ShowMessage($"クリップボードにコピーできませんでした：{ex.Message}", InfoBarSeverity.Warning);
            return;
        }
        finally
        {
            _cropBusy = false;
            UpdateCropButtons();
        }
        EndCrop();
        ShowMessage("クリップボードにコピーしました。", InfoBarSeverity.Success);
    }

    private static async Task<InMemoryRandomAccessStream> ToStreamAsync(byte[] data)
    {
        var stream = new InMemoryRandomAccessStream();
        await stream.WriteAsync(data.AsBuffer());
        stream.Seek(0);
        return stream;
    }

    /// <summary>トリミングの保存に使える形式（名前を付けて保存で選べる順）。</summary>
    private static readonly ConversionFormat[] CropFormats =
    [
        ConversionFormat.Png, ConversionFormat.Jpeg, ConversionFormat.WebP, ConversionFormat.Tiff, ConversionFormat.Bmp, ConversionFormat.Gif,
    ];

    private static bool IsCropWritable(ConversionFormat f) => CropFormats.Contains(f) && (f != ConversionFormat.WebP || FfmpegTools.Locate() is not null);

    private static List<string> CropExtensions(ConversionFormat f) => f switch
    {
        ConversionFormat.Jpeg => [".jpg", ".jpeg"],
        ConversionFormat.Tiff => [".tif", ".tiff"],
        _ => [f.Extension()],
    };
}
