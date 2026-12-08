using MediaViewer.Core.Editing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Rectangle = Microsoft.UI.Xaml.Shapes.Rectangle;

namespace MediaViewer.App.SelfTest;

/// <summary>
/// トリミングの試験（仕様決定事項 D27・D28）。右クリックのメニューで始め、編集用のメニュー・ドラッグ・Shift・サイズ指定・
/// 名前を付けて保存・上書き保存・キャンセルを、色の画像（1600×1000、4×2 マス）で確かめる。
/// クリップボードへのコピーは、利用者のクリップボードを書き換えてしまうので試さない。
/// </summary>
internal sealed partial class SelfTestRunner
{
    private async Task CropChecks()
    {
        var blocks = Path.Combine(_work, "blocks.png");
        await CreateBlocksAsync(blocks);
        if (!await OpenImage(blocks, 1600, 1000)) return;
        await Shot(_window, "トリミング_開いた");

        // 右クリックのメニューの「トリミング」で始める
        if (await OpenContextMenuAt(ViewerCenter()) is not { } normal)
        {
            Check(false, "右クリックのメニューが開く");
            return;
        }
        Check(normal.Menu == Named<MenuFlyout>("ViewerContextMenu"), "右クリックでふだんのメニューが開く");
        var cropItem = Named<ToggleMenuFlyoutItem>("CtxCrop");
        Check(cropItem.IsEnabled && !cropItem.IsChecked, "メニューの「トリミング」が押せて、まだ選ばれていない");
        Press(cropItem);
        Check(await WaitUntil(() => _window.TestIsCropping), "「トリミング」でトリミングが始まる");
        await WaitUntil(() => !normal.Menu.IsOpen, 2000);
        await Settle();
        CheckCrop(new CropBox(0, 0, 1600, 1000), "始めは画像全体");
        Check(Named<FrameworkElement>("CropLayer").Visibility == Visibility.Visible && Named<FrameworkElement>("CropActions").Visibility == Visibility.Visible,
            "枠と、保存・コピーのボタンが出る");
        Check(Named<TextBlock>("CropSizeText").Text == "1,600 × 1,000", $"大きさの表示が「1,600 × 1,000」（{Named<TextBlock>("CropSizeText").Text}）");
        Check(Named<Button>("CropSaveAsButton").IsEnabled && Named<Button>("CropCopyButton").IsEnabled, "名前を付けて保存・コピーのボタンが押せる");
        Check(await WaitUntil(() => Named<Button>("CropSaveButton").IsEnabled), "PNG の画像は上書き保存のボタンが押せる");
        await Shot(_window, "トリミング_始めた");

        // 編集中の右クリックは編集用のメニュー
        if (await OpenContextMenuAt(ViewerCenter()) is not { } edit)
        {
            Check(false, "トリミング中に右クリックのメニューが開く");
            return;
        }
        Check(edit.Menu == Named<MenuFlyout>("CropContextMenu"), "トリミング中の右クリックは編集用のメニュー");
        var names = VisibleItems(edit.Menu).Select(i => i.Text).ToList();
        Check(names.SequenceEqual(["正方形", "横長", "縦長", "サイズ指定", "リセット", "キャンセル"]), $"編集用のメニューの項目（{string.Join("・", names)}）");
        Check(edit.Menu.Items.OfType<MenuFlyoutSeparator>().Count() == 1, "「サイズ指定」と「リセット」の間に区切りの線がある");
        Check(VisibleItems(edit.Menu).All(i => i.IsEnabled), "編集用のメニューの項目がすべて押せる");
        foreach (var item in VisibleItems(edit.Menu)) await CheckCentered($"編集用のメニュー：{item.Text}", item, Axis.Vertical, inset: 1);
        Press(VisibleItems(edit.Menu).First(i => i.Text == "正方形"));
        await WaitUntil(() => !edit.Menu.IsOpen, 2000);
        await Settle();
        CheckCrop(new CropBox(300, 0, 1000, 1000), "「正方形」で 1:1 の範囲が真ん中に出る");
        await Shot(_window, "トリミング_正方形");

        await PickCropMenu("横長");
        CheckCrop(new CropBox(0, 50, 1600, 900), "「横長」で 16:9 の範囲が真ん中に出る");
        await PickCropMenu("縦長");
        CheckCrop(new CropBox(521, 4, 558, 992), "「縦長」で 9:16 の範囲が真ん中に出る");
        await PickCropMenu("リセット");
        CheckCrop(new CropBox(0, 0, 1600, 1000), "「リセット」で画像全体に戻る");

        // ドラッグ（左ボタンを押す・動かす・離すのと同じ処理に、位置を直接渡す）
        await Drag(200, 100, 1000, 600);
        CheckCrop(new CropBox(200, 100, 800, 500), "外からドラッグすると新しい範囲を描く", 1);
        await Drag(600, 350, 700, 400);
        CheckCrop(new CropBox(300, 150, 800, 500), "範囲の中をドラッグすると範囲が動く", 1);
        await Drag(1100, 650, 1300, 750);
        CheckCrop(new CropBox(300, 150, 1000, 600), "右下のつまみで大きさが変わる", 1);
        await Drag(300, 450, 400, 450);
        CheckCrop(new CropBox(400, 150, 900, 600), "左の枠の線で幅が変わる", 1);

        // Shift で縦横比を保つ（仕様決定事項 D28）
        await PickCropMenu("横長");
        await Drag(0, 50, 800, 500, shift: true);
        var c = _window.TestCrop;
        CheckCrop(new CropBox(800, 500, 800, 450), "Shift を押しながら左上のつまみを動かすと 16:9 のまま、右下を基準に小さくなる", 1);
        Check(c.Width * 9 == c.Height * 16, $"Shift のときの比がぴったり 16:9（{c.Width}×{c.Height}）");

        await PickCropMenu("正方形");
        var start = _window.TestImageToLayer(1300, 500);
        Check(_window.TestCropPress(start), "右の枠の線をつかめる");
        _window.TestCropMove(_window.TestImageToLayer(1100, 500), shift: false);
        await Settle(100);
        CheckCrop(new CropBox(300, 0, 800, 1000), "ドラッグ中（Shift なし）は幅だけ変わる", 1);
        _window.TestCropShift(true);
        await Settle(100);
        CheckCrop(new CropBox(300, 100, 800, 800), "ドラッグ中に Shift を押すと、すぐ 1:1 になる（左の線と上下の真ん中を基準）", 1);
        _window.TestCropShift(false);
        await Settle(100);
        CheckCrop(new CropBox(300, 0, 800, 1000), "Shift を離すと元に戻る", 1);
        _window.TestCropRelease();

        // 拡大しても範囲は画像の同じ所を指し、枠は表示に合わせて動く
        await PickCropMenu("正方形");
        _window.TestZoom(2);
        await Settle(300);
        var frame = Named<Rectangle>("CropFrame");
        var expected = _window.TestCropScreenRect;
        Check(_window.TestCrop == new CropBox(300, 0, 1000, 1000)
            && Math.Abs(Canvas.GetLeft(frame) - expected.X) < 0.5 && Math.Abs(frame.Width - expected.Width) < 0.5,
            $"拡大しても範囲は変わらず、枠が表示に合わせて動く（枠の幅 {frame.Width:0} DIP）");
        var layer = Named<FrameworkElement>("CropLayer");
        Check(layer.Clip is { } clip && clip.Rect.Width == layer.ActualWidth && clip.Rect.Height == layer.ActualHeight,
            "枠がはみ出して題名の帯などに描かれないよう、層の大きさで切り取っている");
        await Shot(_window, "トリミング_拡大");
        _window.TestFit();
        await Settle(300);

        await SizeDialogChecks();
        await CropPanelCentering();
        await SaveAsChecks(blocks);
        await NotCroppableChecks();
        await OverwriteChecks(blocks);
        Note("クリップボードへのコピーは、利用者のクリップボードを書き換えるので試しません");
    }

