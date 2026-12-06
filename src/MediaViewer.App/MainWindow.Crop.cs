using System.Runtime.InteropServices.WindowsRuntime;
using MediaViewer.Core.Conversion;
using MediaViewer.Core.Diagnostics;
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
using PointerDeviceType = Microsoft.UI.Input.PointerDeviceType;

namespace MediaViewer.App;

/// <summary>
/// トリミング（仕様決定事項 D27）。右クリックメニューの「トリミング」で始め、切り抜く範囲を枠とつまみで決める。
/// 右下のボタンで、名前を付けて保存・上書き保存（確認してから）・クリップボードにコピーができる。
/// 範囲は向きを補正した画像の画素の座標で持ち、表示の倍率・位置が変わっても同じ範囲を指す（ホイールでの拡大縮小もできる）。
/// 対象は画素の画像だけ（SVG・HDR の画像・アルバムアートは対象外）。Esc・ファイルの切り替えでやめる。
/// </summary>
public sealed partial class MainWindow
{
    private const double CropHandleSize = 10;       // つまみの大きさ（DIP）
    private const double CropGrabMouse = 8;         // 枠・つまみをつかめる距離（DIP、マウス）
    private const double CropGrabTouch = 16;        // 同（タッチ・ペン）
    private const double CropNewThreshold = 3;      // 新しい範囲を描き始める移動量（DIP）

