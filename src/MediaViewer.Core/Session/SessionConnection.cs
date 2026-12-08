using System.Buffers;
using System.Net;
using System.Net.Sockets;
using MediaViewer.Core.Diagnostics;
using MediaViewer.Core.Media;

namespace MediaViewer.Core.Session;

public enum SessionRole
{
    Host,
    Guest,
}

/// <summary>相手との通信が（こちらから切断したのではなく）終わった理由。</summary>
public enum SessionEndReason
{
    /// <summary>相手が切断した（終わりの知らせが届いた）。</summary>
    PeerEnded,

    /// <summary>通信が切れた（相手のアプリが終わった・ネットワークが切れたなど）。</summary>
    ConnectionLost,

    /// <summary>相手から届いた中身が正しくなかった。</summary>
    ProtocolError,
}

/// <summary>送ったファイルを相手がどうしたか。</summary>
public enum FileTransferResult : byte
{
    /// <summary>相手が保存した。</summary>
    Saved = 1,

    /// <summary>相手が保存しなかった（保存の画面でやめた）。</summary>
    Skipped = 2,

    /// <summary>相手が受け取らなかった（対応していない種類のファイル）。</summary>
    Rejected = 3,

    /// <summary>相手の側で保存に失敗した。</summary>
    Failed = 4,
}

/// <summary>届いたファイル。中身は一時ファイル（<see cref="TempPath"/>）にあり、受け取る側が保存先へ移す。</summary>
public sealed record IncomingFile(string Name, long Size, int Index, int Count, string TempPath);

/// <summary>通信が終わっていて、送れない。</summary>
public sealed class SessionClosedException() : Exception("セッションの通信が終わっています。");

/// <summary>
/// 接続できた相手とのセッション（仕様決定事項 D30）。ホスト・ゲストのどちらからもファイルを送れる。
/// <para>
/// 送るときは 1 つずつ送り、相手が保存先を決めた（またはやめた）知らせを待ってから次を送る。
/// 届いたファイルは一時ファイルに書き、全部届いたら <see cref="FileReceived"/> を呼ぶ（保存の画面を出すのは呼ぶ側）。
/// 対応しているメディアの種類（拡張子）のファイルだけを受け取り、ほかは保存せずに捨てる。
/// </para>
/// </summary>
public sealed class SessionConnection : IAsyncDisposable
{
    private static readonly TimeSpan ByeTimeout = TimeSpan.FromSeconds(2);

    private readonly TcpClient _client;
    private readonly FrameStream _frames;
    private readonly CancellationTokenSource _cts = new();
    private readonly SemaphoreSlim _sendGate = new(1, 1);
    private readonly object _gate = new();
    private uint _nextId;
    private (uint Id, TaskCompletionSource<FileTransferResult> Result)? _waitingResult;
    private Incoming? _incoming;
    private bool _incomingBusy;
    private int _closing;
    private bool _ended;
    private Task? _receiveLoop;

    private sealed class Incoming
    {
        public required uint Id { get; init; }
        public required string Name { get; init; }
        public required long Size { get; init; }
        public required int Index { get; init; }
        public required int Count { get; init; }
        public required bool Accepted { get; init; }
        public string? TempPath { get; set; }
        public FileStream? Stream { get; set; }
        public long Received { get; set; }
        public bool Failed { get; set; }
    }

    internal SessionConnection(SessionRole role, TcpClient client, FrameStream frames)
    {
        Role = role;
        _client = client;
        _frames = frames;
        RemoteEndPoint = client.Client.RemoteEndPoint as IPEndPoint ?? new IPEndPoint(IPAddress.None, 0);
    }

    public SessionRole Role { get; }

    public IPEndPoint RemoteEndPoint { get; }

    public bool IsOpen => !Volatile.Read(ref _ended) && Volatile.Read(ref _closing) == 0;

    /// <summary>ファイルが全部届いたときに呼ぶ（作業スレッドから）。保存したら一時ファイルを移す。null なら保存しない。</summary>
    public Func<IncomingFile, Task<FileTransferResult>>? FileReceived { get; set; }

