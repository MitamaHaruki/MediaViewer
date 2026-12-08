namespace MediaViewer.App.SelfTest;

/// <summary>
/// 自己試験の起動引数。<c>MediaViewer.exe --self-test 出力先 [--only crop,convert,session] [--monitor top-right]</c>
/// </summary>
/// <param name="Folder">結果（self-test.txt）・画面写真・試験用の画像を置くフォルダ。設定ファイルもこの中に作る。</param>
/// <param name="Only">行う試験のまとまり（空ならすべて）。</param>
/// <param name="Monitor">窓を出す画面（primary・top-right・top-left・bottom-right・bottom-left。null なら Windows に任せる）。</param>
internal sealed record SelfTestOptions(string Folder, IReadOnlyList<string> Only, string? Monitor)
{
    public const string Argument = "--self-test";

    public static readonly string[] Monitors = ["primary", "top-right", "top-left", "bottom-right", "bottom-left"];

    public static bool IsRequested(IReadOnlyList<string> args) => args.Contains(Argument);

    /// <summary>引数を読む。読めなければ error に理由を入れて null を返す。</summary>
    public static SelfTestOptions? Parse(IReadOnlyList<string> args, out string? error)
    {
        string? folder = null;
        string? monitor = null;
        var only = new List<string>();
        error = null;
        for (var i = 0; i < args.Count; i++)
        {
            var value = i + 1 < args.Count && !args[i + 1].StartsWith("--", StringComparison.Ordinal) ? args[i + 1] : null;
            switch (args[i])
            {
                case Argument:
                    folder = value;
                    break;
                case "--only":
                    only.AddRange((value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                    break;
                case "--monitor":
                    monitor = value;
                    break;
                default:
                    continue;
            }
            if (value is not null) i++;
        }
        if (string.IsNullOrWhiteSpace(folder))
        {
            error = "自己試験の出力先のフォルダを指定してください（--self-test フォルダ）。";
            return null;
        }
        if (monitor is not null && !Monitors.Contains(monitor))
        {
            error = $"--monitor には {string.Join("・", Monitors)} のどれかを指定してください。";
            return null;
        }
        return new SelfTestOptions(Path.GetFullPath(folder), only, monitor);
    }
}