    /// <summary>サイズ指定の画面：今の大きさと上限が入っていて、決定で今の範囲の真ん中に置き、キャンセルでは変わらない。</summary>
    private async Task SizeDialogChecks()
    {
        await PickCropMenu("正方形");
        await PickCropMenu("サイズ指定");
        if (await WaitDialog(_window) is not { } dialog)
        {
            Check(false, "「サイズ指定」で画面が開く");
            return;
        }
        var boxes = dialog.Content is Panel panel ? panel.Children.OfType<NumberBox>().ToList() : [];
        Check(dialog.Title as string == "サイズ指定" && boxes.Count == 2, "「サイズ指定」の画面が開き、幅・高さの欄がある");
        if (boxes.Count != 2) return;
        var (width, height) = (boxes[0], boxes[1]);
        Check(width.Header as string == "幅（画素）" && height.Header as string == "高さ（画素）", "欄の見出しが「幅（画素）」「高さ（画素）」");
        Check(width.Value == 1000 && height.Value == 1000, $"欄に今の大きさが入っている（{width.Value}×{height.Value}）");
        Check(width.Maximum == 1600 && height.Maximum == 1000 && width.Minimum == 1 && height.Minimum == 1,
            $"欄の上限が画像の大きさ（{width.Maximum}×{height.Maximum}）、下限が 1");
        await Shot(_window, "トリミング_サイズ指定");
        if (DialogButton(dialog, "PrimaryButton") is { } ok) await CheckCentered("サイズ指定：決定", ok);
        if (DialogButton(dialog, "CloseButton") is { } close) await CheckCentered("サイズ指定：キャンセル", close);
        // 幅の欄は開いたときに入力中（数字が選ばれて色が付く）なので、同じ作りの高さの欄で測る
        await CheckNumberBoxCentered("サイズ指定：高さの欄", height);

        width.Value = 400;
        height.Value = 300;
        Check(await PressDialogButton(_window, dialog, "PrimaryButton"), "「決定」で画面が閉じる");
        await WaitUntil(() => _window.TestCrop.Width == 400);
        CheckCrop(new CropBox(600, 350, 400, 300), "決定すると、前の範囲の真ん中に 400×300 の範囲を置く");
        Check(Named<TextBlock>("CropSizeText").Text == "400 × 300", $"大きさの表示が「400 × 300」（{Named<TextBlock>("CropSizeText").Text}）");

        await PickCropMenu("サイズ指定");
        if (await WaitDialog(_window) is not { } again)
        {
            Check(false, "もう一度「サイズ指定」で画面が開く");
            return;
        }
        var boxes2 = ((Panel)again.Content).Children.OfType<NumberBox>().ToList();
        boxes2[0].Value = 200;
        boxes2[1].Value = 200;
        Check(await PressDialogButton(_window, again, "CloseButton"), "「キャンセル」で画面が閉じる");
        CheckCrop(new CropBox(600, 350, 400, 300), "キャンセルすると範囲は変わらない");
    }

