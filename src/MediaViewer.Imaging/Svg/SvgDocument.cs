using System.Numerics;
using System.Runtime.InteropServices;

namespace MediaViewer.Imaging.Svg;

/// <summary>SVG を開けない・描けないときの例外。Message は利用者にそのまま見せられる日本語。</summary>
public sealed class SvgException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// 解釈済みの SVG。大きさ（px）を持ち、任意の倍率・範囲を画素へ描ける（拡大しても粗くならない）。
/// 描画は CPU（resvg）で行い、結果は BGRA・アルファ乗算済み（Direct2D・WIC の B8G8R8A8 / 32bppPBGRA と同じ並び）。
/// 複数のスレッドから使ってよい（描画は1つずつ順に行う）。
/// </summary>
public sealed class SvgDocument : IDisposable
{
    /// <summary>読み込む SVG ファイルの大きさの上限（バイト）。極端に大きいファイルでメモリを使い果たさないため。</summary>
    public const long MaxFileBytes = 256L * 1024 * 1024;

    private static readonly Lazy<string?> UnavailableReason = new(CheckLibrary);

    private readonly SvgTreeHandle _tree;
    private readonly object _renderGate = new();

    private SvgDocument(SvgTreeHandle tree, float width, float height, bool hasText)
    {
        _tree = tree;
        Width = width;
        Height = height;
        HasText = hasText;
    }

    /// <summary>文字（text 要素）を含むか。文字は PC にあるフォントで描くため、変換の前に知らせるのに使う。</summary>
    public bool HasText { get; }

    /// <summary>SVG の幅（px。viewBox・単位を解決した値）。</summary>
    public float Width { get; }

    /// <summary>SVG の高さ（px）。</summary>
    public float Height { get; }

    /// <summary>SVG・SVGZ の拡張子か。</summary>
    public static bool IsSvgPath(string path)
    {
        var ext = Path.GetExtension(path);
        return ext.Equals(".svg", StringComparison.OrdinalIgnoreCase) || ext.Equals(".svgz", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>SVG の描画部品（mvsvg.dll）が使えるか。</summary>
    public static bool IsAvailable => UnavailableReason.Value is null;

    /// <summary>倍率 scale で描いたときの画素数（端数は切り上げ）。</summary>
    public (int Width, int Height) PixelSize(double scale) => (ScaledPixels(Width, scale), ScaledPixels(Height, scale));

    /// <summary>長さ length（px）を scale 倍した画素数。端数は切り上げる（誤差で 1 画素増えないよう、ごくわずかな端数は切り捨てる）。</summary>
    public static int ScaledPixels(double length, double scale) =>
        (int)Math.Clamp(Math.Ceiling(length * scale - 1e-4), 1, int.MaxValue);

    /// <summary>SVG・SVGZ のファイルを読み込む。外部の画像は、このファイルのフォルダからの相対的な場所だけを読む。</summary>
    public static SvgDocument Load(string path, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        byte[] data;
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 4096))
        {
            if (stream.Length > MaxFileBytes)
            {
                throw new SvgException($"SVG ファイルが大きすぎます（{stream.Length / 1024 / 1024:N0} MB。上限は {MaxFileBytes / 1024 / 1024} MB）。");
            }
            data = new byte[stream.Length];
            stream.ReadExactly(data);
        }
        cancellationToken.ThrowIfCancellationRequested();
        return Parse(data, Path.GetDirectoryName(Path.GetFullPath(path)));
    }

    /// <summary>メモリ上の SVG を読み込む。resourcesDirectory が null なら外部の画像は読まない。</summary>
    public static unsafe SvgDocument Parse(ReadOnlySpan<byte> data, string? resourcesDirectory)
    {
        EnsureAvailable();
        if (data.IsEmpty) throw new SvgException("SVG ファイルが空です。");
        int code;
        nint tree;
        float width, height;
        fixed (byte* bytes = data)
        fixed (char* dir = resourcesDirectory)
        {
            code = SvgNative.Parse(bytes, (nuint)data.Length, dir, (nuint)(resourcesDirectory?.Length ?? 0), out tree, out width, out height);
        }
        if (code != SvgNative.Ok) throw new SvgException(Describe(code));
        var handle = new SvgTreeHandle(tree);
        if (!(width > 0 && height > 0 && float.IsFinite(width) && float.IsFinite(height)))
        {
            handle.Dispose();
            throw new SvgException(Describe(SvgNative.ErrorSize));
        }
        bool hasText;
        try
        {
            hasText = ContainsText(data);
        }
        catch (InvalidDataException)
        {
            hasText = false;
        }
        return new SvgDocument(handle, width, height, hasText);
    }

    /// <summary>SVG のデータ（SVGZ なら展開して）に text 要素の開始タグがあるか。</summary>
    internal static bool ContainsText(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2 || data[0] != 0x1F || data[1] != 0x8B) return HasTextTag(data);

