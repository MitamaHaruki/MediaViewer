using System.Net;
using System.Runtime.InteropServices.WindowsRuntime;
using MediaViewer.App.Session;
using MediaViewer.App.Sidebar;
using MediaViewer.Core.Session;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;

namespace MediaViewer.App.SelfTest;

/// <summary>
/// セッションの試験（仕様決定事項 D30・D31）。試験の窓をホストにしたときとゲストにしたときの両方を、
/// 相手役を試験の中で動かして確かめる（相手役は同じ通信の部品を使い、同じ PC の中＝ループバックでつなぐ）。
/// メニュー・接続の画面の並び・パスワードの自動生成・誤りの知らせ・QR コード（画面に出たものを読み取る）・
/// 接続後のメニューとスライドショーとサイドバー・1 つずつの送受信・切断の知らせを見る。保存の画面は出さず、決めたフォルダに保存する。
/// カメラは、利用者の PC のカメラを勝手に点けないよう、選択欄に並ぶカメラとボタンの有無・並びだけを見る。
/// </summary>
internal sealed partial class SelfTestRunner
{
    private static readonly TimeSpan SessionWait = TimeSpan.FromSeconds(20);

    private async Task SessionChecks()
    {
        // 送るファイルを並べたフォルダ（画像 3 枚）を用意して、1 枚目を開く
        var folder = Path.Combine(_work, "session");
        Directory.CreateDirectory(folder);
        var files = new[] { "a.png", "b.png", "c.png" }.Select(n => Path.Combine(folder, n)).ToArray();
        foreach (var f in files) await CreateBlocksAsync(f);
        if (!await OpenImage(files[0], 1600, 1000)) return;
        var receiveFolder = Path.Combine(_work, "session-received");
        Directory.CreateDirectory(receiveFolder);
        _window.SetSelfTestReceiveFolder(receiveFolder);

        CheckSessionMenu();
        CheckSessionMenuState(connected: false, "接続する前");
        await HostSessionChecks(files, receiveFolder);
        await GuestSessionChecks(files);
    }

    // ---- メニュー ----

    private void CheckSessionMenu()
    {
        var bar = Named<MenuBar>("AppMenuBar");
        var titles = bar.Items.Select(i => i.Title).ToList();
        Check(titles.IndexOf("セッション") >= 1 && titles.IndexOf("セッション") == titles.IndexOf("ファイル") + 1,
            $"「セッション」メニューが「ファイル」の隣にある（{string.Join("・", titles)}）");
        var texts = bar.Items.FirstOrDefault(i => i.Title == "セッション")?.Items.OfType<MenuFlyoutItem>().Select(i => i.Text).ToList() ?? [];
        Check(texts.SequenceEqual(["セッションに接続", "セッションを切断", "選択中のファイルを送信する"]),
            $"セッションメニューの項目（{string.Join("・", texts)}）");
    }

    private void CheckSessionMenuState(bool connected, string when)
    {
        var (connect, disconnect, send) = (Named<MenuFlyoutItem>("MenuSessionConnect"), Named<MenuFlyoutItem>("MenuSessionDisconnect"), Named<MenuFlyoutItem>("MenuSessionSend"));
        Check(connect.IsEnabled == !connected && disconnect.IsEnabled == connected && send.IsEnabled == connected,
            $"{when}：「セッションに接続」が{(connected ? "無効" : "有効")}、「切断」「送信」が{(connected ? "有効" : "無効")}"
            + $"（接続 {connect.IsEnabled}・切断 {disconnect.IsEnabled}・送信 {send.IsEnabled}）");
        var autoPlay = Named<ToggleButton>("AutoPlayButton");
        var menuAutoPlay = Named<ToggleMenuFlyoutItem>("MenuAutoPlay");
        Check(autoPlay.IsEnabled == !connected && menuAutoPlay.IsEnabled == !connected,
            $"{when}：スライドショーが{(connected ? "使えない" : "使える")}（ボタン {autoPlay.IsEnabled}・メニュー {menuAutoPlay.IsEnabled}）");
        var mode = Named<ListView>("SidebarList").SelectionMode;
        var expected = connected ? ListViewSelectionMode.Extended : ListViewSelectionMode.Single;
        Check(mode == expected && Named<GridView>("SidebarGrid").SelectionMode == expected,
            $"{when}：サイドバーで{(connected ? "複数" : "1 つだけ")}選べる（{mode}）");
    }