    /// <summary>右下の保存・コピーのボタンの台と、大きさの表示の、中身が真ん中にあるか（範囲は 400×300 の状態で測る）。</summary>
    private async Task CropPanelCentering()
    {
        var panel = Named<Border>("CropActions");
        // 台は半透明なので、白いアイコンだけを数える。角の丸み（8）の外を数えないよう、縁から 3 画素は数えない
        await CheckCentered("トリミング：ボタンの台", panel, threshold: 80);
        foreach (var name in new[] { "CropSaveAsButton", "CropSaveButton", "CropCopyButton" })
        {
            var button = Named<Button>(name);
            await CheckCentered($"トリミング：{Microsoft.UI.Xaml.Automation.AutomationProperties.GetName(button)}", button, inset: 1);
        }
        // 大きさの表示は「400 × 300」（コンマが下に出る字を含まない）の状態で測る
        await CheckCentered("トリミング：大きさの表示", Named<Border>("CropSizeBadge"), threshold: 100);
    }

    /// <summary>名前を付けて保存：選んだ場所に、選んだ形式で、範囲だけを保存する（保存の画面は出さず、決めた場所に保存する）。</summary>
    private async Task SaveAsChecks(string blocks)
    {
        // 範囲は 400×300（600, 350 から）
        var png = Path.Combine(_folder, "トリミング_保存.png");
        if (File.Exists(png)) File.Delete(png);
        _window.SetSelfTestSavePath(png);
        Press(Named<Button>("CropSaveAsButton"));
        Check(await WaitUntil(() => !_window.TestIsCropping && File.Exists(png), 20000), "「名前を付けて保存」で保存して、トリミングが終わる");
        if (File.Exists(png))
        {
            var p = await TestPictures.ReadAsync(png);
            Check(p.Width == 400 && p.Height == 300, $"保存した PNG が 400×300（{p.Width}×{p.Height}）");
            Check(p.IsNear(0, 0, 0, 255, 0) && p.IsNear(399, 299, 0, 255, 255),
                $"保存した PNG の左上が緑・右下が水色（画像の 600,350 と 999,649 の色。{p.Describe(0, 0)}・{p.Describe(p.Width - 1, p.Height - 1)}）");
        }

        // JPEG でも保存できる
        if (!await StartCropFromMenu()) return;
        await PickCropMenu("縦長");
        var jpeg = Path.Combine(_folder, "トリミング_保存.jpg");
        if (File.Exists(jpeg)) File.Delete(jpeg);
        _window.SetSelfTestSavePath(jpeg);
        Press(Named<Button>("CropSaveAsButton"));
        Check(await WaitUntil(() => !_window.TestIsCropping && File.Exists(jpeg), 20000), "JPEG でも保存できる");
        if (File.Exists(jpeg))
        {
            var head = new byte[2];
            await using (var f = File.OpenRead(jpeg)) _ = await f.ReadAsync(head);
            var p = await TestPictures.ReadAsync(jpeg);
            Check(head[0] == 0xFF && head[1] == 0xD8 && p.Width == 558 && p.Height == 992,
                $"保存した JPEG が JPEG の形式で 558×992（{p.Width}×{p.Height}）");
            Check(p.IsNear(10, 10, 0, 255, 0, 40), $"保存した JPEG の左上が緑（{p.Describe(10, 10)}）");
        }
        var original = await TestPictures.ReadAsync(blocks);
        Check(original.Width == 1600 && original.Height == 1000, "名前を付けて保存では、元の画像は変わらない");
    }

