using System.Numerics;
using MediaViewer.Imaging.Color;
using MediaViewer.Imaging.Graphics;
using Vortice.DCommon;
using Vortice.Direct2D1;
using Vortice.DXGI;
using Vortice.Mathematics;
using AlphaMode = Vortice.DXGI.AlphaMode;
using RawRectF = Vortice.RawRectF;

namespace MediaViewer.Imaging.Rendering;

/// <summary>
/// 画像・動画フレームを、色変換したうえで FP16 scRGB のスワップチェーンへ描画する。
/// 画像と動画は同じ描画経路・同じ表示変換（倍率・位置）を使う。
/// UIスレッドと動画フレームのスレッドから呼ばれるため、全操作をロックで直列化する。
/// </summary>
public sealed class ContentRenderer : IDisposable
{
    private const Format SwapChainFormat = Format.R16G16B16A16_Float;

    /// <summary>背景色（sRGB 0x10,0x10,0x10）を線形化した値。</summary>
    private const float BackgroundLinear = 0.0052f;

    private readonly object _gate = new();
    private readonly GraphicsDevice _device;
    private readonly ID2D1DeviceContext5 _ctx;

    private IDXGISwapChain1? _swapChain;
    private ID2D1Bitmap1? _target;
    private int _width;
    private int _height;

    private ID2D1Image? _source;
    private SourceColor _sourceColor = SourceColor.Srgb;
    private Matrix3x2 _upright = Matrix3x2.Identity;
    private float _uprightScale = 1f;
    private bool _isVector;
    private ColorPipeline? _pipeline;
    private DisplayColorInfo _display = DisplayColorInfo.FallbackSrgb;

    // SVG の拡大時：見えている範囲を画面の解像度で描き直した画像（詳細）を、土台の画像の上に重ねる
    private ID2D1Image? _detail;
    private Matrix3x2 _detailToContent = Matrix3x2.Identity;
    private float _detailScale = 1f;
    private RawRectF _detailValid;
    private ColorPipeline? _detailPipeline;

    private Matrix3x2 _view = Matrix3x2.Identity;
    private float _viewScale = 1f;
    private bool _disposed;

    // クロスフェード：切り替え前の画面の写し（_fadeFrom）を、不透明度を下げながら新しい画面の上に重ねる。
    // _fadeTo は新しい画面の写しで、大きな画像の色変換をフェード中に毎フレームやり直さないためのもの。
    private ID2D1Bitmap1? _fadeFrom;
    private ID2D1Bitmap1? _fadeTo;
    private float _fadeFromOpacity;

    public ContentRenderer(GraphicsDevice device)
    {
        _device = device;
        _ctx = device.CreateDeviceContext();
        // 中間バッファを浮動小数にし、色域外（負値・1超）の値を保持する
        _ctx.RenderingControls = new RenderingControls { BufferPrecision = BufferPrecision.PerChannel32Float, TileSize = default };
    }

    public GraphicsDevice Device => _device;

    /// <summary>現在の色変換経路の説明（診断表示用）。</summary>
    public string ColorDescription
    {
        get { lock (_gate) return _pipeline?.Description ?? "（表示なし）"; }
    }

    public DisplayColorInfo Display
    {
        get { lock (_gate) return _display; }
    }

    /// <summary>XAML の SwapChainPanel に渡すスワップチェーン。初回呼び出しで作成する。</summary>
    public IDXGISwapChain1 GetOrCreateSwapChain(int pixelWidth, int pixelHeight)
    {
        lock (_gate)
        {
            if (_swapChain is not null) return _swapChain;
            _width = Math.Max(1, pixelWidth);
            _height = Math.Max(1, pixelHeight);
            var desc = new SwapChainDescription1
            {
                Width = (uint)_width,
                Height = (uint)_height,
                Format = SwapChainFormat,
                Stereo = false,
                SampleDescription = new SampleDescription(1, 0),
                BufferUsage = Usage.RenderTargetOutput,
                BufferCount = 2,
                Scaling = Scaling.Stretch,
                SwapEffect = SwapEffect.FlipSequential,
                AlphaMode = AlphaMode.Premultiplied,
                Flags = SwapChainFlags.None,
            };
            _swapChain = _device.DxgiFactory.CreateSwapChainForComposition(_device.D3DDevice, desc, null);
            using (var sc3 = _swapChain.QueryInterface<IDXGISwapChain3>())
            {
                // scRGB（線形・sRGB原色・拡張範囲）として扱うようOSへ伝える
                sc3.SetColorSpace1(ColorSpaceType.RgbFullG10NoneP709);
            }
            CreateTarget();
            return _swapChain;
        }
    }

