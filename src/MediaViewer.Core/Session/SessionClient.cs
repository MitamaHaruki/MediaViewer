using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using MediaViewer.Core.Diagnostics;

namespace MediaViewer.Core.Session;

/// <summary>ゲストが接続できなかった理由。</summary>
public enum SessionConnectError
{
    /// <summary>相手に届かない（受付をしていない・アドレスが違う・ファイアウォールで止められた）。</summary>
    Unreachable,

    /// <summary>パスワード（または QR コードの接続コード）が違う。</summary>
    WrongSecret,

    /// <summary>相手のアプリの版が違い、やり取りの決まりが合わない。</summary>
    VersionMismatch,

    /// <summary>時間内に応えがない。</summary>
    Timeout,

    /// <summary>相手から届いた中身が正しくない。</summary>
    ProtocolError,
}

public sealed class SessionConnectException(SessionConnectError error, string message, Exception? inner = null) : Exception(message, inner)
{
    public SessionConnectError Error { get; } = error;
}

/// <summary>ゲストとしてホストへ接続する（仕様決定事項 D30）。</summary>
public static class SessionClient
{
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan HandshakeTimeout = TimeSpan.FromSeconds(15);

    public static async Task<SessionConnection> ConnectAsync(IPEndPoint endpoint, SessionSecretKind kind, string secret, CancellationToken cancellationToken)
    {
        var client = new TcpClient(AddressFamily.InterNetwork);
        FrameStream? frames = null;
        var ok = false;
        try
        {
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(ConnectTimeout);
                try
                {
                    await client.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new SessionConnectException(SessionConnectError.Unreachable, "ホストに届きませんでした（時間切れ）。");
                }
                catch (SocketException e)
                {
                    throw new SessionConnectException(SessionConnectError.Unreachable, "ホストに届きませんでした。", e);
                }
            }
            SessionTcp.Configure(client);
            frames = new FrameStream(client.GetStream());
            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken))
            {
                timeout.CancelAfter(HandshakeTimeout);
                try
                {
                    await HandshakeAsync(frames, kind, secret, timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    throw new SessionConnectException(SessionConnectError.Timeout, "ホストから時間内に応えがありませんでした。");
                }
                catch (Exception e) when (e is IOException or SocketException or EndOfStreamException)
                {
                    // ほかのゲストとつながった直後など、確かめの途中でホストが切った
                    throw new SessionConnectException(SessionConnectError.Unreachable, "確かめの途中でホストとの通信が切れました。", e);
                }
                catch (SessionProtocolException e)
                {
                    throw new SessionConnectException(SessionConnectError.ProtocolError, e.Message, e);
                }
            }
            ok = true;
            AppLog.Info("セッション：ホストとつながりました。");
            return new SessionConnection(SessionRole.Guest, client, frames);
        }
        finally
        {
            if (!ok)
            {
                frames?.Dispose();
                client.Dispose();
            }
        }
    }

    private static async Task HandshakeAsync(FrameStream frames, SessionSecretKind kind, string secret, CancellationToken cancellationToken)
    {
        var guestNonce = RandomNumberGenerator.GetBytes(SessionProtocol.NonceSize);
        await frames.WriteAsync(SessionProtocol.BuildHello(kind, guestNonce), cancellationToken).ConfigureAwait(false);

        var challenge = await frames.ReadAsync(cancellationToken).ConfigureAwait(false) ?? throw new EndOfStreamException();
        ThrowIfRejected(challenge);
        SessionProtocol.Expect(challenge, SessionProtocol.Challenge, 1 + SessionProtocol.NonceSize + SessionProtocol.SaltSize);
        var hostNonce = challenge.AsSpan(1, SessionProtocol.NonceSize).ToArray();
        var salt = challenge.AsSpan(1 + SessionProtocol.NonceSize).ToArray();

        var secretKey = await Task.Run(() => SessionProtocol.DeriveSecretKey(secret, salt), cancellationToken).ConfigureAwait(false);
        var keys = SessionProtocol.DeriveSessionKeys(secretKey, kind, guestNonce, hostNonce);
        await frames.WriteAsync(SessionProtocol.BuildMac(SessionProtocol.Proof, SessionProtocol.ProofFor(keys, SessionRole.Guest)), cancellationToken).ConfigureAwait(false);

        var welcome = await frames.ReadAsync(cancellationToken).ConfigureAwait(false) ?? throw new EndOfStreamException();
        ThrowIfRejected(welcome);
        SessionProtocol.Expect(welcome, SessionProtocol.Welcome, 1 + SessionProtocol.MacSize);
        // ホストも同じ秘密を知っていることを確かめる（なりすましたホストにはファイルを送らない）
        if (!CryptographicOperations.FixedTimeEquals(welcome.AsSpan(1), SessionProtocol.ProofFor(keys, SessionRole.Host)))
            throw new SessionProtocolException("ホストの証明が正しくありません。");
        frames.EnableEncryption(sendKey: keys.GuestToHost, receiveKey: keys.HostToGuest);
    }

    private static void ThrowIfRejected(byte[] frame)
    {
        if (frame.Length != 2 || frame[0] != SessionProtocol.Reject) return;
        throw frame[1] == SessionProtocol.RejectVersion
            ? new SessionConnectException(SessionConnectError.VersionMismatch, "ホストのアプリの版が違うため、接続できません。")
            : new SessionConnectException(SessionConnectError.WrongSecret, "パスワードが違います。");
    }
}
