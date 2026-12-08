using System.Security.Cryptography;

namespace MediaViewer.Core.Session;

/// <summary>
/// ホストのパスワードの自動生成（仕様決定事項 D31）。
/// ゲストの PC で打ち込むので、見間違えやすい文字（0 と o、1 と l と i）を除いた小文字の英字と数字だけで作る。
/// </summary>
public static class SessionPassword
{
    /// <summary>使う文字（31 種類）。</summary>
    public const string Characters = "abcdefghjkmnpqrstuvwxyz23456789";

    /// <summary>作るパスワードの長さ。31 種類の 8 文字で、約 8,500 億通り（約 40 ビット）。</summary>
    public const int Length = 8;

    /// <summary>暗号に使える乱数で、新しいパスワードを作る。</summary>
    public static string Generate() => RandomNumberGenerator.GetString(Characters, Length);
}
