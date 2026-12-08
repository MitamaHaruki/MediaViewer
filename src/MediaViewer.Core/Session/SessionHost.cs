using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MediaViewer.Core.Diagnostics;

namespace MediaViewer.Core.Session;

/// <summary>受付を始められなかった（使えるポートがない、など）。</summary>
public sealed class SessionStartException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// ホストの受付（仕様決定事項 D30）。ゲストからの接続を待ち、パスワードまたは QR コードの接続コードを確かめる。
/// 同じネットワークの外からの接続は、確かめる前に切る。1 人のゲストとつながったら受付をやめる。
/// </summary>
public sealed class SessionHost : IDisposable
{
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    /// <summary>パスワードを間違えたときに待たせる時間（総当たりで試されにくくする）。</summary>
    private static readonly TimeSpan WrongSecretDelay = TimeSpan.FromSeconds(1);

    private readonly TcpListener _listener;
    private readonly byte[] _salt = RandomNumberGenerator.GetBytes(SessionProtocol.SaltSize);
    private readonly object _gate = new();
    private byte[]? _passwordKey;
    private byte[]? _inviteKey;
    private string? _inviteCode;
    private bool _disposed;

    private SessionHost(TcpListener listener)
    {
        _listener = listener;
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        Port = endpoint.Port;
        BindAddress = endpoint.Address;
    }

    public int Port { get; }

    public IPAddress BindAddress { get; }

    public bool HasPassword
    {
        get
        {
            lock (_gate) return _passwordKey is not null;
        }
    }

    /// <summary>
    /// 受付を始める。既定のポートが使われていれば、続く番号を順に試す。
    /// ふだんはすべてのネットワーク（<see cref="IPAddress.Any"/>）で受け、自己試験では同じ PC の中（ループバック）だけで受ける。
    /// </summary>
    public static SessionHost Start(IPAddress bindAddress, int firstPort = SessionDefaults.Port, int attempts = SessionDefaults.PortAttempts)
    {
        SocketException? last = null;
        for (var i = 0; i < attempts; i++)
        {
            var port = firstPort == 0 ? 0 : firstPort + i;
            var listener = new TcpListener(bindAddress, port) { ExclusiveAddressUse = true };
            try
            {
                listener.Start(backlog: 4);
                AppLog.Info($"セッション：受付を始めました（ポート {((IPEndPoint)listener.LocalEndpoint).Port}）");
                return new SessionHost(listener);
            }
            catch (SocketException e) when (e.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied)
            {
                last = e;
                listener.Stop();
                listener.Dispose();
                if (firstPort == 0) break;
            }
        }
        throw new SessionStartException("受付に使えるポートがありません。", last);
    }

    /// <summary>手で入れて接続するためのパスワードを決める（鍵を作るのに少し時間がかかるため、作業スレッドで作る）。</summary>
    public async Task SetPasswordAsync(string password)
    {
        if (password.Length < SessionDefaults.MinPasswordLength) throw new ArgumentException("パスワードが短すぎます。", nameof(password));
        var key = await Task.Run(() => SessionProtocol.DeriveSecretKey(password, _salt)).ConfigureAwait(false);
        lock (_gate) _passwordKey = key;
    }

    /// <summary>QR コードに入れる招待を作り直す。前の接続コードは使えなくなる。</summary>
    public async Task<SessionInvite> CreateInviteAsync(IReadOnlyList<IPAddress> addresses)
    {
        var code = SessionInvite.NewCode();
        var key = await Task.Run(() => SessionProtocol.DeriveSecretKey(code, _salt)).ConfigureAwait(false);
        lock (_gate)
        {
            _inviteCode = code;
            _inviteKey = key;
        }
        return new SessionInvite(code, Port, addresses);
    }

    /// <summary>今の接続コード（試験用）。</summary>
    internal string? InviteCode
    {
        get
        {
            lock (_gate) return _inviteCode;
        }
    }

