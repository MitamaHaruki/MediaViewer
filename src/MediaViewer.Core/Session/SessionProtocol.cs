using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace MediaViewer.Core.Session;

/// <summary>相手から届いた中身が決まりに合わない（壊れている・改ざんされている・順番が違う）。</summary>
public sealed class SessionProtocolException(string message) : Exception(message);

/// <summary>接続を確かめるのに使う秘密の種類。</summary>
public enum SessionSecretKind : byte
{
    /// <summary>ホストが決めたパスワード（ゲストが手で入れる）。</summary>
    Password = 0,

    /// <summary>QR コードに入れた 1 回限りの接続コード。</summary>
    InviteCode = 1,
}

/// <summary>
/// やり取りの決まり（仕様決定事項 D30）。
/// <para>
/// 1. ゲスト → ホスト：Hello（版・秘密の種類・ゲストの乱数）<br/>
/// 2. ホスト → ゲスト：Challenge（ホストの乱数・塩）<br/>
/// 3. ゲスト → ホスト：Proof（秘密を知っていることの証明）。違えば Reject<br/>
/// 4. ホスト → ゲスト：Welcome（ホストも秘密を知っていることの証明）<br/>
/// 以後は、向きごとの鍵で AES-GCM により暗号化する（盗み見・書き換えを防ぐ）。
/// </para>
/// 鍵は、秘密（パスワードまたは接続コード）から PBKDF2 で作った鍵と、両方の乱数から HKDF で作る。
/// 秘密そのものは通信に流さない。
/// </summary>
internal static class SessionProtocol
{
    public const byte Version = 1;
    public const int NonceSize = 32;
    public const int SaltSize = 16;
    public const int MacSize = 32;
    public const int KeySize = 32;
    public const int TagSize = 16;
    public const int Pbkdf2Iterations = 100_000;

    /// <summary>ファイルの中身を送る 1 回分の大きさ。</summary>
    public const int ChunkSize = 64 * 1024;

    /// <summary>1 つの塊（フレーム）の中身の上限。これより大きいと言ってきたら壊れているとみなす。</summary>
    public const int MaxPayload = ChunkSize + 1024;

    /// <summary>ファイル名の長さの上限（UTF-8 のバイト数）。</summary>
    public const int MaxNameBytes = 1024;

    // ---- 種類（先頭の 1 バイト） ----
    public const byte Hello = 0x01;
    public const byte Challenge = 0x02;
    public const byte Proof = 0x03;
    public const byte Welcome = 0x04;
    public const byte Reject = 0x05;
    public const byte FileOffer = 0x10;
    public const byte FileData = 0x11;
    public const byte FileEnd = 0x12;
    public const byte FileResult = 0x13;
    public const byte FileAbort = 0x14;
    public const byte Bye = 0x20;

    // ---- Reject の理由 ----
    public const byte RejectWrongSecret = 1;
    public const byte RejectVersion = 2;

    public static byte[] DeriveSecretKey(string secret, ReadOnlySpan<byte> salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(secret), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, KeySize);

    public static SessionKeys DeriveSessionKeys(byte[] secretKey, SessionSecretKind kind, ReadOnlySpan<byte> guestNonce, ReadOnlySpan<byte> hostNonce)
    {
        Span<byte> salt = stackalloc byte[NonceSize * 2];
        guestNonce.CopyTo(salt);
        hostNonce.CopyTo(salt[NonceSize..]);
        var info = Encoding.ASCII.GetBytes("MediaViewer session v1 kind=" + (int)kind);
        var okm = HKDF.DeriveKey(HashAlgorithmName.SHA256, secretKey, KeySize * 3, salt.ToArray(), info);
        return new SessionKeys(okm[..KeySize], okm[KeySize..(KeySize * 2)], okm[(KeySize * 2)..]);
    }

    public static byte[] ProofFor(SessionKeys keys, SessionRole side) =>
        HMACSHA256.HashData(keys.ProofKey, Encoding.ASCII.GetBytes(side == SessionRole.Guest ? "guest-proof" : "host-proof"));

    // ---- 組み立て ----