    /// <summary>スワップチェーンのピクセル数と、DPIスケールの逆変換を設定する。</summary>
    public void Resize(int pixelWidth, int pixelHeight, float compositionScaleX, float compositionScaleY)
    {
        lock (_gate)
        {
            if (_swapChain is null) return;
            pixelWidth = Math.Max(1, pixelWidth);
            pixelHeight = Math.Max(1, pixelHeight);
            if (pixelWidth != _width || pixelHeight != _height)
            {
                // 写しの大きさが合わなくなるため、フェードはやめて新しい画面をそのまま出す
                ReleaseCrossFade();
                _ctx.Target = null;
                _target?.Dispose();
                _target = null;
                _swapChain.ResizeBuffers(2, (uint)pixelWidth, (uint)pixelHeight, SwapChainFormat, SwapChainFlags.None).CheckError();
                _width = pixelWidth;
                _height = pixelHeight;
                CreateTarget();
            }
            using var sc2 = _swapChain.QueryInterface<IDXGISwapChain2>();
            var inverse = Matrix3x2.CreateScale(1f / compositionScaleX, 1f / compositionScaleY);
            sc2.MatrixTransform = inverse;
        }
    }

    public void SetDisplay(DisplayColorInfo display)
    {
        lock (_gate)
        {
            if (Equals(display, _display)) return;
            _display = display;
            RebuildPipeline();
            InvalidateFadeTarget();
        }
    }

    /// <summary>
    /// 表示するコンテンツを設定する。source の所有権は呼び出し側に残る（このクラスは破棄しない）。
    /// upright は元のピクセル座標 → 正しい向きの座標 の変換（EXIF回転・動画の回転、SVG では土台の縮尺）。
    /// isVector は SVG のとき true：拡大しても画素を四角く見せる補間（最近傍）にせず、なめらかに補間する。
    /// 詳細の画像（<see cref="SetDetail"/>）は外れる。
    /// </summary>
    public void SetContent(ID2D1Image? source, SourceColor color, Matrix3x2 upright, bool isVector = false)
    {
        lock (_gate)
        {
            _source = source;
            _sourceColor = color;
            _upright = upright;
            _uprightScale = MatrixScale(upright);
            _isVector = isVector;
            _detail = null;
            RebuildPipeline();
            InvalidateFadeTarget();
        }
    }

    /// <summary>
    /// SVG の詳細の画像を設定する（null で外す）。detail の所有権は呼び出し側に残る。
    /// detailToContent は詳細の画像のピクセル座標 → 表示上の座標 の変換（拡大・平行移動のみ）、
    /// valid は詳細の画像のうち正しく描けている範囲（ピクセル座標）。範囲の外は土台の画像を描く。
    /// </summary>
    public void SetDetail(ID2D1Image? detail, Matrix3x2 detailToContent, RawRectF valid)
    {
        lock (_gate)
        {
            _detail = detail;
            _detailToContent = detailToContent;
            _detailScale = MatrixScale(detailToContent);
            _detailValid = valid;
            RebuildDetailPipeline();
            InvalidateFadeTarget();
        }
    }

    /// <summary>表示変換を設定する。scale はスワップチェーン1ピクセルあたりのコンテンツピクセル比、offset はピクセル単位。</summary>
    public void SetView(float scale, float offsetX, float offsetY)
    {
        lock (_gate)
        {
            var view = Matrix3x2.CreateScale(scale) * Matrix3x2.CreateTranslation(offsetX, offsetY);
            if (view != _view) InvalidateFadeTarget();
            _viewScale = scale;
            _view = view;
        }
    }

    public void Render()
    {
        lock (_gate)
        {
            if (_disposed || _swapChain is null || _target is null) return;
            RenderCore();
        }
    }

    /// <summary>ロックを保持したまま追加の処理（動画フレームのコピー等）を行ってから描画する。</summary>
    public void RenderWith(Action beforeDraw)
    {
        lock (_gate)
        {
            if (_disposed || _swapChain is null || _target is null) return;
            beforeDraw();
            RenderCore();
        }
    }

    private void RenderCore()
    {
        if (IsDeviceLost) return;
        if (TryDraw()) return;
        if (IsDeviceLost) return;

        // ICCに起因する描画失敗の可能性がある場合は、明示したフォールバック（sRGB）で再試行する（仕様 §5.2-6）
        var retried = false;
        if (_sourceColor.Kind == SourceColorKind.EmbeddedIcc)
        {
            _sourceColor = new SourceColor(SourceColorKind.InvalidIccFallbackSrgb, null, "描画時にICCを適用できませんでした");
            retried = true;
        }
        if (_display.MonitorIccProfile is not null)
        {
            _display = _display with { MonitorIccProfile = null, Description = _display.Description + "（モニターICC適用失敗）" };
            retried = true;
        }
        if (!retried) return;
        RebuildPipeline();
        TryDraw();
    }