    /// <summary>
    /// メニューを開いて「セッションに接続」を押し、接続の画面が出るのを待つ
    /// （開いたメニューは窓とは別の画面として描かれ、窓の写真には写らないので、写真は撮らない）。
    /// </summary>
    private async Task<SessionConnectDialog?> OpenSessionDialog()
    {
        var menu = Named<MenuBar>("AppMenuBar").Items.First(i => i.Title == "セッション");
        var peer = FrameworkElementAutomationPeer.FromElement(menu) ?? FrameworkElementAutomationPeer.CreatePeerForElement(menu);
        if (peer?.GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider expand)
        {
            expand.Expand();
            await Settle(500);
        }
        Press(Named<MenuFlyoutItem>("MenuSessionConnect"));
        var opened = await WaitUntil(() => _window.TestSessionDialog is { IsLoaded: true } d && OpenDialog(_window) == d, 5000);
        Check(opened, "「セッションに接続」でセッション接続の画面が開く");
        if (peer?.GetPattern(PatternInterface.ExpandCollapse) is IExpandCollapseProvider { ExpandCollapseState: ExpandCollapseState.Expanded } stillOpen) stillOpen.Collapse();
        await Settle(600); // 開く動きが終わるのを待つ
        return opened ? _window.TestSessionDialog : null;
    }

    private static T Part<T>(SessionConnectDialog dialog, string name) where T : class =>
        dialog.FindName(name) as T ?? throw new InvalidOperationException($"部品「{name}」が見つかりません。");

    private static string Status(SessionConnectDialog dialog) => Part<TextBlock>(dialog, "StatusText").Text;

    private static void Select(RadioButton radio)
    {
        var peer = FrameworkElementAutomationPeer.FromElement(radio) ?? FrameworkElementAutomationPeer.CreatePeerForElement(radio);
        if (peer?.GetPattern(PatternInterface.SelectionItem) is not ISelectionItemProvider item)
            throw new InvalidOperationException("選べない部品です。");
        item.Select();
    }

    private static Rect BoundsIn(FrameworkElement element, UIElement root)
    {
        var p = element.TransformToVisual(root).TransformPoint(new Point(0, 0));
        return new Rect(p.X, p.Y, element.ActualWidth, element.ActualHeight);
    }

    /// <summary>a が b の右に、同じ高さで並んでいるか。</summary>
    private static bool RightOf(Rect a, Rect b) =>
        a.Left >= b.Right - 0.5 && Math.Abs(a.Top + a.Height / 2 - (b.Top + b.Height / 2)) <= 3;

    private static bool Below(Rect a, Rect b) => a.Top >= b.Bottom - 0.5;

    private static string Describe(Rect r) => $"{r.X:0},{r.Y:0} {r.Width:0}×{r.Height:0}";

    // ---- 試験の窓がホスト ----