    /// <summary>対応していない種類のファイルが届き、受け取らなかったとき（ファイル名を渡す）。</summary>
    public event EventHandler<string>? FileRejected;

    /// <summary>相手からの切断・通信の切れ・中身の誤りで終わったとき。こちらから <see cref="CloseAsync"/> したときは呼ばない。</summary>
    public event EventHandler<SessionEndReason>? Ended;

    /// <summary>受け取りを始める。イベントと <see cref="FileReceived"/> を設定してから呼ぶ。</summary>
    public void Start() => _receiveLoop ??= Task.Run(ReceiveLoopAsync);

    // ---- 送る ----

    /// <summary>
    /// ファイルを 1 つ送り、相手が保存先を決める（またはやめる）まで待つ。
    /// 通信が終わったら <see cref="SessionClosedException"/>、ファイルを読めなければ <see cref="IOException"/> など。
    /// </summary>
    public async Task<FileTransferResult> SendFileAsync(string path, int index, int count, IProgress<long>? progress = null)
    {
        await _sendGate.WaitAsync().ConfigureAwait(false);
        TaskCompletionSource<FileTransferResult>? result = null;
        try
        {
            if (!IsOpen) throw new SessionClosedException();
            var id = ++_nextId;
            result = new TaskCompletionSource<FileTransferResult>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_gate) _waitingResult = (id, result);

            await using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 1, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var size = file.Length;
            await WriteOrClosedAsync(SessionProtocol.BuildFileOffer(id, size, index, count, Path.GetFileName(path))).ConfigureAwait(false);
            var buffer = ArrayPool<byte>.Shared.Rent(SessionProtocol.FileDataHeaderSize + SessionProtocol.ChunkSize);
            try
            {
                long sent = 0;
                while (sent < size)
                {
                    var want = (int)Math.Min(SessionProtocol.ChunkSize, size - sent);
                    int read;
                    try
                    {
                        read = await file.ReadAsync(buffer.AsMemory(SessionProtocol.FileDataHeaderSize, want)).ConfigureAwait(false);
                        if (read == 0) throw new IOException("送っている途中でファイルが短くなりました。");
                    }
                    catch (Exception) when (IsOpen)
                    {
                        // 読めなくなったら、相手に途中でやめたことを知らせてから失敗を返す
                        await TryWriteAsync(SessionProtocol.BuildIdOnly(SessionProtocol.FileAbort, id)).ConfigureAwait(false);
                        throw;
                    }
                    SessionProtocol.WriteFileDataHeader(buffer, id);
                    await WriteOrClosedAsync(buffer.AsMemory(0, SessionProtocol.FileDataHeaderSize + read)).ConfigureAwait(false);
                    sent += read;
                    progress?.Report(sent);
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
            await WriteOrClosedAsync(SessionProtocol.BuildIdOnly(SessionProtocol.FileEnd, id)).ConfigureAwait(false);
            return await result.Task.ConfigureAwait(false);
        }
        finally
        {
            lock (_gate)
            {
                if (_waitingResult?.Result == result) _waitingResult = null;
            }
            _sendGate.Release();
        }
    }

    private async Task WriteOrClosedAsync(ReadOnlyMemory<byte> payload)
    {
        try
        {
            await _frames.WriteAsync(payload, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            Shutdown(IsOpen ? SessionEndReason.ConnectionLost : null);
            throw new SessionClosedException();
        }
    }

    private async Task TryWriteAsync(ReadOnlyMemory<byte> payload)
    {
        try
        {
            await _frames.WriteAsync(payload, _cts.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
            // 通信が終わっていれば、受け取りの側が気づいて終える
        }
    }

    // ---- 受け取る ----

    private async Task ReceiveLoopAsync()
    {
        SessionEndReason? reason;
        try
        {
            while (true)
            {
                var frame = await _frames.ReadAsync(_cts.Token).ConfigureAwait(false);
                if (frame is null)
                {
                    reason = SessionEndReason.ConnectionLost;
                    break;
                }
                if (frame[0] == SessionProtocol.Bye)
                {
                    reason = SessionEndReason.PeerEnded;
                    break;
                }
                await HandleAsync(frame).ConfigureAwait(false);
            }
        }
        catch (SessionProtocolException e)
        {
            AppLog.Warn($"セッション：相手から届いた中身が正しくないため、通信を終えます（{e.Message}）");
            reason = SessionEndReason.ProtocolError;
        }
        catch (Exception e) when (e is IOException or SocketException or EndOfStreamException or ObjectDisposedException or OperationCanceledException)
        {
            reason = SessionEndReason.ConnectionLost;
        }
        Shutdown(reason);
        // 別のスレッドで終えたときに、書いている途中で消せなかった一時ファイルもここで消す
        DiscardIncoming();
    }

    private async Task HandleAsync(byte[] frame)
    {
        switch (frame[0])
        {
            case SessionProtocol.FileOffer:
                BeginIncoming(frame);
                break;
            case SessionProtocol.FileData:
                await ReceiveDataAsync(frame).ConfigureAwait(false);
                break;
            case SessionProtocol.FileEnd:
                await EndIncomingAsync(frame).ConfigureAwait(false);
                break;
            case SessionProtocol.FileAbort:
                if (_incoming is not { } aborted || aborted.Id != SessionProtocol.ReadId(frame))
                    throw new SessionProtocolException("送っていないファイルの中止が届きました。");
                DiscardIncoming();
                break;
            case SessionProtocol.FileResult:
                CompleteResult(frame);
                break;
            default:
                throw new SessionProtocolException($"知らない種類（{frame[0]:X2}）が届きました。");
        }
    }

    private void BeginIncoming(byte[] frame)
    {
        var (id, size, index, count, rawName) = SessionProtocol.ParseFileOffer(frame);
        lock (_gate)
        {
            // 相手は、前のファイルの保存先が決まるまで次を送らない決まり
            if (_incoming is not null || _incomingBusy) throw new SessionProtocolException("前のファイルが終わる前に、次のファイルが届きました。");
        }
        var name = SessionFileNames.Sanitize(rawName);
        var incoming = new Incoming
        {
            Id = id,
            Name = name,
            Size = size,
            Index = index,
            Count = count,
            Accepted = MediaKinds.IsSupported(name),
        };
        if (incoming.Accepted)
        {
            try
            {
                incoming.TempPath = SessionFileNames.NewTempPath(name);
                incoming.Stream = new FileStream(incoming.TempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.Asynchronous);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                AppLog.Warn("セッション：受け取るファイルの一時ファイルを作れませんでした。", e);
                incoming.Failed = true;
            }
        }
        _incoming = incoming;
    }

    private async Task ReceiveDataAsync(byte[] frame)
    {
        if (_incoming is not { } incoming || incoming.Id != SessionProtocol.ReadId(frame))
            throw new SessionProtocolException("知らせのないファイルの中身が届きました。");
        var length = frame.Length - SessionProtocol.FileDataHeaderSize;
        incoming.Received += length;
        if (incoming.Received > incoming.Size) throw new SessionProtocolException("知らせより大きいファイルが届きました。");
        if (incoming.Stream is not { } stream || incoming.Failed) return;
        try
        {
            await stream.WriteAsync(frame.AsMemory(SessionProtocol.FileDataHeaderSize)).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // ディスクがいっぱいなど。残りは読み捨てて、最後に失敗を知らせる
            AppLog.Warn("セッション：受け取ったファイルを一時ファイルに書けませんでした。", e);
            incoming.Failed = true;
        }
    }

    private async Task EndIncomingAsync(byte[] frame)
    {
        if (_incoming is not { } incoming || incoming.Id != SessionProtocol.ReadId(frame))
            throw new SessionProtocolException("知らせのないファイルの終わりが届きました。");
        if (incoming.Received != incoming.Size) throw new SessionProtocolException("知らせと大きさの違うファイルが届きました。");
        _incoming = null;
        if (incoming.Stream is { } stream)
        {
            try
            {
                await stream.DisposeAsync().ConfigureAwait(false);
            }
            catch (IOException e)
            {
                AppLog.Warn("セッション：受け取ったファイルを書き終えられませんでした。", e);
                incoming.Failed = true;
            }
        }
        if (!incoming.Accepted || incoming.Failed)
        {
            DeleteQuietly(incoming.TempPath);
            await TryWriteAsync(SessionProtocol.BuildFileResult(incoming.Id,
                incoming.Accepted ? FileTransferResult.Failed : FileTransferResult.Rejected)).ConfigureAwait(false);
            if (!incoming.Accepted) FileRejected?.Invoke(this, incoming.Name);
            return;
        }
        lock (_gate) _incomingBusy = true;
        // 保存先を選ぶ間も、相手からの知らせ（切断など）を受け取れるよう、待たずに進める
        _ = Task.Run(() => DeliverAsync(incoming));
    }

    private async Task DeliverAsync(Incoming incoming)
    {
        var result = FileTransferResult.Skipped;
        try
        {
            if (FileReceived is { } handler)
            {
                result = await handler(new IncomingFile(incoming.Name, incoming.Size, incoming.Index, incoming.Count, incoming.TempPath!)).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            AppLog.Warn("セッション：受け取ったファイルを保存できませんでした。", e);
            result = FileTransferResult.Failed;
        }
        finally
        {
            DeleteQuietly(incoming.TempPath);
            lock (_gate) _incomingBusy = false;
        }
        await TryWriteAsync(SessionProtocol.BuildFileResult(incoming.Id, result)).ConfigureAwait(false);
    }

    private void DiscardIncoming()
    {
        if (Interlocked.Exchange(ref _incoming, null) is not { } incoming) return;
        try
        {
            incoming.Stream?.Dispose();
        }
        catch (IOException)
        {
        }
        DeleteQuietly(incoming.TempPath);
    }

    private void CompleteResult(byte[] frame)
    {
        SessionProtocol.Expect(frame, SessionProtocol.FileResult, 6);
        var id = SessionProtocol.ReadId(frame);
        var value = (FileTransferResult)frame[5];
        if (!Enum.IsDefined(value)) throw new SessionProtocolException("ファイルの結果の中身が正しくありません。");
        TaskCompletionSource<FileTransferResult>? waiting;
        lock (_gate)
        {
            if (_waitingResult is not { } w || w.Id != id) throw new SessionProtocolException("送っていないファイルの結果が届きました。");
            waiting = w.Result;
            _waitingResult = null;
        }
        waiting.TrySetResult(value);
    }

    // ---- 終わる ----

    /// <summary>相手に切断を知らせてから通信を閉じる（相手が応えなくても少し待てば閉じる）。<see cref="Ended"/> は呼ばない。</summary>
    public async Task CloseAsync()
    {
        if (Interlocked.Exchange(ref _closing, 1) == 1 || Volatile.Read(ref _ended)) return;
        try
        {
            using var timeout = new CancellationTokenSource(ByeTimeout);
            await _frames.WriteAsync(SessionProtocol.BuildBye(Role), timeout.Token).ConfigureAwait(false);
        }
        catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException or OperationCanceledException)
        {
        }
        Shutdown(null);
    }

    private void Shutdown(SessionEndReason? reason)
    {
        TaskCompletionSource<FileTransferResult>? waiting;
        lock (_gate)
        {
            if (_ended) return;
            _ended = true;
            waiting = _waitingResult?.Result;
            _waitingResult = null;
        }
        _cts.Cancel();
        try
        {
            _client.Client.Shutdown(SocketShutdown.Both);
        }
        catch (Exception e) when (e is SocketException or ObjectDisposedException)
        {
        }
        _client.Dispose();
        _frames.Dispose();
        waiting?.TrySetException(new SessionClosedException());
        // 途中まで届いていたファイルは捨てる（全部届いて保存先を選んでいるものは、選び終えるまで残す）
        DiscardIncoming();
        if (reason is { } r && Volatile.Read(ref _closing) == 0)
        {
            AppLog.Info($"セッション：通信が終わりました（{r}）");
            Ended?.Invoke(this, r);
        }
    }

    private static void DeleteQuietly(string? path)
    {
        if (path is null) return;
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        await CloseAsync().ConfigureAwait(false);
        if (_receiveLoop is { } loop)
        {
            try
            {
                await loop.ConfigureAwait(false);
            }
            catch (Exception)
            {
            }
        }
        _cts.Dispose();
    }
}