    private bool TryDraw()
    {
        _ctx.Target = _target;
        _ctx.BeginDraw();
        DrawScene(includeFade: true);
        var hr = _ctx.EndDraw();
        if (hr.Failure)
        {
            // デバイス消失なら作り直しを依頼する。それ以外（エフェクト失敗等）は呼び出し側でフォールバックする
            CheckDeviceLost(hr.Code);
            return false;
        }
        var present = _swapChain!.Present(1, PresentFlags.None);
        if (present.Failure)
        {
            CheckDeviceLost(present.Code);
            return false;
        }
        return true;
    }

    /// <summary>今の描画先へ、背景・コンテンツ（と、フェード中なら前の画面の写し）を描く。BeginDraw／EndDraw は呼び出し側で行う。</summary>
    private void DrawScene(bool includeFade)
    {
        _ctx.Transform = Matrix3x2.Identity;
        var bg = BackgroundLinear * _display.SdrWhiteScale;
        _ctx.Clear(new Color4(bg, bg, bg, 1f));
        if (includeFade && _fadeTo is not null)
        {
            _ctx.DrawBitmap(_fadeTo, 1f, BitmapInterpolationMode.NearestNeighbor);
        }
        else if (_pipeline is not null)
        {
            DrawContent(_pipeline);
        }
        if (includeFade && _fadeFrom is not null && _fadeFromOpacity > 0f)
        {
            // 写しは全面が不透明なので、重ねた結果は「前の画面×不透明度＋新しい画面×（1−不透明度）」になる（線形の光の量で混ぜる）
            _ctx.DrawBitmap(_fadeFrom, _fadeFromOpacity, BitmapInterpolationMode.NearestNeighbor);
        }
    }

    /// <summary>
    /// コンテンツを描く。SVG の詳細の画像があれば、その正しく描けている範囲（画面の画素の境目に合わせて内側へ丸めた長方形）には
    /// 詳細だけを、範囲の外には土台だけを描く。両方を重ねると半透明の部分が二重に濃くなるため、範囲で描き分ける。
    /// </summary>
    private void DrawContent(ColorPipeline pipeline)
    {
        var baseTransform = _upright * _view;
        var baseInterpolation = ChooseInterpolation(_viewScale * _uprightScale, _isVector);
        if (_isVector) SnapToPixels(ref baseTransform, ref baseInterpolation);
        if (_detail is null || _detailPipeline is null || !TryGetDetailClip(out var clip))
        {
            DrawImage(pipeline.Output, baseTransform, baseInterpolation, null);
            return;
        }

        // 土台：詳細の範囲の上・下・左・右の4つの帯
        var w = (float)_width;
        var h = (float)_height;
        Span<RawRectF> strips =
        [
            new(0, 0, w, clip.Top),
            new(0, clip.Bottom, w, h),
            new(0, clip.Top, clip.Left, clip.Bottom),
            new(clip.Right, clip.Top, w, clip.Bottom),
        ];
        foreach (var strip in strips)
        {
            if (strip.Right > strip.Left && strip.Bottom > strip.Top)
            {
                DrawImage(pipeline.Output, baseTransform, baseInterpolation, strip);
            }
        }
        var detailTransform = _detailToContent * _view;
        var detailInterpolation = ChooseInterpolation(_viewScale * _detailScale, smooth: true);
        SnapToPixels(ref detailTransform, ref detailInterpolation);
        DrawImage(_detailPipeline.Output, detailTransform, detailInterpolation, clip);
    }

    /// <summary>
    /// SVG 用：描く画像の1画素が画面の1画素にほぼ一致する（拡大・縮小なし）ときは、位置を画面の画素の境目にそろえ、
    /// 補間せずにそのまま描く。半画素ずれた位置に補間して描くと、細い線が2画素ににじんで薄く見えるため。
    /// 位置のずれは半画素未満なので、見た目の位置は変わらない。
    /// </summary>
    private static void SnapToPixels(ref Matrix3x2 m, ref InterpolationMode interpolation)
    {
        const float tolerance = 1e-5f;
        if (MathF.Abs(m.M11 - 1f) > tolerance || MathF.Abs(m.M22 - 1f) > tolerance
            || MathF.Abs(m.M12) > tolerance || MathF.Abs(m.M21) > tolerance)
        {
            return;
        }
        m = Matrix3x2.CreateTranslation(MathF.Round(m.M31), MathF.Round(m.M32));
        interpolation = InterpolationMode.NearestNeighbor;
    }