    private async Task HostSessionChecks(string[] files, string receiveFolder)
    {
        if (await OpenSessionDialog() is not { } dialog) return;
        var host = Part<RadioButton>(dialog, "HostRadio");
        var guest = Part<RadioButton>(dialog, "GuestRadio");
        Check(host.IsChecked == true && guest.IsChecked != true, "初めは「ホスト」が選ばれている");
        var hostPanel = Part<FrameworkElement>(dialog, "HostPanel");
        var guestPanel = Part<FrameworkElement>(dialog, "GuestPanel");
        Check(hostPanel.Visibility == Visibility.Visible && guestPanel.Visibility == Visibility.Collapsed, "ホストの入力だけが出ている");
        var root = (UIElement)dialog.Content;
        var radios = (BoundsIn(host, root), BoundsIn(guest, root));
        Check(RightOf(radios.Item2, radios.Item1), $"「ホスト」「ゲスト」が横に並ぶ（{Describe(radios.Item1)}・{Describe(radios.Item2)}）");
        var password = Part<PasswordBox>(dialog, "HostPasswordBox");
        var generate = Part<Button>(dialog, "GeneratePasswordButton");
        var setButton = Part<Button>(dialog, "SetButton");
        var qrButton = Part<Button>(dialog, "QrButton");
        var (pr, gr, sr, qr) = (BoundsIn(password, root), BoundsIn(generate, root), BoundsIn(setButton, root), BoundsIn(qrButton, root));
        Check(Below(pr, radios.Item1), "パスワードは「ホスト」「ゲスト」の下");
        Check(RightOf(gr, pr) && Math.Abs(gr.Height - pr.Height) <= 1,
            $"パスワードの横に、同じ高さの「パスワード自動生成」（{Describe(pr)}・{Describe(gr)}）");
        Check(Below(sr, pr) && Below(qr, gr) && RightOf(qr, sr),
            $"パスワードの下に「設定」、その横に「QR作成」（{Describe(sr)}・{Describe(qr)}）");
        Check(Math.Abs(sr.Left - pr.Left) <= 1 && Math.Abs(qr.Right - gr.Right) <= 1 && Math.Abs(sr.Width - qr.Width) <= 1,
            "「設定」「QR作成」は同じ幅で、左右の端がパスワードの行とそろう");
        Check(generate.Content as string == "パスワード自動生成" && setButton.Content as string == "設定" && qrButton.Content as string == "QR作成",
            "ボタンの文字が「パスワード自動生成」「設定」「QR作成」");
        await Shot(_window, "セッション接続_ホスト");
        await CheckCentered("セッション接続：パスワード自動生成", generate);
        await CheckCentered("セッション接続：設定", setButton);
        await CheckCentered("セッション接続：QR作成", qrButton);

        // パスワードが短いと始めない
        password.Password = "abc";
        Press(setButton);
        Check(await WaitUntil(() => Status(dialog).Contains("4 文字以上"), 3000), $"短いパスワードでは受付を始めない（{Status(dialog)}）");

        // パスワード自動生成：見間違えにくい文字で 8 文字を作り、ゲストに伝えられるよう文字を見せる。押すたびに変わる
        Press(generate);
        Check(await WaitUntil(() => password.Password.Length == SessionPassword.Length, 3000)
            && password.Password.All(SessionPassword.Characters.Contains), $"「パスワード自動生成」で 8 文字のパスワードを作る（{password.Password}）");
        var generated = password.Password;
        Check(password.PasswordRevealMode == PasswordRevealMode.Visible, "作ったパスワードは文字が見える");
        Check(Status(dialog).StartsWith("パスワードを作りました"), $"作ったことを知らせる（{Status(dialog)}）");
        await Shot(_window, "セッション接続_パスワード自動生成");
        Press(generate);
        Check(await WaitUntil(() => password.Password != generated && password.Password.Length == SessionPassword.Length, 3000),
            "もう一度押すと、別のパスワードを作る");
        Press(setButton);
        Check(await WaitUntil(() => Status(dialog).StartsWith("接続を待っています"), 5000), $"「設定」で接続を待ち始める（{Status(dialog)}）");
        Check(Status(dialog).Contains("127.0.0.1"), "この PC の IP アドレスを示す（試験ではループバック）");

        // 作ったパスワードを書き換えると、ふだんどおり文字を隠す。「設定」でそのパスワードに変える
        password.Password = "pass1234";
        Check(await WaitUntil(() => password.PasswordRevealMode == PasswordRevealMode.Peek, 3000), "パスワードを書き換えると、文字を隠す");
        Press(setButton);
        // 状態の文は前と同じなので、変え終えてボタンがまた押せるようになるのを待つ
        await Settle(200);
        Check(await WaitUntil(() => setButton.IsEnabled && qrButton.IsEnabled && generate.IsEnabled && Status(dialog).StartsWith("接続を待っています"), 5000),
            $"待っている間も「設定」でパスワードを変えられる（{Status(dialog)}）");

        // QR作成：パスワードの下に QR コードが出て、押すたびに作り直す
        Press(qrButton);
        var qrFrame = Part<FrameworkElement>(dialog, "QrFrame");
        Check(await WaitUntil(() => dialog.TestQrText is not null && qrFrame.Visibility == Visibility.Visible, 5000), "「QR作成」で QR コードが出る");
        var first = dialog.TestQrText;
        await Settle(300);
        var qrBounds = BoundsIn(qrFrame, root);
        Check(Below(qrBounds, sr) && Below(qrBounds, qr), $"QR コードは「設定」「QR作成」の下（{Describe(qrBounds)}）");
        var shown = await ReadShownQr(Part<Image>(dialog, "QrImage"));
        Check(shown is not null && shown == first, $"画面の QR コードを読み取ると、接続の中身になる（{shown}）");
        var parsed = SessionInvite.TryParse(first, out var oldInvite);
        Check(parsed && oldInvite.Addresses.SequenceEqual([IPAddress.Loopback]),
            "QR コードには、この PC のアドレス（試験ではループバック）とポートと接続コードが入っている");
        if (!parsed) return;
        await Shot(_window, "セッション接続_QRコード");
        Press(qrButton);
        Check(await WaitUntil(() => dialog.TestQrText is { } t && t != first, 5000), "もう一度「QR作成」を押すと、QR コードを作り直す");
        if (!SessionInvite.TryParse(dialog.TestQrText, out var invite)) return;
        Check(invite.Code != oldInvite.Code && invite.Port == oldInvite.Port, "作り直すと接続コードが変わる（ポートは同じ）");
        var endpoint = new IPEndPoint(IPAddress.Loopback, invite.Port);

        // 相手役（ゲスト）から：古い QR コード・違うパスワードでは断られ、新しい QR コードでつながる
        Check(await ConnectError(endpoint, SessionSecretKind.InviteCode, oldInvite.Code) == SessionConnectError.WrongSecret, "作り直す前の QR コードでは接続できない");
        Check(await ConnectError(endpoint, SessionSecretKind.Password, "wrong-pass") == SessionConnectError.WrongSecret, "違うパスワードでは接続できない");
        Check(_window.TestSessionDialog is not null && !_window.IsSessionConnected, "断った後も、接続の画面のまま待ち続ける");
        SessionConnection peer;
        try
        {
            peer = await SessionClient.ConnectAsync(endpoint, SessionSecretKind.InviteCode, invite.Code, CancellationToken.None).WaitAsync(SessionWait);
        }
        catch (Exception ex)
        {
            Check(false, $"QR コードの中身でゲストとして接続する（{ex.Message}）");
            return;
        }
        await using var _ = peer;
        Check(await WaitUntil(() => _window.IsSessionConnected && _window.TestSessionDialog is null && OpenDialog(_window) is null, 5000),
            "QR コードの中身でゲストがつながると、接続の画面が閉じる");
        if (!_window.IsSessionConnected) return;
        Check(_window.TestSession?.Role == SessionRole.Host, "試験の窓はホストとしてつながっている");
        await Settle(300);
        CheckSessionMenuState(connected: true, "ホストでつながった後");
        Check(Named<FrameworkElement>("Sidebar").Visibility == Visibility.Visible, "つながるとサイドバーを開く（送るファイルを選べる）");
        await Shot(_window, "セッション_ホストで接続中");

        // ゲストからホスト（試験の窓）へ：保存の画面の代わりに決めたフォルダへ保存する
        var received = new List<IncomingFile>();
        var firstGate = new TaskCompletionSource<FileTransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var guestIn = Path.Combine(_work, "session-guest-in");
        Directory.CreateDirectory(guestIn);
        peer.FileReceived = async file =>
        {
            int count;
            lock (received)
            {
                received.Add(file);
                count = received.Count;
            }
            File.Copy(file.TempPath, Path.Combine(guestIn, file.Name), overwrite: true);
            return count == 1 ? await firstGate.Task : FileTransferResult.Saved;
        };
        peer.Start();

        var fromGuest = Path.Combine(_work, "from-guest.png");
        await CreateBlocksAsync(fromGuest);
        var result = await peer.SendFileAsync(fromGuest, 1, 1).WaitAsync(SessionWait);
        var saved = Path.Combine(receiveFolder, "from-guest.png");
        Check(result == FileTransferResult.Saved && File.Exists(saved) && File.ReadAllBytes(saved).SequenceEqual(File.ReadAllBytes(fromGuest)),
            $"ゲストから届いたファイルを保存する（{result}）");
        Check(MessageText().Contains("保存しました"), $"保存したことを知らせる（{MessageText()}）");

        var memo = Path.Combine(_work, "memo.txt");
        await File.WriteAllTextAsync(memo, "test");
        result = await peer.SendFileAsync(memo, 1, 1).WaitAsync(SessionWait);
        Check(result == FileTransferResult.Rejected && !File.Exists(Path.Combine(receiveFolder, "memo.txt")), $"対応していない種類のファイルは受け取らない（{result}）");
        Check(await WaitUntil(() => MessageText().Contains("対応していない種類"), 3000), $"受け取らなかったことを知らせる（{MessageText()}）");

        // ホスト（試験の窓）からゲストへ：サイドバーで 2 つ選んで送ると、1 つずつ送り、相手が決めるまで次を送らない
        var list = _window.TestActiveSidebarList;
        Check(await WaitUntil(() => list.Items.Count == 3 && list.SelectedItems.Count == 1, 5000), $"サイドバーに 3 つのファイルが並び、表示中の 1 つを選んでいる（{list.Items.Count}・{list.SelectedItems.Count}）");
        var third = list.Items.OfType<SidebarItem>().FirstOrDefault(i => i.FilePath == files[2]);
        if (third is not null) list.SelectedItems.Add(third); // Ctrl を押しながら選んだのと同じ
        await Settle(300);
        Check(list.SelectedItems.Count == 2 && _window.TestCurrentPath == files[0], "Ctrl で 2 つ目を選べ、表示中のファイルは変わらない");
        await Shot(_window, "セッション_2つ選んだ");
        Press(Named<MenuFlyoutItem>("MenuSessionSend"));
        Check(await WaitUntil(() => received.Count == 1, 10000), "「選択中のファイルを送信する」で 1 つ目が届く");
        await Settle(800);
        Check(received.Count == 1 && _window.TestSessionSending, "相手が保存先を決めるまで、2 つ目は送らない");
        Check(MessageText().Contains("（1/2）") && MessageText().Contains("待っています"), $"相手が保存先を選ぶのを待っていると知らせる（{MessageText()}）");
        Check(!Named<MenuFlyoutItem>("MenuSessionSend").IsEnabled, "送っている間は「選択中のファイルを送信する」を押せない");
        firstGate.SetResult(FileTransferResult.Saved);
        Check(await WaitUntil(() => received.Count == 2 && !_window.TestSessionSending, 10000), "1 つ目を相手が保存すると、2 つ目を送る");
        Check(received.Select(r => (r.Name, r.Index, r.Count)).SequenceEqual([("a.png", 1, 2), ("c.png", 2, 2)]),
            $"選んだ順（一覧の順）に送る（{string.Join("・", received.Select(r => $"{r.Name} {r.Index}/{r.Count}"))}）");
        Check(File.ReadAllBytes(Path.Combine(guestIn, "c.png")).SequenceEqual(File.ReadAllBytes(files[2])), "送ったファイルの中身が同じ");
        Check(MessageText() == "2 件を送信しました（保存 2 件）。", $"送り終えたことを知らせる（{MessageText()}）");

        // ゲストが切断：ホストには何も出さず、接続前の状態に戻る
        await peer.CloseAsync();
        Check(await WaitUntil(() => !_window.IsSessionConnected, 5000), "ゲストが切断すると、ホストも接続前の状態に戻る");
        await Settle(800);
        Check(OpenDialog(_window) is null, "ゲストが切断しても、ホストには何も出さない");
        CheckSessionMenuState(connected: false, "ゲストが切断した後");
    }