    /// <summary>
    /// ゲストとつながるまで待つ。<paramref name="isAllowed"/> が認めない相手（同じネットワークの外）は、すぐに切る。
    /// パスワード・接続コードが違う相手には断りを返し、待ち続ける。つながったら受付をやめる。
    /// </summary>
    public async Task<SessionConnection> AcceptAsync(Func<IPAddress, bool> isAllowed, CancellationToken cancellationToken)
    {
        while (true)
        {
            var client = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
            var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            if (remote is null || !isAllowed(remote))
            {
                AppLog.Info("セッション：同じネットワークの外からの接続を断りました。");
                client.Dispose();
                continue;
            }
            SessionTcp.Configure(client);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(HandshakeTimeout);
            var frames = new FrameStream(client.GetStream());
            try
            {
                if (await HandshakeAsync(frames, timeout.Token).ConfigureAwait(false))
                {
                    _listener.Stop();
                    var connection = new SessionConnection(SessionRole.Host, client, frames);
                    AppLog.Info("セッション：ゲストとつながりました。");
                    return connection;
                }
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                AppLog.Info("セッション：接続の確かめが時間内に終わりませんでした。");
            }
            catch (Exception e) when (e is IOException or SocketException or EndOfStreamException or SessionProtocolException)
            {
                AppLog.Info($"セッション：接続の確かめに失敗しました（{e.Message}）");
            }
            catch (OperationCanceledException)
            {
                frames.Dispose();
                client.Dispose();
                throw;
            }
            frames.Dispose();
            client.Dispose();
        }
    }

    private async Task<bool> HandshakeAsync(FrameStream frames, CancellationToken cancellationToken)
    {
        var hello = await frames.ReadAsync(cancellationToken).ConfigureAwait(false) ?? throw new EndOfStreamException();
        if (hello.Length < 2 || hello[0] != SessionProtocol.Hello) throw new SessionProtocolException("最初の知らせが正しくありません。");
        if (hello[1] != SessionProtocol.Version)
        {
            await frames.WriteAsync(SessionProtocol.BuildReject(SessionProtocol.RejectVersion), cancellationToken).ConfigureAwait(false);
            return false;
        }
        SessionProtocol.Expect(hello, SessionProtocol.Hello, 3 + SessionProtocol.NonceSize);
        var kind = (SessionSecretKind)hello[2];
        if (!Enum.IsDefined(kind)) throw new SessionProtocolException("秘密の種類が正しくありません。");
        var guestNonce = hello.AsSpan(3).ToArray();

        byte[]? secretKey;
        lock (_gate) secretKey = kind == SessionSecretKind.Password ? _passwordKey : _inviteKey;
        // 決めていない秘密で来た場合も、同じ手順で断る（どちらが決まっているかを相手に知らせない）
        secretKey ??= RandomNumberGenerator.GetBytes(SessionProtocol.KeySize);

        var hostNonce = RandomNumberGenerator.GetBytes(SessionProtocol.NonceSize);
        await frames.WriteAsync(SessionProtocol.BuildChallenge(hostNonce, _salt), cancellationToken).ConfigureAwait(false);

        var proof = await frames.ReadAsync(cancellationToken).ConfigureAwait(false) ?? throw new EndOfStreamException();
        SessionProtocol.Expect(proof, SessionProtocol.Proof, 1 + SessionProtocol.MacSize);
        var keys = SessionProtocol.DeriveSessionKeys(secretKey, kind, guestNonce, hostNonce);
        if (!CryptographicOperations.FixedTimeEquals(proof.AsSpan(1), SessionProtocol.ProofFor(keys, SessionRole.Guest)))
        {
            AppLog.Info("セッション：パスワード（または接続コード）の違う接続を断りました。");
            await Task.Delay(WrongSecretDelay, cancellationToken).ConfigureAwait(false);
            await frames.WriteAsync(SessionProtocol.BuildReject(SessionProtocol.RejectWrongSecret), cancellationToken).ConfigureAwait(false);
            return false;
        }
        await frames.WriteAsync(SessionProtocol.BuildMac(SessionProtocol.Welcome, SessionProtocol.ProofFor(keys, SessionRole.Host)), cancellationToken).ConfigureAwait(false);
        frames.EnableEncryption(sendKey: keys.HostToGuest, receiveKey: keys.GuestToHost);
        if (kind == SessionSecretKind.InviteCode)
        {
            // 接続コードは 1 回限り
            lock (_gate)
            {
                _inviteKey = null;
                _inviteCode = null;
            }
        }
        return true;
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _passwordKey = null;
            _inviteKey = null;
        }
        _listener.Stop();
        _listener.Dispose();
    }
}

/// <summary>接続の設定：小さな知らせをすぐ送り、相手が黙って消えた（電源が切れたなど）ことにも 30 秒ほどで気づく。</summary>
internal static class SessionTcp
{
    public static void Configure(TcpClient client)
    {
        client.NoDelay = true;
        try
        {
            var socket = client.Client;
            socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveTime, 15);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveInterval, 5);
            socket.SetSocketOption(SocketOptionLevel.Tcp, SocketOptionName.TcpKeepAliveRetryCount, 3);
        }
        catch (Exception e) when (e is SocketException or PlatformNotSupportedException)
        {
            // 古い Windows では細かい指定ができない。既定の間隔で気づく
        }
    }
}
