using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices.WindowsRuntime;
using MediaViewer.App.Session;
using MediaViewer.Core.Diagnostics;
using MediaViewer.Core.Session;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media.Imaging;

namespace MediaViewer.App;

/// <summary>
/// セッション接続の画面（仕様決定事項 D30・D31）。
/// <para>
/// ホスト：パスワードを入れて（「パスワード自動生成」で作ってもよい）、その下の「設定」を押すと、ゲストからの接続を待ち始める
/// （この PC のアドレスを示す）。「QR作成」を押すと、まだなら待ち始め、ボタンの下に接続用の QR コードを出す（押すたびに作り直す）。
/// </para>
/// <para>
/// ゲスト：ホストの IP アドレスとパスワードを入れて「接続」を押す。カメラがあれば、アドレスの上にカメラの選択欄とカメラのボタンを出し、
/// ボタンを押すと選んだカメラの映像を出して QR コードを探し、見つけたらそのホストへ接続する。映している間にカメラを選び直すと、切り替える。
/// </para>
/// つながったら自動で閉じ、<see cref="Connection"/> に相手を入れる。閉じたら受付・接続・カメラはすべてやめる。
/// </summary>
public sealed partial class SessionConnectDialog : ContentDialog
{
    /// <summary>QR コードを画面に出す大きさ（おおよその表示上の大きさ）。</summary>
    private const double QrDisplaySize = 200;

    private readonly bool _loopbackOnly;
    private SessionHost? _host;
    private CancellationTokenSource? _hostCts;
    private CancellationTokenSource? _connectCts;
    private QrCameraScanner? _scanner;
    private IReadOnlyList<CameraDevice> _cameras = [];
    /// <summary>カメラを始める・止めるたびに増やす（始めている途中で選び直したり止めたりしたら、始めたものを捨てるため）。</summary>
    private int _cameraGeneration;
    private string? _generatedPassword;
    private bool _hostBusy;
    private bool _connecting;
    private bool _closed;
    private string? _lastQrNotice;

    /// <param name="loopbackOnly">自己試験：同じ PC の中（ループバック）だけで受け付け・接続する（ファイアウォールの確認を出さない）。</param>
    public SessionConnectDialog(bool loopbackOnly)
    {
        _loopbackOnly = loopbackOnly;
        InitializeComponent();
        Loaded += OnLoaded;
    }

    /// <summary>つながった相手。つながらずに閉じたら null。</summary>
    public SessionConnection? Connection { get; private set; }

    /// <summary>今出している QR コードの中身（自己試験用）。</summary>
    internal string? TestQrText { get; private set; }

    /// <summary>カメラの選択欄に並べたカメラ（自己試験用）。</summary>
    internal IReadOnlyList<CameraDevice> TestCameras => _cameras;

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        UpdateRole();
        var cameras = await QrCameraScanner.FindCamerasAsync();
        if (_closed) return;
        _cameras = cameras;
        CameraPicker.ItemsSource = cameras.Select(c => c.Name).ToList();
        if (cameras.Count > 0) CameraPicker.SelectedIndex = 0;
        CameraPicker.Visibility = CameraButton.Visibility = cameras.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // ---- ホスト・ゲストの切り替え ----

    private void OnRoleChecked(object sender, RoutedEventArgs e) => UpdateRole();

    private bool IsHost => HostRadio.IsChecked == true;

    private void UpdateRole()
    {
        // XAML で初めから選んでいる項目の通知は、ほかの部品ができる前に来る
        if (HostPanel is null || GuestPanel is null) return;
        HostPanel.Visibility = IsHost ? Visibility.Visible : Visibility.Collapsed;
        GuestPanel.Visibility = IsHost ? Visibility.Collapsed : Visibility.Visible;
        if (IsHost)
        {
            StopCamera();
            _connectCts?.Cancel();
        }
        else
        {
            StopHost();
        }
        SetStatus("");
    }

    // ---- ホスト ----

    /// <summary>
    /// パスワードを作って欄に入れ、ゲストに伝えられるよう文字を見せる。
    /// 受付はまだ変えない（「設定」か「QR作成」を押すと、このパスワードで待つ）。
    /// </summary>
    private void OnGeneratePasswordClick(object sender, RoutedEventArgs e)
    {
        var password = SessionPassword.Generate();
        _generatedPassword = password;
        HostPasswordBox.Password = password;
        HostPasswordBox.PasswordRevealMode = PasswordRevealMode.Visible;
        SetStatus(_host is null
            ? "パスワードを作りました。「設定」か「QR作成」を押すと、このパスワードで接続を待ち始めます。"
            : "パスワードを作りました。「設定」を押すと、このパスワードに変わります。");
    }