    private static async Task<SessionConnectError?> ConnectError(IPEndPoint endpoint, SessionSecretKind kind, string secret)
    {
        try
        {
            var connection = await SessionClient.ConnectAsync(endpoint, kind, secret, CancellationToken.None).WaitAsync(SessionWait);
            await connection.CloseAsync();
            return null;
        }
        catch (SessionConnectException e)
        {
            return e.Error;
        }
    }

    private string MessageText() => Named<InfoBar>("MessageBar") is { IsOpen: true } bar ? bar.Message : "";

    /// <summary>画面に出ている QR コードの画像を描いて読み取る（出力先にも保存する）。</summary>
    private async Task<string?> ReadShownQr(Image image)
    {
        try
        {
            var bitmap = new RenderTargetBitmap();
            await bitmap.RenderAsync(image);
            var pixels = (await bitmap.GetPixelsAsync()).ToArray();
            await TestPictures.SavePngAsync(Path.Combine(_folder, "session-qr.png"), pixels, bitmap.PixelWidth, bitmap.PixelHeight);
            return SessionQrCode.Decode(pixels, bitmap.PixelWidth, bitmap.PixelHeight);
        }
        catch (Exception ex)
        {
            Note($"QR コードの画像を描けませんでした（{ex.Message}）");
            return null;
        }
    }