    public static byte[] BuildHello(SessionSecretKind kind, ReadOnlySpan<byte> guestNonce)
    {
        var b = new byte[3 + NonceSize];
        b[0] = Hello;
        b[1] = Version;
        b[2] = (byte)kind;
        guestNonce.CopyTo(b.AsSpan(3));
        return b;
    }

    public static byte[] BuildChallenge(ReadOnlySpan<byte> hostNonce, ReadOnlySpan<byte> salt)
    {
        var b = new byte[1 + NonceSize + SaltSize];
        b[0] = Challenge;
        hostNonce.CopyTo(b.AsSpan(1));
        salt.CopyTo(b.AsSpan(1 + NonceSize));
        return b;
    }

    public static byte[] BuildMac(byte type, ReadOnlySpan<byte> mac)
    {
        var b = new byte[1 + MacSize];
        b[0] = type;
        mac.CopyTo(b.AsSpan(1));
        return b;
    }

    public static byte[] BuildReject(byte reason) => [Reject, reason];

    public static byte[] BuildFileOffer(uint id, long size, int index, int count, string name)
    {
        var nameBytes = Encoding.UTF8.GetBytes(name);
        if (nameBytes.Length > MaxNameBytes) throw new ArgumentException("ファイル名が長すぎます。", nameof(name));
        var b = new byte[1 + 4 + 8 + 4 + 4 + 2 + nameBytes.Length];
        var s = b.AsSpan();
        s[0] = FileOffer;
        BinaryPrimitives.WriteUInt32BigEndian(s[1..], id);
        BinaryPrimitives.WriteInt64BigEndian(s[5..], size);
        BinaryPrimitives.WriteInt32BigEndian(s[13..], index);
        BinaryPrimitives.WriteInt32BigEndian(s[17..], count);
        BinaryPrimitives.WriteUInt16BigEndian(s[21..], (ushort)nameBytes.Length);
        nameBytes.CopyTo(s[23..]);
        return b;
    }

    /// <summary>ファイルの中身の塊の頭（種類と番号、5 バイト）を書く。中身は続けて書く。</summary>
    public static void WriteFileDataHeader(Span<byte> destination, uint id)
    {
        destination[0] = FileData;
        BinaryPrimitives.WriteUInt32BigEndian(destination[1..], id);
    }

    public const int FileDataHeaderSize = 5;

    public static byte[] BuildIdOnly(byte type, uint id)
    {
        var b = new byte[5];
        b[0] = type;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), id);
        return b;
    }

    public static byte[] BuildFileResult(uint id, FileTransferResult result)
    {
        var b = new byte[6];
        b[0] = FileResult;
        BinaryPrimitives.WriteUInt32BigEndian(b.AsSpan(1), id);
        b[5] = (byte)result;
        return b;
    }

    public static byte[] BuildBye(SessionRole from) => [Bye, from == SessionRole.Host ? (byte)1 : (byte)2];

    // ---- 読み取り ----

    public static void Expect(byte[] frame, byte type, int length)
    {
        if (frame.Length == 0 || frame[0] != type || frame.Length != length)
            throw new SessionProtocolException($"思っていた種類（{type:X2}）と違うものが届きました。");
    }

    public static uint ReadId(byte[] frame)
    {
        if (frame.Length < 5) throw new SessionProtocolException("中身が短すぎます。");
        return BinaryPrimitives.ReadUInt32BigEndian(frame.AsSpan(1));
    }

    public static (uint Id, long Size, int Index, int Count, string Name) ParseFileOffer(byte[] frame)
    {
        if (frame.Length < 23) throw new SessionProtocolException("ファイルの知らせが短すぎます。");
        var s = frame.AsSpan();
        var id = BinaryPrimitives.ReadUInt32BigEndian(s[1..]);
        var size = BinaryPrimitives.ReadInt64BigEndian(s[5..]);
        var index = BinaryPrimitives.ReadInt32BigEndian(s[13..]);
        var count = BinaryPrimitives.ReadInt32BigEndian(s[17..]);
        var nameLength = BinaryPrimitives.ReadUInt16BigEndian(s[21..]);
        if (size < 0 || count is < 1 or > 100_000 || index < 1 || index > count || nameLength > MaxNameBytes || frame.Length != 23 + nameLength)
            throw new SessionProtocolException("ファイルの知らせの中身が正しくありません。");
        string name;
        try
        {
            name = new UTF8Encoding(false, true).GetString(s.Slice(23, nameLength));
        }
        catch (DecoderFallbackException)
        {
            throw new SessionProtocolException("ファイル名が正しい文字ではありません。");
        }
        return (id, size, index, count, name);
    }
}

