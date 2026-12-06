namespace MediaViewer.Imaging.Svg;

/// <summary>輪郭のなぞり方（mvsvg.dll の MVSVG_TRACE_*）。</summary>
internal enum SvgTracePreset
{
    /// <summary>イラスト・図向け（色の数を多めに残す）。</summary>
    Illustration = 0,

    /// <summary>写真向け（細かい点を省き、色の段階をまとめる）。</summary>
    Photo = 1,

    /// <summary>白と黒の2色（透明な部分は白として扱う）。</summary>
    Monochrome = 2,
}

/// <summary>
/// 画像の輪郭をなぞって図形にし、SVG を作る（仕様決定事項 D25。mvsvg.dll の vtracer）。
/// 処理は呼び出したスレッドで行い、終わるまで戻らない（裏のスレッドから呼ぶこと）。中断と進み具合の報告に対応する。
/// </summary>
internal static class SvgTracer
{
    /// <summary>進み具合を見に行く間隔。</summary>
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(100);

    /// <summary>
    /// rgba（width×height×4 バイト、sRGB、R・G・B・A の順、アルファは乗算していない値）をなぞり、SVG（UTF-8）を返す。
    /// svgWidth・svgHeight は SVG に書く表示の大きさ（なぞる画像を縮小した場合も、元の大きさで表示されるようにする）。
    /// progress には 0～1 を報告する。中断されたら <see cref="OperationCanceledException"/>。
    /// </summary>
    public static unsafe byte[] Trace(ReadOnlySpan<byte> rgba, int width, int height, SvgTracePreset preset, int svgWidth, int svgHeight,
        IProgress<double>? progress, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(svgWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(svgHeight);
        if (rgba.Length != checked(width * height * 4)) throw new ArgumentException("画素の大きさが正しくありません。", nameof(rgba));
        SvgDocument.EnsureAvailable();
        cancellationToken.ThrowIfCancellationRequested();

        // [0]：やめる印、[1]：進み具合。DLL が別のスレッドから読み書きするため、動かない（固定した）領域に置く。
        // 管理された配列なので、呼び出しの後に遅れて動く中断・進み具合の処理が触れても安全。
        var shared = GC.AllocateArray<int>(2, pinned: true);
        using var registration = cancellationToken.Register(() => Volatile.Write(ref shared[0], 1));
        using var timer = progress is null
            ? null
            : new Timer(_ => progress.Report(Math.Clamp(Volatile.Read(ref shared[1]) / 1000.0, 0, 1)), null, ProgressInterval, ProgressInterval);

        int code;
        nint svg;
        nuint length;
        fixed (byte* pixels = rgba)
        fixed (int* flags = shared)
        {
            code = SvgNative.Trace(pixels, (nuint)rgba.Length, (uint)width, (uint)height, (int)preset, (uint)svgWidth, (uint)svgHeight,
                flags, flags + 1, out svg, out length);
        }
        if (code == SvgNative.ErrorCancelled) throw new OperationCanceledException(cancellationToken);
        if (code != SvgNative.Ok)
        {
            throw new SvgException(code == SvgNative.ErrorInternal
                ? "輪郭をなぞる途中で問題が起きました。"
                : $"輪郭をなぞれませんでした（エラー {code}）。");
        }
        try
        {
            return new ReadOnlySpan<byte>((void*)svg, checked((int)length)).ToArray();
        }
        finally
        {
            SvgNative.FreeBytes(svg, length);
        }
    }
}