    /// <summary>SVG はトリミングできない（メニューの「トリミング」が押せない）。</summary>
    private async Task NotCroppableChecks()
    {
        var svg = Path.Combine(_work, "vector.svg");
        await File.WriteAllTextAsync(svg, "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"400\" height=\"300\"><rect width=\"400\" height=\"300\" fill=\"#3366cc\"/></svg>");
        await _window.OpenForTestAsync(svg);
        await WaitUntil(() => _window.TestCurrentPath == svg && _window.TestImageSize.Width > 0, 10000);
        if (await OpenContextMenuAt(ViewerCenter()) is not { } menu)
        {
            Check(false, "SVG を開いて右クリックのメニューが開く");
            return;
        }
        Check(!Named<ToggleMenuFlyoutItem>("CtxCrop").IsEnabled, "SVG を表示しているときは「トリミング」が押せない");
        menu.Menu.Hide();
        await WaitUntil(() => !menu.Menu.IsOpen, 2000);
    }

    /// <summary>上書き保存：確認の画面でキャンセルすると何もせず、「上書き」で元のファイルを切り抜いた画像にして開き直す。</summary>
    private async Task OverwriteChecks(string blocks)
    {
        var target = Path.Combine(_work, "overwrite.png");
        File.Copy(blocks, target, overwrite: true);
        if (!await OpenImage(target, 1600, 1000)) return;
        if (!await StartCropFromMenu()) return;
        await PickCropMenu("正方形");
        Check(await WaitUntil(() => Named<Button>("CropSaveButton").IsEnabled), "上書き保存のボタンが押せる");
        Press(Named<Button>("CropSaveButton"));
        if (await WaitDialog(_window) is not { } dialog)
        {
            Check(false, "「上書き保存」で確認の画面が開く");
            return;
        }
        Check(dialog.Title as string == "上書き保存" && (dialog.Content as string ?? "").Contains("overwrite.png", StringComparison.Ordinal),
            "確認の画面に題名とファイル名が出る");
        await Shot(_window, "トリミング_上書きの確認");
        if (DialogButton(dialog, "PrimaryButton") is { } ok) await CheckCentered("上書きの確認：上書き", ok);
        if (DialogButton(dialog, "CloseButton") is { } close) await CheckCentered("上書きの確認：キャンセル", close);
        Check(await PressDialogButton(_window, dialog, "CloseButton"), "「キャンセル」で確認の画面が閉じる");
        var kept = await TestPictures.ReadAsync(target);
        Check(_window.TestIsCropping && kept.Width == 1600, "キャンセルすると上書きせず、トリミングを続ける");

        Press(Named<Button>("CropSaveButton"));
        if (await WaitDialog(_window) is not { } confirm)
        {
            Check(false, "もう一度「上書き保存」で確認の画面が開く");
            return;
        }
        Check(await PressDialogButton(_window, confirm, "PrimaryButton"), "「上書き」で確認の画面が閉じる");
        Check(await WaitUntil(() => !_window.TestIsCropping && _window.TestImageSize == (1000, 1000), 20000),
            $"上書きしてトリミングが終わり、切り抜いた画像を開き直す（{_window.TestImageSize.Width}×{_window.TestImageSize.Height}）");
        var saved = await TestPictures.ReadAsync(target);
        Check(saved.Width == 1000 && saved.Height == 1000 && saved.IsNear(0, 0, 255, 0, 0) && saved.IsNear(999, 999, 255, 0, 255),
            $"ファイルが 1000×1000 になり、左上が赤・右下が赤紫（{saved.Width}×{saved.Height}、{saved.Describe(0, 0)}・{saved.Describe(saved.Width - 1, saved.Height - 1)}）");

        // メニューの「キャンセル」でやめると、右クリックはふだんのメニューに戻る
        if (!await StartCropFromMenu()) return;
        await PickCropMenu("キャンセル");
        Check(!_window.TestIsCropping && Named<FrameworkElement>("CropLayer").Visibility == Visibility.Collapsed, "「キャンセル」でトリミングをやめる");
        if (await OpenContextMenuAt(ViewerCenter()) is { } back)
        {
            Check(back.Menu == Named<MenuFlyout>("ViewerContextMenu"), "やめた後の右クリックはふだんのメニュー");
            back.Menu.Hide();
            await WaitUntil(() => !back.Menu.IsOpen, 2000);
        }
    }