    private void DrawImage(ID2D1Image image, Matrix3x2 transform, InterpolationMode interpolation, RawRectF? clip)
    {
        // 切り抜きは画面の画素の座標で指定する（変換を戻してから設定）。境目がずれないよう、なめらかにしない（Aliased）
        if (clip is { } c) _ctx.PushAxisAlignedClip(c, AntialiasMode.Aliased);
        _ctx.Transform = transform;
        _ctx.DrawImage(image, null, null, interpolation, CompositeMode.SourceOver);
        _ctx.Transform = Matrix3x2.Identity;
        if (clip is not null) _ctx.PopAxisAlignedClip();
    }

    /// <summary>詳細の画像の正しく描けている範囲を、画面の座標で求めて画素の境目へ内側に丸める。空なら false。</summary>
    private bool TryGetDetailClip(out RawRectF clip)
    {
        var m = _detailToContent * _view;
        var a = Vector2.Transform(new Vector2(_detailValid.Left, _detailValid.Top), m);
        var b = Vector2.Transform(new Vector2(_detailValid.Right, _detailValid.Bottom), m);
        var left = MathF.Max(0, MathF.Ceiling(MathF.Min(a.X, b.X)));
        var top = MathF.Max(0, MathF.Ceiling(MathF.Min(a.Y, b.Y)));
        var right = MathF.Min(_width, MathF.Floor(MathF.Max(a.X, b.X)));
        var bottom = MathF.Min(_height, MathF.Floor(MathF.Max(a.Y, b.Y)));
        clip = new RawRectF(left, top, right, bottom);
        return right > left && bottom > top;
    }

    /// <summary>拡大・縮小の変換の倍率（回転を含んでいても、面積の比の平方根）。</summary>
    private static float MatrixScale(Matrix3x2 m) => MathF.Sqrt(MathF.Abs(m.GetDeterminant()));

    // ---- クロスフェード ----

    /// <summary>
    /// クロスフェードの始まり：今の画面を写し取り、<see cref="EndCrossFade"/> まで新しい画面の上に重ねて描く。
    /// 重ねる不透明度の初期値は 1（前の画面のまま）なので、次の画像を読み込んでいる間も前の画面が見え続ける。
    /// 写し取れなかった場合は false（フェードせずに切り替える）。
    /// </summary>
    public bool BeginCrossFade()
    {
        lock (_gate)
        {
            if (_disposed || _swapChain is null || _target is null || IsDeviceLost) return false;
            var snapshot = CreateFrameBitmap();
            if (!DrawTo(snapshot, includeFade: true))
            {
                snapshot.Dispose();
                return false;
            }
            ReleaseCrossFade();
            _fadeFrom = snapshot;
            _fadeFromOpacity = 1f;
            return true;
        }
    }

    /// <summary>
    /// 前の画面を重ねる不透明度（1 = 前の画面、0 = 新しい画面）。初めて呼んだときに新しい画面も写し取り、
    /// 以後は2枚の写しを重ねるだけにする。
    /// </summary>
    public void SetCrossFade(float fromOpacity)
    {
        lock (_gate)
        {
            if (_fadeFrom is null) return;
            _fadeFromOpacity = Math.Clamp(fromOpacity, 0f, 1f);
            if (_fadeTo is not null || _disposed || _target is null || IsDeviceLost) return;
            var next = CreateFrameBitmap();
            if (DrawTo(next, includeFade: false)) _fadeTo = next;
            else next.Dispose();
        }
    }

    /// <summary>クロスフェードを終え、写しを解放する。</summary>
    public void EndCrossFade()
    {
        lock (_gate) ReleaseCrossFade();
    }

    private ID2D1Bitmap1 CreateFrameBitmap() =>
        _ctx.CreateBitmap(new SizeI(_width, _height), IntPtr.Zero, 0, new BitmapProperties1(
            new PixelFormat(SwapChainFormat, Vortice.DCommon.AlphaMode.Premultiplied),
            96, 96,
            BitmapOptions.Target));

    private bool DrawTo(ID2D1Bitmap1 bitmap, bool includeFade)
    {
        _ctx.Target = bitmap;
        _ctx.BeginDraw();
        DrawScene(includeFade);
        var hr = _ctx.EndDraw();
        _ctx.Target = _target;
        if (hr.Failure)
        {
            CheckDeviceLost(hr.Code);
            return false;
        }
        return true;
    }