        // SVGZ：少しずつ展開しながら探す（つなぎ目をまたぐタグも見つかるよう、前の末尾を残す）
        using var gzip = new System.IO.Compression.GZipStream(new MemoryStream(data.ToArray(), writable: false),
            System.IO.Compression.CompressionMode.Decompress);
        const int keep = 16;
        var buffer = new byte[64 * 1024 + keep];
        var carried = 0;
        long total = 0;
        int read;
        while ((read = gzip.Read(buffer, carried, buffer.Length - carried)) > 0)
        {
            var length = carried + read;
            if (HasTextTag(buffer.AsSpan(0, length))) return true;
            total += read;
            if (total > MaxFileBytes) return false;
            carried = Math.Min(keep, length);
            buffer.AsSpan(length - carried, carried).CopyTo(buffer);
        }
        return false;
    }

    private static bool HasTextTag(ReadOnlySpan<byte> data) =>
        data.IndexOf("<text"u8) >= 0 || data.IndexOf("<svg:text"u8) >= 0;

    /// <summary>
    /// SVG を BGRA（アルファ乗算済み）の画素へ描く。pixels は width×height×4 バイトで、0（透明）で埋めておくこと。
    /// svgToPixels は SVG の座標（px）→ 画素の座標 の変換（拡大・平行移動）。
    /// </summary>
    public unsafe void Render(Span<byte> pixels, int width, int height, Matrix3x2 svgToPixels)
    {
        if (width <= 0 || height <= 0 || pixels.Length != checked(width * height * 4))
        {
            throw new ArgumentException("描画先の大きさが正しくありません。", nameof(pixels));
        }
        fixed (byte* p = pixels)
        {
            Render(p, width, height, svgToPixels);
        }
    }

    /// <summary><see cref="Render(Span{byte}, int, int, Matrix3x2)"/> の、確保済みの領域（width×height×4 バイト、0 埋め）へ描く版。</summary>
    public unsafe void Render(byte* pixels, int width, int height, Matrix3x2 svgToPixels)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(height);
        var length = (nuint)width * (nuint)height * 4;
        var t = stackalloc float[6] { svgToPixels.M11, svgToPixels.M12, svgToPixels.M21, svgToPixels.M22, svgToPixels.M31, svgToPixels.M32 };
        int code;
        lock (_renderGate)
        {
            ObjectDisposedException.ThrowIf(_tree.IsClosed, this);
            code = SvgNative.Render(_tree, t, (uint)width, (uint)height, pixels, length);
        }
        if (code != SvgNative.Ok) throw new SvgException(Describe(code));
        RgbaToBgra(new Span<uint>(pixels, checked(width * height)));
    }

    /// <summary>
    /// resvg の RGBA（メモリ上の並びが R, G, B, A）を、Direct2D・WIC の BGRA（B, G, R, A）へ並べ替える。
    /// 1画素を 32bit の数として読むと（リトルエンディアン）R が下位、B が上から2番目のため、その2つを入れ替える。
    /// </summary>
    internal static void RgbaToBgra(Span<uint> pixels)
    {
        var i = 0;
        if (Vector.IsHardwareAccelerated && pixels.Length >= Vector<uint>.Count)
        {
            var keep = new Vector<uint>(0xFF00FF00u);
            var low = new Vector<uint>(0x000000FFu);
            var vectors = MemoryMarshal.Cast<uint, Vector<uint>>(pixels);
            for (var v = 0; v < vectors.Length; v++)
            {
                var p = vectors[v];
                vectors[v] = (p & keep) | ((p >> 16) & low) | ((p & low) << 16);
            }
            i = vectors.Length * Vector<uint>.Count;
        }
        for (; i < pixels.Length; i++)
        {
            var p = pixels[i];
            pixels[i] = (p & 0xFF00FF00u) | ((p >> 16) & 0xFFu) | ((p & 0xFFu) << 16);
        }
    }

    /// <summary>
    /// 解放する。別のスレッドで描画中でも待たない（描画中の木は、その描画が終わってから解放される。SafeHandle の参照の数による）。
    /// </summary>
    public void Dispose() => _tree.Dispose();

    /// <summary>描画部品が使えないなら、理由を添えて <see cref="SvgException"/> を投げる。</summary>
    public static void EnsureAvailable()
    {
        if (UnavailableReason.Value is { } reason) throw new SvgException(reason);
    }

    private static string? CheckLibrary()
    {
        try
        {
            var version = SvgNative.ApiVersion();
            return version == SvgNative.ExpectedApiVersion
                ? null
                : $"SVG の描画部品（mvsvg.dll）の版が合いません（{version}、必要なのは {SvgNative.ExpectedApiVersion}）。アプリを入れ直してください。";
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            return "SVG の描画部品（mvsvg.dll）が見つかりません。アプリを入れ直してください。";
        }
    }

    private static string Describe(int code) => code switch
    {
        SvgNative.ErrorParse => "SVG として読めませんでした（書き方に誤りがあるか、SVG ではないファイルです）。",
        SvgNative.ErrorSize => "SVG の大きさ（width・height・viewBox）が正しくありません。",
        SvgNative.ErrorTooManyElements => "SVG の要素が多すぎるため開けません。",
        SvgNative.ErrorSvgz => "SVGZ（圧縮された SVG）を展開できませんでした。ファイルが壊れている可能性があります。",
        SvgNative.ErrorInternal => "SVG の描画中に問題が起きました。",
        _ => $"SVG を描画できませんでした（エラー {code}）。",
    };
}
