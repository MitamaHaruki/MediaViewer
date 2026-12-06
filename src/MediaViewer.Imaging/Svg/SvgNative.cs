using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MediaViewer.Imaging.Svg;

/// <summary>
/// SVG 用の DLL（mvsvg.dll、native/mvsvg）の入口。resvg で SVG を解釈し、CPU で描画する。
/// 画素は RGBA（アルファ乗算済み）で返るため、Direct2D・WIC へ渡す前に BGRA へ並べ替える（<see cref="SvgDocument"/>）。
/// vtracer で画像の輪郭をなぞって SVG にする入口もある（<see cref="SvgTracer"/>）。
/// </summary>
internal static unsafe partial class SvgNative
{
    private const string Library = "mvsvg";

    /// <summary>このアプリが想定する DLL の入口の版（native/mvsvg/src/lib.rs の API_VERSION）。</summary>
    public const uint ExpectedApiVersion = 2;

    public const int Ok = 0;
    public const int ErrorArgument = 1;
    public const int ErrorParse = 2;
    public const int ErrorSize = 3;
    public const int ErrorTooManyElements = 4;
    public const int ErrorSvgz = 5;
    public const int ErrorInternal = 6;
    public const int ErrorCancelled = 7;

    [LibraryImport(Library, EntryPoint = "mvsvg_api_version")]
    public static partial uint ApiVersion();

    [LibraryImport(Library, EntryPoint = "mvsvg_parse")]
    public static partial int Parse(byte* data, nuint length, char* resourcesDir, nuint resourcesDirLength,
        out nint tree, out float width, out float height);

    [LibraryImport(Library, EntryPoint = "mvsvg_render")]
    public static partial int Render(SvgTreeHandle tree, float* transform, uint width, uint height, byte* pixels, nuint pixelsLength);

    [LibraryImport(Library, EntryPoint = "mvsvg_free")]
    public static partial void Free(nint tree);

    /// <summary>
    /// 画素（sRGB、R・G・B・A の順、アルファは乗算していない値）の輪郭をなぞって SVG（UTF-8）を作る。
    /// cancel が 0 以外になると途中でやめ、progress に進み具合（0～1000）を書く。結果は <see cref="FreeBytes"/> で解放する。
    /// </summary>
    [LibraryImport(Library, EntryPoint = "mvsvg_trace")]
    public static partial int Trace(byte* rgba, nuint length, uint width, uint height, int preset, uint svgWidth, uint svgHeight,
        int* cancel, int* progress, out nint svg, out nuint svgLength);

    [LibraryImport(Library, EntryPoint = "mvsvg_free_bytes")]
    public static partial void FreeBytes(nint data, nuint length);
}

/// <summary>mvsvg.dll が作った描画用の木。描画中に解放されないよう、参照の数を数えて管理する。</summary>
internal sealed class SvgTreeHandle : SafeHandleZeroOrMinusOneIsInvalid
{
    public SvgTreeHandle() : base(ownsHandle: true)
    {
    }

    public SvgTreeHandle(nint tree) : base(ownsHandle: true) => SetHandle(tree);

    protected override bool ReleaseHandle()
    {
        SvgNative.Free(handle);
        return true;
    }
}
