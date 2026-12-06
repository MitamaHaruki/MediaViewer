using Microsoft.UI.Input;
using Microsoft.UI.Xaml.Controls;

namespace MediaViewer.App;

/// <summary>
/// トリミングの編集の層（仕様決定事項 D27）。マウスの形（つまみの上では大きさを変える矢印など）を変えられるようにした Grid。
/// WinUI ではマウスの形の設定（ProtectedCursor）が派生クラスからしか使えないため、この層だけ専用のクラスにしている。
/// </summary>
public sealed partial class CropSurface : Grid
{
    private InputSystemCursorShape? _shape;

    /// <summary>マウスの形を変える。同じ形なら何もしない。</summary>
    public void SetCursor(InputSystemCursorShape shape)
    {
        if (_shape == shape) return;
        _shape = shape;
        ProtectedCursor = InputSystemCursor.Create(shape);
    }
}
