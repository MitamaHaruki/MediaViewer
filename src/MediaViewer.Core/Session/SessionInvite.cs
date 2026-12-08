using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;

namespace MediaViewer.Core.Session;

/// <summary>
/// 接続用の QR コードに入れる中身（仕様決定事項 D30）：ホストのアドレス・ポート番号と、1回限りの接続コード。
/// パスワードは入れない。「QR作成」のたびにコードを作り直し、前の QR コードでは接続できなくする。
/// 書式は <c>MVS1/コード/ポート/アドレス+アドレス</c>。QR コードの英数字モード（大文字・数字・<c>/+.</c>）だけで
/// 書けるようにして、コードを小さくする。
/// </summary>
public sealed record SessionInvite(string Code, int Port, IReadOnlyList<IPAddress> Addresses)
{
    private const string Prefix = "MVS1/";
    private const int CodeBytes = 16;
    private const int MaxAddresses = 8;
    private const int MaxLength = 256;

    /// <summary>1回限りの接続コード（16 バイトの乱数を 32 文字の大文字の 16 進数にしたもの）を作る。</summary>
    public static string NewCode() => Convert.ToHexString(RandomNumberGenerator.GetBytes(CodeBytes));

    public string Format() =>
        $"{Prefix}{Code}/{Port}/{string.Join('+', Addresses.Select(a => a.ToString()))}";

    /// <summary>
    /// カメラで読んだ文字を確かめて読む。ほかのアプリの QR コードや壊れた中身は受け付けない
    /// （読んだ文字は信用できない入力として扱う）。
    /// </summary>
    public static bool TryParse(string? text, out SessionInvite invite)
    {
        invite = null!;
        if (text is null || text.Length > MaxLength || !text.StartsWith(Prefix, StringComparison.Ordinal)) return false;
        var parts = text[Prefix.Length..].Split('/');
        if (parts.Length != 3) return false;
        var code = parts[0];
        if (code.Length != CodeBytes * 2 || !code.All(char.IsAsciiHexDigitUpper)) return false;
        if (!int.TryParse(parts[1], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535) return false;
        var addresses = new List<IPAddress>();
        foreach (var part in parts[2].Split('+'))
        {
            if (!IsDottedIPv4(part) || !IPAddress.TryParse(part, out var address)) return false;
            addresses.Add(address);
        }
        if (addresses.Count is 0 or > MaxAddresses) return false;
        invite = new SessionInvite(code, port, addresses);
        return true;
    }

    /// <summary>「数字.数字.数字.数字」の形だけを IPv4 のアドレスとして認める（IPAddress.TryParse は「1」なども受け付けるため）。</summary>
    internal static bool IsDottedIPv4(string text)
    {
        var parts = text.Split('.');
        return parts.Length == 4 && parts.All(p => p.Length is >= 1 and <= 3 && p.All(char.IsAsciiDigit) && int.Parse(p) <= 255);
    }
}

/// <summary>ゲストが入れたホストのアドレス（「192.168.1.10」または「192.168.1.10:52530」）を読む。</summary>
public static class SessionAddress
{
    public static bool TryParse(string? text, out IPEndPoint endpoint)
    {
        endpoint = null!;
        text = text?.Trim();
        if (string.IsNullOrEmpty(text)) return false;
        var host = text;
        var port = SessionDefaults.Port;
        var colon = text.IndexOf(':');
        if (colon >= 0)
        {
            host = text[..colon];
            if (!int.TryParse(text[(colon + 1)..], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535) return false;
        }
        if (!SessionInvite.IsDottedIPv4(host) || !IPAddress.TryParse(host, out var address) || address.AddressFamily != AddressFamily.InterNetwork) return false;
        endpoint = new IPEndPoint(address, port);
        return true;
    }

    /// <summary>画面に出すアドレス。既定のポートなら番号を付けない。</summary>
    public static string Display(IPAddress address, int port) =>
        port == SessionDefaults.Port ? address.ToString() : $"{address}:{port}";
}

public static class SessionDefaults
{
    /// <summary>
    /// ホストが受け付ける既定のポート番号。使われていれば、続く番号を順に試す。
    /// Windows が外への接続に一時的に使う範囲（49152～65535）の外から選ぶ（その範囲だと、ほかの接続とぶつかりやすいため）。
    /// </summary>
    public const int Port = 38452;

    /// <summary>既定のポートが使われていたときに試す数（同じ PC で複数のウィンドウがホストになる場合など）。</summary>
    public const int PortAttempts = 10;

    /// <summary>ホストのパスワードの最小の長さ。</summary>
    public const int MinPasswordLength = 4;
}