internal sealed record SessionKeys(byte[] ProofKey, byte[] GuestToHost, byte[] HostToGuest);

/// <summary>
/// 塊（フレーム）単位の読み書き：先頭に中身の長さ（4 バイト）を付けて送る。
/// 暗号化を始めた後は、中身を AES-GCM で暗号化し、長さの部分も改ざんを確かめる対象に含める。
/// 塊ごとに番号を数えて暗号化に使うため、順番の入れ替え・繰り返し・抜き取りも見つけられる。
/// </summary>
internal sealed class FrameStream(Stream stream) : IDisposable
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private AesGcm? _send;
    private AesGcm? _receive;
    private ulong _sendCounter;
    private ulong _receiveCounter;

    public void EnableEncryption(byte[] sendKey, byte[] receiveKey)
    {
        _send = new AesGcm(sendKey, SessionProtocol.TagSize);
        _receive = new AesGcm(receiveKey, SessionProtocol.TagSize);
    }

    public async Task WriteAsync(ReadOnlyMemory<byte> payload, CancellationToken cancellationToken = default)
    {
        if (payload.Length is 0 or > SessionProtocol.MaxPayload) throw new ArgumentException("送る中身の大きさが正しくありません。", nameof(payload));
        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            byte[] buffer;
            if (_send is null)
            {
                buffer = new byte[4 + payload.Length];
                BinaryPrimitives.WriteInt32BigEndian(buffer, payload.Length);
                payload.Span.CopyTo(buffer.AsSpan(4));
            }
            else
            {
                var length = payload.Length + SessionProtocol.TagSize;
                buffer = new byte[4 + length];
                BinaryPrimitives.WriteInt32BigEndian(buffer, length);
                Span<byte> nonce = stackalloc byte[12];
                BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _sendCounter++);
                _send.Encrypt(nonce, payload.Span, buffer.AsSpan(4, payload.Length), buffer.AsSpan(4 + payload.Length), buffer.AsSpan(0, 4));
            }
            await stream.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>次の塊を読む。相手が区切りのよいところで通信を閉じたら null。</summary>
    public async Task<byte[]?> ReadAsync(CancellationToken cancellationToken = default)
    {
        var header = new byte[4];
        var read = await stream.ReadAtLeastAsync(header, 4, throwOnEndOfStream: false, cancellationToken).ConfigureAwait(false);
        if (read == 0) return null;
        if (read < 4) throw new EndOfStreamException("通信が途中で切れました。");
        var length = BinaryPrimitives.ReadInt32BigEndian(header);
        var overhead = _receive is null ? 0 : SessionProtocol.TagSize;
        if (length <= overhead || length > SessionProtocol.MaxPayload + overhead)
            throw new SessionProtocolException("届いた塊の大きさが正しくありません。");
        var body = new byte[length];
        await stream.ReadExactlyAsync(body, cancellationToken).ConfigureAwait(false);
        if (_receive is null) return body;
        var plain = new byte[length - SessionProtocol.TagSize];
        Span<byte> nonce = stackalloc byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce[4..], _receiveCounter++);
        try
        {
            _receive.Decrypt(nonce, body.AsSpan(0, plain.Length), body.AsSpan(plain.Length), plain, header);
        }
        catch (CryptographicException)
        {
            throw new SessionProtocolException("届いた中身を確かめられませんでした（壊れているか、書き換えられています）。");
        }
        return plain;
    }

    public void Dispose()
    {
        _send?.Dispose();
        _receive?.Dispose();
        stream.Dispose();
    }
}