    /// <summary>表示内容・倍率・表示先が変わったら、新しい画面の写しを作り直す（次の <see cref="SetCrossFade"/> で）。</summary>
    private void InvalidateFadeTarget()
    {
        _fadeTo?.Dispose();
        _fadeTo = null;
    }

    private void ReleaseCrossFade()
    {
        _fadeFrom?.Dispose();
        _fadeFrom = null;
        InvalidateFadeTarget();
    }

    /// <summary>
    /// GPUのリセット・ドライバー更新などでデバイスが失われた状態。以後の描画は行わず、
    /// <see cref="DeviceLost"/> を受けた側がデバイスを作り直す（仕様 §15：クラッシュさせない）。
    /// </summary>
    public bool IsDeviceLost { get; private set; }

    /// <summary>デバイス消失を検出した（描画を呼んだスレッドで1回だけ発生）。</summary>
    public event EventHandler? DeviceLost;

    private const int D2DErrRecreateTarget = unchecked((int)0x8899000C);
    private const int DxgiErrDeviceRemoved = unchecked((int)0x887A0005);
    private const int DxgiErrDeviceReset = unchecked((int)0x887A0007);
    private const int DxgiErrDriverInternal = unchecked((int)0x887A0020);

    private void CheckDeviceLost(int hr)
    {
        var lost = hr is D2DErrRecreateTarget or DxgiErrDeviceRemoved or DxgiErrDeviceReset or DxgiErrDriverInternal
            || _device.D3DDevice.DeviceRemovedReason.Failure;
        if (lost) MarkDeviceLost();
    }

    private void MarkDeviceLost()
    {
        if (IsDeviceLost) return;
        IsDeviceLost = true;
        DeviceLost?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// 解放済みの画像のGPUメモリを、ドライバーにすぐ返させる。表示する画像を切り替えた後に呼ぶ。
    /// Direct3D は解放したテクスチャを再利用のため保持し続けることがあり、大きな画像を
    /// 切り替えるとメモリが数百MB単位で残るため（仕様 §11.1：不要な資源を解放）。
    /// </summary>
    public void TrimMemory()
    {
        lock (_gate)
        {
            if (_disposed || IsDeviceLost) return;
            _device.D2DDevice.ClearResources(0);
            var immediate = _device.D3DDevice.ImmediateContext;
            immediate.ClearState();
            immediate.Flush();
            using var dxgi3 = _device.DxgiDevice.QueryInterfaceOrNull<IDXGIDevice3>();
            dxgi3?.Trim();
        }
    }

    /// <summary>デバイス消失からの復旧を検証するため、消失を模擬する（開発時の確認用）。</summary>
    public void SimulateDeviceLost()
    {
        lock (_gate) MarkDeviceLost();
    }

    /// <summary>
    /// 縮小時は高品質、等倍付近は通常、大きく拡大したらピクセルを確認しやすい最近傍補間にする。
    /// scale は描く画像の1ピクセルが画面の何ピクセルになるか。smooth（SVG）は拡大しても最近傍にしない
    /// （SVG は描き直すまでの間だけ拡大して見せるため、四角い画素が見えないほうがよい）。
    /// </summary>
    private static InterpolationMode ChooseInterpolation(float scale, bool smooth) => scale switch
    {
        < 1f => InterpolationMode.HighQualityCubic,
        < 4f => InterpolationMode.Cubic,
        _ => smooth ? InterpolationMode.Cubic : InterpolationMode.NearestNeighbor,
    };

    private void RebuildPipeline()
    {
        _pipeline?.Dispose();
        _pipeline = null;
        if (_source is not null)
        {
            _pipeline = ColorPipeline.Create(_ctx, _device.WicFactory, _source, _sourceColor, _display);
        }
        RebuildDetailPipeline();
    }

    private void RebuildDetailPipeline()
    {
        _detailPipeline?.Dispose();
        _detailPipeline = null;
        if (_detail is null || _source is null) return;
        _detailPipeline = ColorPipeline.Create(_ctx, _device.WicFactory, _detail, _sourceColor, _display);
    }

    private void CreateTarget()
    {
        using var surface = _swapChain!.GetBuffer<IDXGISurface>(0);
        _target = _ctx.CreateBitmapFromDxgiSurface(surface, new BitmapProperties1(
            new PixelFormat(SwapChainFormat, Vortice.DCommon.AlphaMode.Premultiplied),
            96, 96,
            BitmapOptions.Target | BitmapOptions.CannotDraw));
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            ReleaseCrossFade();
            _pipeline?.Dispose();
            _detailPipeline?.Dispose();
            _ctx.Target = null;
            _target?.Dispose();
            _swapChain?.Dispose();
            _ctx.Dispose();
        }
    }
}