    /// <summary>作ったパスワードを書き換えたら、ふだんどおり文字を隠す。</summary>
    private void OnHostPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (_generatedPassword is null || HostPasswordBox.Password == _generatedPassword) return;
        _generatedPassword = null;
        HostPasswordBox.PasswordRevealMode = PasswordRevealMode.Peek;
    }

    private async void OnSetClick(object sender, RoutedEventArgs e) => await StartHostingAsync(createQr: false);

    private async void OnQrClick(object sender, RoutedEventArgs e) => await StartHostingAsync(createQr: true);

    private async Task StartHostingAsync(bool createQr)
    {
        if (_hostBusy) return;
        var password = HostPasswordBox.Password;
        if (password.Length < SessionDefaults.MinPasswordLength)
        {
            SetStatus($"パスワードは {SessionDefaults.MinPasswordLength} 文字以上で入れてください。", error: true);
            HostPasswordBox.Focus(FocusState.Programmatic);
            return;
        }
        var addresses = InviteAddresses();
        if (createQr && addresses.Count == 0)
        {
            SetStatus("ネットワークにつながっていないため、QR コードを作れません。", error: true);
            return;
        }
        _hostBusy = true;
        SetHostButtonsEnabled(false);
        try
        {
            if (_host is null)
            {
                try
                {
                    _host = SessionHost.Start(_loopbackOnly ? IPAddress.Loopback : IPAddress.Any);
                }
                catch (Exception ex) when (ex is SessionStartException or SocketException)
                {
                    AppLog.Warn("セッション：受付を始められませんでした。", ex);
                    SetStatus("受付を始められませんでした（使えるポートがありません）。", error: true);
                    return;
                }
                _hostCts = new CancellationTokenSource();
                _ = AcceptAsync(_host, _hostCts.Token);
            }
            var host = _host;
            await host.SetPasswordAsync(password);
            if (createQr)
            {
                var invite = await host.CreateInviteAsync(addresses);
                if (_closed || _host != host) return;
                ShowQr(invite.Format());
            }
            if (_closed || _host != host) return;
            SetStatus(WaitingText(host));
        }
        finally
        {
            _hostBusy = false;
            SetHostButtonsEnabled(true);
        }
    }

    /// <summary>QR コードに入れるアドレス：この PC の使えるネットワークのアドレス（自己試験ではループバック）。</summary>
    private IReadOnlyList<IPAddress> InviteAddresses() => _loopbackOnly
        ? [IPAddress.Loopback]
        : LocalNetwork.GetAddresses().Select(a => a.Address).Distinct().Take(8).ToList();

    private string WaitingText(SessionHost host)
    {
        var addresses = InviteAddresses();
        var list = addresses.Count == 0
            ? "（ネットワークにつながっていません）"
            : string.Join("、", addresses.Select(a => SessionAddress.Display(a, host.Port)));
        return $"接続を待っています。ゲストの画面で、この PC の IP アドレスとパスワードを入れるか、QR コードを読み取ってください。\nこの PC の IP アドレス：{list}";
    }

    private async Task AcceptAsync(SessionHost host, CancellationToken cancellationToken)
    {
        Func<IPAddress, bool> isAllowed = _loopbackOnly
            ? IPAddress.IsLoopback
            : address => LocalNetwork.IsSameNetwork(address, LocalNetwork.GetAddresses());
        SessionConnection connection;
        try
        {
            connection = await host.AcceptAsync(isAllowed, cancellationToken);
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException)
        {
            return;
        }
        catch (SocketException e)
        {
            AppLog.Warn("セッション：受付が止まりました。", e);
            if (!_closed && _host == host) SetStatus("受付が止まりました。もう一度「設定」を押してください。", error: true);
            StopHost();
            return;
        }
        if (_closed || _host != host)
        {
            await connection.CloseAsync();
            return;
        }
        Connection = connection;
        StopHost();
        Hide();
    }

    private void StopHost()
    {
        _hostCts?.Cancel();
        _hostCts?.Dispose();
        _hostCts = null;
        _host?.Dispose();
        _host = null;
        TestQrText = null;
        QrImage.Source = null;
        QrFrame.Visibility = Visibility.Collapsed;
    }

    private void SetHostButtonsEnabled(bool enabled) =>
        SetButton.IsEnabled = QrButton.IsEnabled = GeneratePasswordButton.IsEnabled = enabled;

    /// <summary>QR コードを、1 つの点が画面の画素にきっちり合う大きさで描く（にじむと読み取りにくい）。</summary>
    private void ShowQr(string text)
    {
        var modules = SessionQrCode.Encode(text);
        var rasterScale = XamlRoot?.RasterizationScale ?? 1.0;
        var cells = modules.GetLength(0) + SessionQrCode.QuietZone * 2;
        var scale = Math.Max(2, (int)Math.Floor(QrDisplaySize * rasterScale / cells));
        var (pixels, size) = SessionQrCode.RenderBgra(modules, scale);
        var bitmap = new WriteableBitmap(size, size);
        using (var stream = bitmap.PixelBuffer.AsStream()) stream.Write(pixels);
        bitmap.Invalidate();
        QrImage.Source = bitmap;
        QrImage.Width = QrImage.Height = size / rasterScale;
        QrFrame.Visibility = Visibility.Visible;
        TestQrText = text;
    }

    // ---- ゲスト ----

    private void OnGuestPasswordKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key != Windows.System.VirtualKey.Enter) return;
        e.Handled = true;
        OnConnectClick(sender, e);
    }

    private async void OnConnectClick(object sender, RoutedEventArgs e)
    {
        if (!SessionAddress.TryParse(AddressBox.Text, out var endpoint))
        {
            SetStatus("IP アドレスを正しく入れてください（例：192.168.1.10）。", error: true);
            AddressBox.Focus(FocusState.Programmatic);
            return;
        }
        if (!IsReachableAddress(endpoint.Address))
        {
            SetStatus("同じネットワークの中の PC にだけ接続できます。", error: true);
            return;
        }
        if (GuestPasswordBox.Password.Length == 0)
        {
            SetStatus("パスワードを入れてください。", error: true);
            GuestPasswordBox.Focus(FocusState.Programmatic);
            return;
        }
        StopCamera();
        await ConnectAsync([endpoint], SessionSecretKind.Password, GuestPasswordBox.Password);
    }

    private bool IsReachableAddress(IPAddress address) =>
        _loopbackOnly ? IPAddress.IsLoopback(address) : LocalNetwork.IsSameNetwork(address, LocalNetwork.GetAddresses());

    /// <summary>候補のアドレスを順に試す（QR コードに複数のアドレスがあるとき、届かなければ次へ）。</summary>
    private async Task ConnectAsync(IReadOnlyList<IPEndPoint> endpoints, SessionSecretKind kind, string secret)
    {
        if (_connecting || _closed) return;
        _connecting = true;
        SetGuestInputsEnabled(false);
        SetStatus("接続しています", busy: true);
        var cts = _connectCts = new CancellationTokenSource();
        SessionConnectException? last = null;
        try
        {
            foreach (var endpoint in endpoints)
            {
                try
                {
                    var connection = await SessionClient.ConnectAsync(endpoint, kind, secret, cts.Token);
                    if (_closed || cts.IsCancellationRequested)
                    {
                        await connection.CloseAsync();
                        return;
                    }
                    Connection = connection;
                    Hide();
                    return;
                }
                catch (SessionConnectException ex)
                {
                    last = ex;
                    if (ex.Error != SessionConnectError.Unreachable) break;
                }
            }
            if (!_closed) SetStatus(Describe(last, kind), error: true);
        }
        catch (OperationCanceledException)
        {
            if (!_closed) SetStatus("");
        }
        finally
        {
            _connecting = false;
            if (_connectCts == cts) _connectCts = null;
            cts.Dispose();
            if (!_closed) SetGuestInputsEnabled(true);
        }
    }

    private static string Describe(SessionConnectException? error, SessionSecretKind kind) => error?.Error switch
    {
        SessionConnectError.WrongSecret => kind == SessionSecretKind.InviteCode
            ? "QR コードが古くなっています。ホストの画面で「QR作成」を押して、新しい QR コードを読み取ってください。"
            : "パスワードが違います。",
        SessionConnectError.VersionMismatch => "ホストのアプリの版が違うため、接続できません。両方のアプリを最新の版にしてください。",
        SessionConnectError.Timeout => "ホストから応えがありませんでした。",
        SessionConnectError.ProtocolError => "ホストとのやり取りに失敗しました。",
        _ => "ホストに接続できませんでした。ホストの画面で受付を始めているか、IP アドレスが合っているかを確かめてください。",
    };

    private void SetGuestInputsEnabled(bool enabled) =>
        AddressBox.IsEnabled = GuestPasswordBox.IsEnabled = ConnectButton.IsEnabled = CameraButton.IsEnabled = CameraPicker.IsEnabled = enabled;

    // ---- カメラ ----

    private CameraDevice? SelectedCamera =>
        CameraPicker.SelectedIndex >= 0 && CameraPicker.SelectedIndex < _cameras.Count ? _cameras[CameraPicker.SelectedIndex] : null;

    private async void OnCameraClick(object sender, RoutedEventArgs e)
    {
        if (CameraButton.IsChecked == true) await StartCameraAsync();
        else StopCamera();
    }

    /// <summary>映している間に選び直したら、前のカメラを止めてから、選んだカメラに切り替える。</summary>
    private async void OnCameraPickerChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CameraButton is null || CameraButton.IsChecked != true || _closed) return;
        await StopScannerAsync();
        if (CameraButton.IsChecked == true && !_closed && !IsHost) await StartCameraAsync();
    }

    private async Task StartCameraAsync()
    {
        if (_scanner is not null) return;
        if (SelectedCamera is not { } camera)
        {
            CameraFailed("使うカメラを選んでください。");
            return;
        }
        var generation = ++_cameraGeneration;
        CameraFrame.Visibility = Visibility.Visible;
        _lastQrNotice = null;
        SetStatus("ホストの画面の QR コードを、カメラに写してください。");
        try
        {
            var scanner = await QrCameraScanner.StartAsync(DispatcherQueue, CameraImage, camera, OnQrText);
            if (_closed || generation != _cameraGeneration || CameraButton.IsChecked != true || IsHost)
            {
                await scanner.DisposeAsync();
                return;
            }
            _scanner = scanner;
        }
        catch (UnauthorizedAccessException ex)
        {
            AppLog.Warn("セッション：カメラを使う許可がありません。", ex);
            if (generation == _cameraGeneration)
                CameraFailed("カメラを使えません。Windows の設定の「プライバシーとセキュリティ → カメラ」で、デスクトップ アプリがカメラを使えるようにしてください。");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"セッション：カメラ（{camera.Name}）を始められませんでした。", ex);
            if (generation == _cameraGeneration)
                CameraFailed($"「{camera.Name}」を使えませんでした（ほかのアプリが使っているか、外れている可能性があります）。");
        }
    }

    private void CameraFailed(string message)
    {
        if (_closed) return;
        CameraButton.IsChecked = false;
        CameraFrame.Visibility = Visibility.Collapsed;
        SetStatus(message, error: true);
    }

    private void OnQrText(string text)
    {
        if (_scanner is null || _connecting || _closed) return;
        if (!SessionInvite.TryParse(text, out var invite))
        {
            NoticeOnce("メディアビューワーの接続用の QR コードではありません。");
            return;
        }
        var addresses = invite.Addresses.Where(IsReachableAddress).ToList();
        if (addresses.Count == 0)
        {
            NoticeOnce("QR コードのホストは、同じネットワークの中にありません。");
            return;
        }
        StopCamera();
        AddressBox.Text = SessionAddress.Display(addresses[0], invite.Port);
        _ = ConnectAsync(addresses.Select(a => new IPEndPoint(a, invite.Port)).ToList(), SessionSecretKind.InviteCode, invite.Code);
    }

    /// <summary>同じ QR コードを写し続けている間、同じ知らせを出し直さない。</summary>
    private void NoticeOnce(string message)
    {
        if (_lastQrNotice == message) return;
        _lastQrNotice = message;
        SetStatus(message, error: true);
    }

    private void StopCamera()
    {
        if (CameraButton is null) return;
        CameraButton.IsChecked = false;
        CameraFrame.Visibility = Visibility.Collapsed;
        _ = StopScannerAsync();
    }

    /// <summary>今のカメラを止める（始めている途中のものも、始め終えたら捨てる）。</summary>
    private Task StopScannerAsync()
    {
        _cameraGeneration++;
        CameraImage.Source = null;
        var scanner = _scanner;
        _scanner = null;
        return scanner is null ? Task.CompletedTask : scanner.DisposeAsync().AsTask();
    }

    // ---- 共通 ----

    private void SetStatus(string text, bool error = false, bool busy = false)
    {
        StatusText.Text = text;
        // 誤りは暗い背景で読みやすい赤（Fluent の暗い配色の「重大」の色）、ふだんは既定の文字の色
        if (error) StatusText.Foreground = new Microsoft.UI.Xaml.Media.SolidColorBrush(Windows.UI.Color.FromArgb(0xFF, 0xFF, 0x99, 0xA4));
        else StatusText.ClearValue(TextBlock.ForegroundProperty);
        BusyRing.IsActive = busy;
        BusyRing.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        _closed = true;
        StopCamera();
        _connectCts?.Cancel();
        StopHost();
    }
}