    // ---- 試験の窓がゲスト ----

    private async Task GuestSessionChecks(string[] files)
    {
        using var host = SessionHost.Start(IPAddress.Loopback, 0);
        await host.SetPasswordAsync("guest-pass");
        using var cancel = new CancellationTokenSource();
        var accept = host.AcceptAsync(_ => true, cancel.Token);
        try
        {
            if (await OpenSessionDialog() is not { } dialog) return;
            Select(Part<RadioButton>(dialog, "GuestRadio"));
            await Settle(300);
            var hostPanel = Part<FrameworkElement>(dialog, "HostPanel");
            var guestPanel = Part<FrameworkElement>(dialog, "GuestPanel");
            Check(guestPanel.Visibility == Visibility.Visible && hostPanel.Visibility == Visibility.Collapsed, "「ゲスト」を選ぶと、ゲストの入力だけが出る");
            var root = (UIElement)dialog.Content;
            var picker = Part<ComboBox>(dialog, "CameraPicker");
            var camera = Part<ToggleButton>(dialog, "CameraButton");
            var address = Part<TextBox>(dialog, "AddressBox");
            var password = Part<PasswordBox>(dialog, "GuestPasswordBox");
            var connect = Part<Button>(dialog, "ConnectButton");
            var cameras = await QrCameraScanner.FindCamerasAsync();
            var hasCamera = cameras.Count > 0;
            var shown = hasCamera ? Visibility.Visible : Visibility.Collapsed;
            Check(await WaitUntil(() => picker.Visibility == shown && camera.Visibility == shown, 3000),
                $"カメラがあるときだけ、カメラの選択欄とボタンを出す（この PC のカメラ {cameras.Count} 台）");
            await Settle(300);
            var (ar, wr, cr) = (BoundsIn(address, root), BoundsIn(password, root), BoundsIn(connect, root));
            if (hasCamera)
            {
                var names = cameras.Select(c => c.Name).ToList();
                Check(picker.Items.Count == cameras.Count && picker.Items.OfType<string>().SequenceEqual(names) && picker.SelectedIndex == 0,
                    $"選択欄にこの PC のカメラが並び、1 台目を選んでいる（{string.Join("・", names)}）");
                var (kr, camRect) = (BoundsIn(picker, root), BoundsIn(camera, root));
                Check(Below(ar, kr), $"カメラの選択欄は IP アドレスの上（{Describe(kr)}・{Describe(ar)}）");
                Check(RightOf(camRect, kr) && Math.Abs(camRect.Height - kr.Height) <= 1,
                    $"選択欄の横に、同じ高さのカメラのボタン（{Describe(kr)}・{Describe(camRect)}）");
                Check(Math.Abs(kr.Left - ar.Left) <= 1 && Math.Abs(camRect.Right - ar.Right) <= 1,
                    "選択欄とカメラのボタンの左右の端が、IP アドレスの欄とそろう");
            }
            Check(Below(wr, ar) && RightOf(cr, wr) && Math.Abs(cr.Right - ar.Right) <= 1,
                $"IP アドレスの下にパスワード、その横に「接続」（{Describe(ar)}・{Describe(wr)}・{Describe(cr)}）");
            Check(connect.Content as string == "接続", "ボタンの文字が「接続」");
            await Shot(_window, "セッション接続_ゲスト");
            await CheckCentered("セッション接続：接続", connect);
            if (hasCamera)
            {
                await CheckComboCentered("セッション接続：カメラの選択", picker);
                await CheckCentered("セッション接続：カメラ", camera);
            }

            // 入れ方の誤りを知らせる
            Press(connect);
            Check(await WaitUntil(() => Status(dialog).Contains("IP アドレスを正しく"), 3000), $"IP アドレスがなければ知らせる（{Status(dialog)}）");
            address.Text = "8.8.8.8";
            Press(connect);
            Check(await WaitUntil(() => Status(dialog).Contains("同じネットワークの中"), 3000), $"同じネットワークの外へは接続しない（{Status(dialog)}）");
            address.Text = $"127.0.0.1:{host.Port}";
            Press(connect);
            Check(await WaitUntil(() => Status(dialog).Contains("パスワードを入れて"), 3000), $"パスワードがなければ知らせる（{Status(dialog)}）");
            password.Password = "wrong-pass";
            Press(connect);
            Check(await WaitUntil(() => Status(dialog) == "パスワードが違います。", 10000), $"パスワードが違えば知らせる（{Status(dialog)}）");
            await Shot(_window, "セッション接続_パスワード違い");

            password.Password = "guest-pass";
            Press(connect);
            SessionConnection hostSide;
            try
            {
                hostSide = await accept.WaitAsync(SessionWait);
            }
            catch (Exception ex)
            {
                Check(false, $"IP アドレスとパスワードでホストに接続する（{ex.Message}）");
                return;
            }
            await using var _ = hostSide;
            Check(await WaitUntil(() => _window.IsSessionConnected && _window.TestSessionDialog is null && OpenDialog(_window) is null, 5000),
                "IP アドレスとパスワードでつながると、接続の画面が閉じる");
            if (!_window.IsSessionConnected) return;
            Check(_window.TestSession?.Role == SessionRole.Guest, "試験の窓はゲストとしてつながっている");
            CheckSessionMenuState(connected: true, "ゲストでつながった後");

            // ゲスト（試験の窓）からホストへ：選んでいる 1 つ（表示中のファイル）を送る
            var received = new List<IncomingFile>();
            hostSide.FileReceived = file =>
            {
                lock (received) received.Add(file);
                return Task.FromResult(FileTransferResult.Skipped);
            };
            hostSide.Start();
            Press(Named<MenuFlyoutItem>("MenuSessionSend"));
            Check(await WaitUntil(() => received.Count == 1 && !_window.TestSessionSending, 10000)
                && received[0].Name == Path.GetFileName(_window.TestCurrentPath), "ゲストからホストへ、選んでいるファイルを送る");
            Check(MessageText().Contains("相手は保存しませんでした"), $"相手が保存しなかったことを知らせる（{MessageText()}）");

            // ホストが切断：ゲストには知らせを出して、通信を終える
            await hostSide.CloseAsync();
            ContentDialog? notice = null;
            Check(await WaitUntil(() => (notice = OpenDialog(_window)) is not null, 5000), "ホストが切断すると、ゲストに知らせの画面を出す");
            await Settle(600);
            Check(notice?.Content as string == "ホストとのセッションが切断されました。", $"知らせの文（{notice?.Content}）");
            Check(!_window.IsSessionConnected, "ゲストの通信を終える");
            await Shot(_window, "セッション_ホストが切断");
            if (notice is not null) Check(await PressDialogButton(_window, notice, "CloseButton"), "知らせの画面を閉じる");
            CheckSessionMenuState(connected: false, "ホストが切断した後");
        }
        finally
        {
            cancel.Cancel();
            try
            {
                await accept;
            }
            catch (Exception)
            {
            }
        }
    }
}