    [Flags]
    private enum CropEdges
    {
        None = 0,
        Left = 1,
        Top = 2,
        Right = 4,
        Bottom = 8,
    }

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
    private Rect _crop;                 // 切り抜く範囲（向きを補正した画像の画素の座標、整数）
    private CropDragMode _cropDrag;
    private CropEdges _cropEdges;
    private uint? _cropPointer;
    private Point _cropStartScreen;
    private Point _cropStartContent;
    private Point _cropPanLast;
    private Rect _cropOrigin;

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
        // 編集中も右クリック（長押し）でメニューを出せるようにする（「トリミング」をもう一度選ぶとやめる）
        CropLayer.ContextFlyout = ViewerContextMenu;
    }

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
        _crop = new Rect(0, 0, _viewport.ContentWidth, _viewport.ContentHeight);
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
        CropSizeText.Text = $"{(int)_crop.Width:N0} × {(int)_crop.Height:N0}";
        // 大きさの表示は枠の左上の外側に置く（上に余裕がなければ内側）
        Canvas.SetLeft(CropSizeBadge, Math.Max(0, r.X) + (r.X >= 0 ? 0 : 8));
        Canvas.SetTop(CropSizeBadge, r.Y >= 30 ? r.Y - 28 : Math.Max(0, r.Y) + 8);
    }

    private Rect CropToScreen(Rect content)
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

        var screen = CropToScreen(_crop);
        var edges = HitCropEdges(screen, point.Position, mouse ? CropGrabMouse : CropGrabTouch);
        _cropOrigin = _crop;
        _cropStartScreen = point.Position;
        _cropStartContent = ScreenToContent(point.Position);
        _cropEdges = edges;
        _cropDrag = edges != CropEdges.None ? CropDragMode.Resize
            : screen.Contains(point.Position) && !CropCoversWholeImage() ? CropDragMode.Move
            : CropDragMode.New;
        if (CropLayer.CapturePointer(e.Pointer)) _cropPointer = e.Pointer.PointerId;
        else _cropDrag = CropDragMode.None;
        Trace($"crop drag {_cropDrag} edges={_cropEdges} start={_cropStartContent}");
        e.Handled = true;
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
        switch (_cropDrag)
        {
            case CropDragMode.Pan:
                _viewport.Pan(p.X - _cropPanLast.X, p.Y - _cropPanLast.Y);
                _cropPanLast = p;
                break;
            case CropDragMode.Move:
                _crop = MoveCrop(_cropOrigin, ScreenToContent(p));
                break;
            case CropDragMode.Resize:
                _crop = ResizeCrop(_cropOrigin, _cropEdges, ScreenToContent(p));
                break;
            case CropDragMode.New:
                if (Math.Abs(p.X - _cropStartScreen.X) < CropNewThreshold && Math.Abs(p.Y - _cropStartScreen.Y) < CropNewThreshold) return;
                _crop = NewCrop(_cropStartContent, ScreenToContent(p));
                break;
            default:
                return;
        }
        UpdateCropOverlay();
        e.Handled = true;
    }

    private void OnCropPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        Trace($"crop released {e.GetCurrentPoint(CropLayer).Position} crop={_crop}");
        if (_cropPointer != e.Pointer.PointerId) return;
        CropLayer.ReleasePointerCapture(e.Pointer);
        _cropPointer = null;
        _cropDrag = CropDragMode.None;
        if (e.Pointer.PointerDeviceType == PointerDeviceType.Mouse) UpdateCropCursor(e.GetCurrentPoint(CropLayer).Position);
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

    private bool CropCoversWholeImage() =>
        _crop.X <= 0 && _crop.Y <= 0 && _crop.Width >= _viewport.ContentWidth && _crop.Height >= _viewport.ContentHeight;

    private Rect MoveCrop(Rect origin, Point content)
    {
        var dx = Math.Round(content.X - _cropStartContent.X);
        var dy = Math.Round(content.Y - _cropStartContent.Y);
        var x = Math.Clamp(origin.X + dx, 0, Math.Max(0, _viewport.ContentWidth - origin.Width));
        var y = Math.Clamp(origin.Y + dy, 0, Math.Max(0, _viewport.ContentHeight - origin.Height));
        return new Rect(x, y, origin.Width, origin.Height);
    }

    /// <summary>つまんだ辺を動かす。辺は画像の中に収め、反対の辺を越えない（1 画素以上残す）。</summary>
    private Rect ResizeCrop(Rect origin, CropEdges edges, Point content)
    {
        var dx = content.X - _cropStartContent.X;
        var dy = content.Y - _cropStartContent.Y;
        double l = origin.Left, t = origin.Top, r = origin.Right, b = origin.Bottom;
        if (edges.HasFlag(CropEdges.Left)) l = Math.Clamp(Math.Round(origin.Left + dx), 0, r - 1);
        if (edges.HasFlag(CropEdges.Right)) r = Math.Clamp(Math.Round(origin.Right + dx), l + 1, _viewport.ContentWidth);
        if (edges.HasFlag(CropEdges.Top)) t = Math.Clamp(Math.Round(origin.Top + dy), 0, b - 1);
        if (edges.HasFlag(CropEdges.Bottom)) b = Math.Clamp(Math.Round(origin.Bottom + dy), t + 1, _viewport.ContentHeight);
        return new Rect(l, t, r - l, b - t);
    }

    /// <summary>ドラッグの始めの点と今の点を角とする、新しい範囲（画像の中に収め、1 画素以上）。</summary>
    private Rect NewCrop(Point start, Point current)
    {
        var (w, h) = (_viewport.ContentWidth, _viewport.ContentHeight);
        var x0 = Math.Clamp(Math.Round(start.X), 0, w);
        var x1 = Math.Clamp(Math.Round(current.X), 0, w);
        var y0 = Math.Clamp(Math.Round(start.Y), 0, h);
        var y1 = Math.Clamp(Math.Round(current.Y), 0, h);
        var (l, r) = (Math.Min(x0, x1), Math.Max(x0, x1));
        var (t, b) = (Math.Min(y0, y1), Math.Max(y0, y1));
        if (r - l < 1) (l, r) = r + 1 <= w ? (l, l + 1) : (w - 1, w);
        if (b - t < 1) (t, b) = b + 1 <= h ? (t, t + 1) : (h - 1, h);
        return new Rect(l, t, r - l, b - t);
    }

    private PixelRect CropPixels() =>
        new((int)Math.Round(_crop.X), (int)Math.Round(_crop.Y), (int)Math.Round(_crop.Width), (int)Math.Round(_crop.Height));

    // ---- 保存・コピー ----

    private async void OnCropSaveAsClick(object sender, RoutedEventArgs e)
    {
        if (!_cropping || _cropBusy || _currentPath is not { } path) return;
        var rect = CropPixels();
        var source = ConversionFormats.FromPath(path);
        string? output;
        try
        {
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(path) + "_トリミング",
                SuggestedFolder = Path.GetDirectoryName(path) ?? "",
                ShowOverwritePrompt = true,
            };
            // 元と同じ形式（書けるなら）を最初に、ほかの画像の形式を続ける
            var formats = new List<ConversionFormat>();
            if (source is { } s && IsCropWritable(s)) formats.Add(s);
            formats.AddRange(CropFormats.Where(f => !formats.Contains(f) && IsCropWritable(f)));
            foreach (var f in formats) picker.FileTypeChoices.Add(f.DisplayName(), CropExtensions(f));
            picker.DefaultFileExtension = formats[0].Extension();
            var result = await picker.PickSaveFileAsync();
            output = result?.Path;
        }
        catch (Exception ex)
        {
            ShowMessage($"保存先を選べませんでした：{ex.Message}", InfoBarSeverity.Warning);
            return;
        }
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