    // ---- 道具 ----

    private async Task<bool> OpenImage(string path, int width, int height)
    {
        await _window.OpenForTestAsync(path);
        var ok = await WaitUntil(() => _window.TestCurrentPath == path && _window.TestCanCrop && _window.TestImageSize == (width, height), 15000);
        Check(ok, $"{Path.GetFileName(path)} を開く（{width}×{height}）");
        await Settle(300);
        return ok;
    }

    private async Task<bool> StartCropFromMenu()
    {
        var ok = await PickContextMenu(ViewerCenter(), "トリミング") && await WaitUntil(() => _window.TestIsCropping);
        Check(ok, "右クリックのメニューの「トリミング」で始める");
        return ok;
    }

    private async Task PickCropMenu(string text)
    {
        if (!await PickContextMenu(ViewerCenter(), text)) Check(false, $"編集用のメニューの「{text}」を押す");
        await Settle(150);
    }

    /// <summary>画像の (x1, y1) から (x2, y2) まで、左ボタンでドラッグしたのと同じ処理をする。</summary>
    private async Task Drag(double x1, double y1, double x2, double y2, bool shift = false)
    {
        if (!_window.TestCropPress(_window.TestImageToLayer(x1, y1)))
        {
            Check(false, $"({x1}, {y1}) でドラッグを始める");
            return;
        }
        const int steps = 5;
        for (var i = 1; i <= steps; i++)
        {
            var t = i / (double)steps;
            _window.TestCropMove(_window.TestImageToLayer(x1 + (x2 - x1) * t, y1 + (y2 - y1) * t), shift);
            await Task.Delay(20);
        }
        _window.TestCropRelease();
        await Settle(100);
    }

    /// <summary>今の範囲が expected か（tolerance は各値に許す差、画素）。</summary>
    private void CheckCrop(CropBox expected, string what, int tolerance = 0)
    {
        var c = _window.TestCrop;
        var ok = Math.Abs(c.X - expected.X) <= tolerance && Math.Abs(c.Y - expected.Y) <= tolerance
            && Math.Abs(c.Width - expected.Width) <= tolerance && Math.Abs(c.Height - expected.Height) <= tolerance;
        Check(ok, $"{what}（{Describe(c)}{(ok ? "" : $"。期待は {Describe(expected)}")}）");
    }

    private static string Describe(CropBox c) => $"{c.X},{c.Y} から {c.Width}×{c.Height}";
}
