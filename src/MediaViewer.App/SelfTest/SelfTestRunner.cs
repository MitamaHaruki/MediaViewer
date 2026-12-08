using System.Text;
using MediaViewer.Core.Diagnostics;
using MediaViewer.Core.Settings;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media;
using Windows.Foundation;
using Windows.Graphics;

namespace MediaViewer.App.SelfTest;

/// <summary>
/// 自己試験（<c>MediaViewer.exe --self-test 出力先</c>、仕様決定事項 D29）。
/// 本物の窓の上で、利用者の操作と同じ手順を順に行い、結果（self-test.txt）と画面写真を出力先に残す。
/// マウス・キーの擬似入力は使わない。メニュー・ボタンは UI オートメーションと同じ道（部品の自動操作の入口）で押し、
/// ドラッグは、ふだんのドラッグと同じ処理に位置を直接渡す。窓は前面に出さない（利用者の作業の邪魔をしない）。
/// 利用者の設定・更新のフォルダ・クリップボードには触れない（設定は出力先の中に作る）。
/// </summary>
internal sealed partial class SelfTestRunner
{
    private readonly MainWindow _window;
    private readonly string _folder;
    private readonly string _work;
    private readonly List<string> _log = [];
    private int _failures;
    private int _shots;

    private SelfTestRunner(MainWindow window, string folder)
    {
        _window = window;
        _folder = folder;
        _work = Path.Combine(folder, "work");
    }

    /// <summary>試験のまとまり（名前は --only で選ぶときに使う。上から順に行う）。</summary>
    private IReadOnlyList<(string Name, string Title, Func<Task> Run)> Groups =>
    [
        ("crop", "トリミング", CropChecks),
        ("convert", "変換", ConvertChecks),
        ("session", "セッション", SessionChecks),
    ];

    /// <summary>自己試験を行い、不合格がなければ 0、あれば 1 を返す。</summary>
    public static async Task<int> RunAsync(SelfTestOptions options)
    {
        Directory.CreateDirectory(options.Folder);
        MainWindow.SelfTestMode = true;
        var store = new SettingsStore(Path.Combine(options.Folder, "settings.json"));
        var window = new MainWindow(store, new AppSettings { IsMuted = true });
        PlaceWindow(window.AppWindow, options.Monitor);
        window.AppWindow.Show(activateWindow: false);

        var runner = new SelfTestRunner(window, options.Folder);
        AppLog.Info($"自己試験を始めます：{options.Folder}");
        try
        {
            await runner.RunGroupsAsync(options.Only);
        }
        catch (Exception ex)
        {
            runner.Check(false, $"途中で止まりました（{ex.GetType().Name}：{ex.Message}）");
            AppLog.Error("自己試験が途中で止まりました", ex);
        }
        runner.Save();
        AppLog.Info($"自己試験が終わりました：不合格 {runner._failures} 件");
        return runner._failures == 0 ? 0 : 1;
    }

    private async Task RunGroupsAsync(IReadOnlyList<string> only)
    {
        if (Directory.Exists(_work)) Directory.Delete(_work, recursive: true);
        Directory.CreateDirectory(_work);
        var ready = await WaitUntil(() => _window.Content is FrameworkElement { IsLoaded: true, ActualWidth: > 0 }, 15000);
        Check(ready, "画面ができた");
        if (!ready) return;
        var (position, size) = (_window.AppWindow.Position, _window.AppWindow.Size);
        Note($"窓の場所 {position.X},{position.Y}・大きさ {size.Width}×{size.Height}、画面の拡大率 {_window.Content.XamlRoot.RasterizationScale * 100:0}%");

        var unknown = only.Where(n => Groups.All(g => g.Name != n)).ToList();
        if (unknown.Count > 0) Check(false, $"--only の名前がある（{string.Join("・", unknown)}。名前は {string.Join("・", Groups.Select(g => g.Name))}）");
        foreach (var (name, title, run) in Groups)
        {
            if (only.Count > 0 && !only.Contains(name)) continue;
            _log.Add("");
            _log.Add($"■ {title}（{name}）");
            await run();
        }
    }

    // ---- 記録 ----

    private void Check(bool ok, string what)
    {
        _log.Add($"{(ok ? "  合格" : "不合格")}  {what}");
        if (!ok) _failures++;
    }

    private void Note(string text) => _log.Add($"        {text}");

    private void Save() =>
        File.WriteAllLines(Path.Combine(_folder, "self-test.txt"), _log.Append("").Append($"不合格 {_failures} 件"), new UTF8Encoding(false));

    /// <summary>窓の写真を出力先に保存する（番号_名前.png）。</summary>
    private async Task Shot(Window window, string name)
    {
        await Settle();
        var hwnd = Microsoft.UI.Win32Interop.GetWindowFromWindowId(window.AppWindow.Id);
        if (TestPictures.CaptureWindow(hwnd) is not { } picture)
        {
            Note($"画面の写真を撮れませんでした：{name}");
            return;
        }
        var path = Path.Combine(_folder, $"{++_shots:00}_{name}.png");
        await TestPictures.SavePngAsync(path, picture.Bgra, picture.Width, picture.Height);
    }

