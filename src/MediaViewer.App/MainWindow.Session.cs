using MediaViewer.App.Sidebar;
using MediaViewer.Core.Diagnostics;
using MediaViewer.Core.Media;
using MediaViewer.Core.Session;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace MediaViewer.App;

/// <summary>
/// セッション（仕様決定事項 D30）：同じネットワークの中の、もう 1 台のメディアビューワーとつないでファイルを送り合う。
/// <para>
/// 「セッション」メニューの「セッションに接続」で接続の画面を出し、つながったら「セッションに接続」を無効に、
/// 「セッションを切断」「選択中のファイルを送信する」を有効にする。つながっている間はスライドショー（連続再生）を使えなくし、
/// 左のサイドバーで複数のファイルを選べるようにする（Ctrl・Shift を押しながら選ぶ）。
/// </para>
/// <para>
/// 送るときは 1 つずつ送り、相手が保存先を決めるのを待ってから次を送る。届いた側は、届くたびに保存の画面を出す。
/// ホストが切断すると、ゲストには「ホストとのセッションが切断されました。」と知らせる。ゲストが切断しても、ホストには何も出さない。
/// </para>
/// </summary>
public sealed partial class MainWindow
{
    private SessionConnection? _session;
    private bool _sessionSending;

    /// <summary>つながっているか（自己試験用にも使う）。</summary>
    internal bool IsSessionConnected => _session is not null;

    private void InitializeSession()
    {
        // 起動を遅くしないよう、前に残った一時ファイルの片付けは裏で行う
        _ = Task.Run(SessionFileNames.CleanOldTempFiles);
        UpdateSessionUi();
    }

    // ---- 接続・切断 ----

