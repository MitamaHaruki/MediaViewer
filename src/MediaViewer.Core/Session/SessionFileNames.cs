namespace MediaViewer.Core.Session;

/// <summary>相手から届いたファイル名を、この PC で安全に使える名前にする。受け取り中の一時ファイルの場所も決める。</summary>
public static class SessionFileNames
{
    private const int MaxNameLength = 150;
    private const string Fallback = "受信したファイル";

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>受け取り中のファイルを置くフォルダ（ユーザーの一時フォルダの中）。</summary>
    public static string TempFolder { get; } = Path.Combine(Path.GetTempPath(), "MediaViewer", "Session");

    /// <summary>
    /// フォルダの部分を外し、使えない文字を「_」にし、末尾の点・空白を外し、予約された名前（CON など）を避け、長すぎれば縮める。
    /// 拡張子は残す（保存の画面の種類と、受け取ってよい種類かの判定に使う）。
    /// </summary>
    public static string Sanitize(string? name)
    {
        name ??= "";
        var slash = name.LastIndexOfAny(['/', '\\']);
        if (slash >= 0) name = name[(slash + 1)..];
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => c < 0x20 || invalid.Contains(c) ? '_' : c).ToArray();
        name = new string(chars).Trim().TrimEnd('.', ' ');
        var extension = Path.GetExtension(name);
        var stem = Path.GetFileNameWithoutExtension(name).Trim();
        if (stem.Length == 0 || stem.All(c => c == '.')) stem = Fallback;
        if (ReservedNames.Contains(stem.Split('.')[0])) stem = "_" + stem;
        if (extension.Length > 16) extension = "";
        if (stem.Length + extension.Length > MaxNameLength) stem = stem[..Math.Max(1, MaxNameLength - extension.Length)];
        return stem + extension;
    }

    /// <summary>受け取り中のファイルの一時ファイルの場所（重ならない名前。拡張子は届いた名前のもの）。</summary>
    public static string NewTempPath(string name)
    {
        Directory.CreateDirectory(TempFolder);
        return Path.Combine(TempFolder, $"{Guid.NewGuid():N}{Path.GetExtension(name)}.part");
    }

    /// <summary>前に終わり方がおかしかったとき（アプリが落ちたなど）に残った、1 日より古い一時ファイルを消す。</summary>
    public static void CleanOldTempFiles()
    {
        try
        {
            if (!Directory.Exists(TempFolder)) return;
            foreach (var file in new DirectoryInfo(TempFolder).EnumerateFiles("*.part"))
            {
                if (file.LastWriteTimeUtc > DateTime.UtcNow.AddDays(-1)) continue;
                try
                {
                    file.Delete();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }
}