    // ---- 待つ ----

    /// <summary>条件が満たされるまで待つ（満たされたら true、時間切れなら false）。</summary>
    private static async Task<bool> WaitUntil(Func<bool> condition, int timeoutMs = 5000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline) return false;
            await Task.Delay(50);
        }
        return true;
    }

    /// <summary>画面の配置・描画が落ち着くまで少し待つ。</summary>
    private static Task Settle(int milliseconds = 200) => Task.Delay(milliseconds);

    // ---- 部品を探す・押す ----

    private static T Named<T>(Window window, string name) where T : class =>
        ((FrameworkElement)window.Content).FindName(name) as T ?? throw new InvalidOperationException($"部品「{name}」が見つかりません。");

    private T Named<T>(string name) where T : class => Named<T>(_window, name);

    /// <summary>部品の木から、条件に合う最初の部品を探す（幅優先）。</summary>
    private static T? Find<T>(DependencyObject root, Func<T, bool>? match = null) where T : DependencyObject
    {
        var queue = new Queue<DependencyObject>();
        queue.Enqueue(root);
        while (queue.Count > 0)
        {
            var e = queue.Dequeue();
            if (e is T t && (match?.Invoke(t) ?? true)) return t;
            var count = VisualTreeHelper.GetChildrenCount(e);
            for (var i = 0; i < count; i++) queue.Enqueue(VisualTreeHelper.GetChild(e, i));
        }
        return null;
    }

    private static T? FindByName<T>(DependencyObject root, string name) where T : FrameworkElement => Find<T>(root, e => e.Name == name);

    /// <summary>
    /// 部品を押す。UI オートメーション（画面を読み上げる道具や自動操作の道具が使う入口）と同じ道で押すので、
    /// マウスの擬似入力と違って、ほかのアプリに入力が届くことはない。押せない状態なら例外になる。
    /// </summary>
    private static void Press(UIElement element)
    {
        var peer = FrameworkElementAutomationPeer.FromElement(element) ?? FrameworkElementAutomationPeer.CreatePeerForElement(element);
        if (peer?.GetPattern(PatternInterface.Invoke) is IInvokeProvider invoke)
        {
            invoke.Invoke();
            return;
        }
        if (peer?.GetPattern(PatternInterface.Toggle) is IToggleProvider toggle)
        {
            toggle.Toggle();
            return;
        }
        throw new InvalidOperationException($"押せない部品です：{element.GetType().Name}");
    }

    // ---- 右クリックのメニュー ----

    /// <summary>
    /// ウィンドウの中の位置 p で右クリックしたときに開くメニューを開く。右クリックと同じ決まりで、
    /// その位置のいちばん上の部品から親へたどり、最初にメニューを持つ部品のメニューを、その位置に開く。
    /// </summary>
    private async Task<(UIElement Owner, MenuFlyout Menu)?> OpenContextMenuAt(Point p)
    {
        var root = (UIElement)_window.Content;
        var top = VisualTreeHelper.FindElementsInHostCoordinates(p, root).FirstOrDefault();
        for (DependencyObject? e = top; e is not null; e = VisualTreeHelper.GetParent(e))
        {
            if (e is UIElement { ContextFlyout: MenuFlyout menu } owner)
            {
                var local = root.TransformToVisual(owner).TransformPoint(p);
                menu.ShowAt(owner, new FlyoutShowOptions { Position = local, ShowMode = FlyoutShowMode.Standard });
                await WaitUntil(() => menu.IsOpen, 3000);
                await Settle(300);
                return (owner, menu);
            }
        }
        return null;
    }

    /// <summary>メニューを開いて、文字が text の項目を押す（開けなければ・項目がなければ false）。</summary>
    private async Task<bool> PickContextMenu(Point p, string text)
    {
        if (await OpenContextMenuAt(p) is not { } opened) return false;
        var item = VisibleItems(opened.Menu).FirstOrDefault(i => i.Text == text);
        if (item is null || !item.IsEnabled)
        {
            opened.Menu.Hide();
            await WaitUntil(() => !opened.Menu.IsOpen, 2000);
            return false;
        }
        Press(item);
        await WaitUntil(() => !opened.Menu.IsOpen, 2000);
        await Settle();
        return true;
    }

    private static IEnumerable<MenuFlyoutItem> VisibleItems(MenuFlyout menu) =>
        menu.Items.OfType<MenuFlyoutItem>().Where(i => i.Visibility == Visibility.Visible);

    /// <summary>ビューワーの真ん中（ウィンドウの中の座標）。</summary>
    private Point ViewerCenter()
    {
        var panel = Named<FrameworkElement>("RenderPanel");
        return panel.TransformToVisual(null).TransformPoint(new Point(panel.ActualWidth / 2, panel.ActualHeight / 2));
    }

    // ---- 確認の画面（ContentDialog） ----

    private static ContentDialog? OpenDialog(Window window)
    {
        if (window.Content.XamlRoot is not { } root) return null;
        foreach (var popup in VisualTreeHelper.GetOpenPopupsForXamlRoot(root))
        {
            if (popup.Child is ContentDialog dialog) return dialog;
            if (popup.Child is not null && Find<ContentDialog>(popup.Child) is { } inner) return inner;
        }
        return null;
    }

    /// <summary>確認の画面が開くのを待つ（開いて、ボタンが並ぶまで）。</summary>
    private static async Task<ContentDialog?> WaitDialog(Window window, int timeoutMs = 5000)
    {
        ContentDialog? dialog = null;
        if (!await WaitUntil(() => (dialog = OpenDialog(window)) is not null, timeoutMs)) return null;
        await WaitUntil(() => FindByName<Button>(dialog!, "PrimaryButton") is { ActualWidth: > 0 }, 3000);
        await Settle(500); // 開く動きが終わるのを待つ
        return dialog;
    }

    private static Button? DialogButton(ContentDialog dialog, string part) => FindByName<Button>(dialog, part);

    /// <summary>確認の画面のボタン（PrimaryButton・CloseButton）を押し、画面が閉じるのを待つ。</summary>
    private async Task<bool> PressDialogButton(Window window, ContentDialog dialog, string part)
    {
        if (DialogButton(dialog, part) is not { } button) return false;
        Press(button);
        var closed = await WaitUntil(() => OpenDialog(window) is null, 5000);
        await Settle();
        return closed;
    }

    // ---- 窓の場所 ----

    /// <summary>試験の窓を、指定の画面の作業領域の真ん中に置く（利用者が作業している画面を避けるため）。</summary>
    private static void PlaceWindow(AppWindow window, string? monitor)
    {
        if (monitor is null) return;
        var areas = DisplayArea.FindAll();
        DisplayArea? chosen = null;
        var best = double.MinValue;
        for (var i = 0; i < areas.Count; i++)
        {
            var area = areas[i];
            var score = monitor == "primary" ? (area.DisplayId.Value == DisplayArea.Primary.DisplayId.Value ? 1 : 0) : Score(area.WorkArea, monitor);
            if (score > best)
            {
                best = score;
                chosen = area;
            }
        }
        if (chosen is null) return;
        var wa = chosen.WorkArea;
        var width = Math.Min(1600, wa.Width - 80);
        var height = Math.Min(920, wa.Height - 80);
        window.MoveAndResize(new RectInt32(wa.X + (wa.Width - width) / 2, wa.Y + (wa.Height - height) / 2, width, height));
    }

    /// <summary>2 つの窓が同じ画面に出ているか。</summary>
    private static bool SameDisplay(Window a, Window b) =>
        DisplayArea.GetFromWindowId(a.AppWindow.Id, DisplayAreaFallback.Nearest).DisplayId.Value
        == DisplayArea.GetFromWindowId(b.AppWindow.Id, DisplayAreaFallback.Nearest).DisplayId.Value;

    private static double Score(RectInt32 r, string monitor)
    {
        var cx = r.X + r.Width / 2.0;
        var cy = r.Y + r.Height / 2.0;
        return monitor switch
        {
            "top-right" => cx - cy,
            "top-left" => -cx - cy,
            "bottom-right" => cx + cy,
            "bottom-left" => -cx + cy,
            _ => 0,
        };
    }

    // ---- 試験用の画像 ----

    private static readonly (byte R, byte G, byte B)[] BlockColors =
    [
        (255, 0, 0), (0, 255, 0), (0, 0, 255), (255, 255, 0),     // 上の段：赤・緑・青・黄
        (0, 0, 0), (255, 255, 255), (0, 255, 255), (255, 0, 255), // 下の段：黒・白・水色・赤紫
    ];

    /// <summary>1600×1000 の、4×2 マス（1 マス 400×500）の色の画像を作る。</summary>
    private static async Task CreateBlocksAsync(string path)
    {
        const int width = 1600, height = 1000;
        var pixels = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var (r, g, b) = BlockColorAt(x, y);
                var i = (y * width + x) * 4;
                pixels[i] = b;
                pixels[i + 1] = g;
                pixels[i + 2] = r;
                pixels[i + 3] = 255;
            }
        }
        await TestPictures.SavePngAsync(path, pixels, width, height);
    }

    /// <summary>色の画像の (x, y) の色（RGB）。</summary>
    private static (byte R, byte G, byte B) BlockColorAt(int x, int y) => BlockColors[(y / 500) * 4 + x / 400];
}