    private async void OnSessionConnectClick(object sender, RoutedEventArgs e)
    {
        if (_session is not null) return;
        var dialog = new SessionConnectDialog(loopbackOnly: SelfTestMode) { XamlRoot = Content.XamlRoot };
        _sessionDialog = dialog;
        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            // ほかの確認の画面が開いているときなど
            AppLog.Warn("セッション接続の画面を開けませんでした。", ex);
            ShowMessage("セッション接続の画面を開けませんでした。ほかの画面を閉じてから、もう一度お試しください。", InfoBarSeverity.Warning);
            return;
        }
        finally
        {
            _sessionDialog = null;
        }
        if (dialog.Connection is { } connection) AttachSession(connection);
    }

    /// <summary>開いているセッション接続の画面（自己試験用）。</summary>
    private SessionConnectDialog? _sessionDialog;

    private void AttachSession(SessionConnection connection)
    {
        if (_session is not null)
        {
            _ = connection.CloseAsync();
            return;
        }
        _session = connection;
        connection.FileReceived = file => RunOnUiAsync(() => SaveReceivedFileAsync(file));
        connection.FileRejected += (_, name) => DispatcherQueue.TryEnqueue(() =>
            ShowMessage($"「{name}」は対応していない種類のファイルのため、受け取りませんでした。", InfoBarSeverity.Warning));
        connection.Ended += (_, reason) => DispatcherQueue.TryEnqueue(() => OnSessionEnded(connection, reason));
        connection.Start();

        // つながっている間は、スライドショー・連続再生を使えなくする
        SetAutoPlay(false);
        UpdateSessionUi();
        // 送るファイルを選べるよう、サイドバーを開く（開閉の設定は変えない）
        if (!_sidebarOpen) SetSidebarOpen(true, save: false);
        ShowMessage(connection.Role == SessionRole.Host
            ? "ゲストと接続しました。左のサイドバーで送るファイルを選び、「セッション」→「選択中のファイルを送信する」で送れます。"
            : "ホストと接続しました。左のサイドバーで送るファイルを選び、「セッション」→「選択中のファイルを送信する」で送れます。",
            InfoBarSeverity.Success);
        AppLog.Info($"セッション：{(connection.Role == SessionRole.Host ? "ホスト" : "ゲスト")}として接続しました。");
    }

    private async void OnSessionDisconnectClick(object sender, RoutedEventArgs e) => await DisconnectSessionAsync();

    private async Task DisconnectSessionAsync()
    {
        if (_session is not { } session) return;
        DetachSession();
        await session.CloseAsync();
        ShowMessage("セッションを切断しました。", InfoBarSeverity.Informational);
    }

    private void DetachSession()
    {
        _session = null;
        _sessionSending = false;
        UpdateSessionUi();
    }

    /// <summary>相手から切断された・通信が切れたとき。ゲストだけに知らせる（ホストには何も出さない）。</summary>
    private async void OnSessionEnded(SessionConnection connection, SessionEndReason reason)
    {
        if (_session != connection) return;
        DetachSession();
        if (connection.Role == SessionRole.Host) return;
        HideMessage();
        await ShowSessionMessageAsync("ホストとのセッションが切断されました。");
    }

    /// <summary>知らせの画面を出す。ほかの確認の画面が開いていて出せなければ、上の帯で知らせる。</summary>
    private async Task ShowSessionMessageAsync(string message)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "セッション",
            Content = message,
            CloseButtonText = "OK",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ElementTheme.Dark,
        };
        try
        {
            await dialog.ShowAsync();
        }
        catch (Exception ex)
        {
            AppLog.Warn("セッションの知らせの画面を出せませんでした。", ex);
            ShowMessage(message, InfoBarSeverity.Warning);
        }
    }

    /// <summary>ウィンドウを閉じるとき：相手に切断を知らせる（待ちすぎない）。</summary>
    private void CloseSessionOnExit()
    {
        if (_session is not { } session) return;
        _session = null;
        try
        {
            Task.Run(session.CloseAsync).Wait(TimeSpan.FromSeconds(2));
        }
        catch (AggregateException)
        {
        }
    }

    private void UpdateSessionUi()
    {
        var connected = _session is not null;
        MenuSessionConnect.IsEnabled = !connected;
        MenuSessionDisconnect.IsEnabled = connected;
        MenuSessionSend.IsEnabled = connected && !_sessionSending;
        UpdateSidebarSelectionMode();
        UpdateAutoPlayUi();
    }

    // ---- 送る ----

    private async void OnSessionSendClick(object sender, RoutedEventArgs e) => await SendSelectedFilesAsync();

    /// <summary>送るファイル：サイドバーで選んでいるもの（一覧の順）。サイドバーを開いていなければ、表示中のファイル。</summary>
    private List<string> SessionFilesToSend()
    {
        if (_sidebarOpen && Sidebar.Visibility == Visibility.Visible)
        {
            var selected = ActiveSidebarList.SelectedItems.OfType<SidebarItem>().ToHashSet();
            var files = _sidebarItems.Where(selected.Contains).Select(i => i.FilePath).ToList();
            if (files.Count > 0) return files;
        }
        return _currentPath is { } path ? [path] : [];
    }

    private async Task SendSelectedFilesAsync()
    {
        if (_session is not { } session || _sessionSending) return;
        var files = SessionFilesToSend();
        if (files.Count == 0)
        {
            ShowMessage("送るファイルを、左のサイドバーで選んでください。", InfoBarSeverity.Informational);
            return;
        }
        _sessionSending = true;
        UpdateSessionUi();
        int saved = 0, skipped = 0, failed = 0;
        var closed = false;
        try
        {
            for (var i = 0; i < files.Count; i++)
            {
                var path = files[i];
                var name = Path.GetFileName(path);
                var header = files.Count == 1 ? "" : $"（{i + 1}/{files.Count}）";
                ShowMessage($"送信しています{header}：{name}", InfoBarSeverity.Informational);
                var lastPercent = -1;
                long total = 0;
                try
                {
                    total = new FileInfo(path).Length;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                }
                var progress = new Progress<long>(sent =>
                {
                    if (_session != session || total <= 0) return;
                    var percent = (int)(sent * 100 / total);
                    if (percent == lastPercent) return;
                    lastPercent = percent;
                    ShowMessage(percent >= 100
                        ? $"送信しました{header}：{name}。相手が保存先を選ぶのを待っています。"
                        : $"送信しています{header}：{name}（{percent}%）", InfoBarSeverity.Informational);
                });
                try
                {
                    var result = await session.SendFileAsync(path, i + 1, files.Count, progress);
                    switch (result)
                    {
                        case FileTransferResult.Saved: saved++; break;
                        case FileTransferResult.Skipped: skipped++; break;
                        default: failed++; break;
                    }
                }
                catch (SessionClosedException)
                {
                    closed = true;
                    break;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    AppLog.Warn("セッション：送るファイルを読めませんでした。", ex);
                    failed++;
                }
            }
        }
        finally
        {
            if (_session == session) _sessionSending = false;
            UpdateSessionUi();
        }
        if (closed)
        {
            // 切れたことの知らせは OnSessionEnded で出す。こちらから切断したときは何も足さない
            return;
        }
        ShowMessage(SendSummary(files, saved, skipped, failed), failed > 0 ? InfoBarSeverity.Warning : InfoBarSeverity.Success);
    }

    private static string SendSummary(List<string> files, int saved, int skipped, int failed)
    {
        if (files.Count == 1)
        {
            var name = Path.GetFileName(files[0]);
            return saved == 1 ? $"「{name}」を送信しました。相手が保存しました。"
                : skipped == 1 ? $"「{name}」を送信しました。相手は保存しませんでした。"
                : $"「{name}」を送信できませんでした。";
        }
        var parts = new List<string> { $"保存 {saved} 件" };
        if (skipped > 0) parts.Add($"保存しなかった {skipped} 件");
        if (failed > 0) parts.Add($"失敗 {failed} 件");
        return $"{files.Count} 件を送信しました（{string.Join("、", parts)}）。";
    }

    // ---- 受け取る ----

    /// <summary>作業スレッドから、画面のスレッドで処理を行い、その結果を待つ。</summary>
    private Task<T> RunOnUiAsync<T>(Func<Task<T>> action)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!DispatcherQueue.TryEnqueue(async () =>
        {
            try
            {
                result.TrySetResult(await action());
            }
            catch (Exception e)
            {
                result.TrySetException(e);
            }
        }))
        {
            result.TrySetException(new InvalidOperationException("ウィンドウが閉じています。"));
        }
        return result.Task;
    }

    /// <summary>届いたファイルの保存先を選んでもらい、そこへ移す（やめたら保存しない）。</summary>
    private async Task<FileTransferResult> SaveReceivedFileAsync(IncomingFile file)
    {
        var header = file.Count == 1 ? "" : $"（{file.Index}/{file.Count}）";
        ShowMessage($"ファイルを受信しました{header}：{file.Name}。保存先を選んでください。", InfoBarSeverity.Informational);
        var target = await PickReceivedFileTargetAsync(file);
        if (target is null)
        {
            ShowMessage($"「{file.Name}」を保存しませんでした。", InfoBarSeverity.Informational);
            return FileTransferResult.Skipped;
        }
        try
        {
            await Task.Run(() => File.Move(file.TempPath, target, overwrite: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppLog.Warn("セッション：受信したファイルを保存できませんでした。", ex);
            ShowMessage($"「{file.Name}」を保存できませんでした：{ex.Message}", InfoBarSeverity.Error);
            return FileTransferResult.Failed;
        }
        ShowMessage($"受信したファイルを保存しました：{Path.GetFileName(target)}", InfoBarSeverity.Success);
        return FileTransferResult.Saved;
    }

    private async Task<string?> PickReceivedFileTargetAsync(IncomingFile file)
    {
        // 自己試験では、保存の画面（アプリの外の Windows の画面）を出さずに、決めたフォルダへ保存する
        if (SelfTestMode && _selfTestReceiveFolder is { } folder) return Path.Combine(folder, file.Name);
        try
        {
            var extension = Path.GetExtension(file.Name);
            var picker = new FileSavePicker(AppWindow.Id)
            {
                SuggestedFileName = Path.GetFileNameWithoutExtension(file.Name),
                SuggestedStartLocation = MediaKinds.FromPath(file.Name) switch
                {
                    MediaKind.Video => PickerLocationId.VideosLibrary,
                    MediaKind.Audio => PickerLocationId.MusicLibrary,
                    _ => PickerLocationId.PicturesLibrary,
                },
                ShowOverwritePrompt = true,
            };
            picker.FileTypeChoices.Add($"{extension.TrimStart('.').ToUpperInvariant()} ファイル", [extension]);
            picker.DefaultFileExtension = extension;
            var result = await picker.PickSaveFileAsync();
            return result?.Path;
        }
        catch (Exception ex)
        {
            AppLog.Warn("セッション：保存先を選べませんでした。", ex);
            ShowMessage($"保存先を選べませんでした：{ex.Message}", InfoBarSeverity.Warning);
            return null;
        }
    }

    // ---- サイドバーの複数選択 ----

    /// <summary>つながっている間は、サイドバーで複数のファイルを選べるようにする（Ctrl・Shift を押しながら）。</summary>
    private void UpdateSidebarSelectionMode()
    {
        var mode = _session is not null ? ListViewSelectionMode.Extended : ListViewSelectionMode.Single;
        if (SidebarList.SelectionMode == mode) return;
        _syncingSidebarSelection = true;
        SidebarList.SelectionMode = mode;
        SidebarGrid.SelectionMode = mode;
        _syncingSidebarSelection = false;
        SyncSidebarSelection();
    }
}
