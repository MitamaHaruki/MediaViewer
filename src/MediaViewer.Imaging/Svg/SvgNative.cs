using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace MediaViewer.Imaging.Svg;

/// <summary>
/// SVG の描画用 DLL（mvsvg.dll、native/mvsvg）の入口。resvg で SVG を解釈し、CPU で描画する。
/// 画素は RGBA（アルファ乗算済み）で返るため、Direct2D・WIC へ渡す前に BGRA へ並べ替える（<see cref="SvgDocument"/>）。
/// </summary>
internal static unsafe partial class SvgNative
{
    private const string Library = "mvsvg";

    /// <summary>このアプリが想定する DLL の入口の版（native/mvsvg/src/lib.rs の API_VERSION）。</summary>
    public const uint ExpectedApiVersion = 1;

    public const int Ok = 0;
    public const int ErrorArgument = 1;
    public const int ErrorParse = 2;
    public const int ErrorSize = 3;
    public const int ErrorTooManyElements = 4;
    public const int ErrorSvgz = 5;
    public const int ErrorInternal = 6;

    [LibraryImport(Library, EntryPoint = "mvsvg_api_version")]
    public static partial uint ApiVersion();

    [LibraryImport(Library, EntryPoint = "mvsvg_parse")]
    public static partial int Parse(byte* data, nuint length, char* resourcesDir, nuint resourcesDirLength,
        out nint tree, out float width, out float height);

    [LibraryImport(Library, EntryPoint = "mvsvg_render")]
    public static partial int Render(SvgTreeHandle tree, float* transform, uint width, uint height, byte* pixels, nuint pixelsLength);

    [LibraryImport(Library, EntryPoint = "mvsvg_free")]
    public static partial void Free(nint tree);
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
