using System.Numerics;
using MediaViewer.Core.Diagnostics;
using MediaViewer.Imaging.Svg;
using Microsoft.UI.Dispatching;
using Vortice.Direct2D1;
using RawRectF = Vortice.RawRectF;

namespace MediaViewer.App;

/// <summary>
/// SVG の表示（仕様決定事項 D21）。開いたときは全体を画面に合う解像度で描いた「土台」を表示し、
/// 拡大・移動・ウィンドウの大きさの変更で土台の解像度が合わなくなったら、操作が落ち着いてから
/// 見えている範囲だけを画面の解像度で描き直した「詳細」を重ねる。描き直しは裏のスレッドで行い、その間は土台を拡大して見せる。
/// </summary>
public sealed partial class MainWindow
{
    /// <summary>拡大・移動が止まってから描き直すまでの待ち時間。</summary>
    private static readonly TimeSpan SvgDetailDelay = TimeSpan.FromMilliseconds(120);

    /// <summary>詳細を、見えている範囲より外側へ余分に描く幅（画面の画素）。境目を必ず詳細で覆うため。</summary>
    private const int SvgDetailMargin = 2;

    private DispatcherQueueTimer? _svgDetailTimer;
    private ID2D1Bitmap1? _svgDetail;
    private SvgDetailRequest? _svgDetailShown;
    private int _svgDetailGeneration;
    private bool _svgDetailBusy;
    private bool _svgDetailPending;

    /// <summary>
    /// 詳細の描き方。SVG の座標 (OriginX, OriginY) を左上に、SVG の 1px を PixelsPerUnit 画素として Width×Height 画素に描く。
    /// Covered は、そのうち正しく描けている範囲（SVG の座標）。
    /// </summary>
    private sealed record SvgDetailRequest(double PixelsPerUnit, double OriginX, double OriginY, int Width, int Height,
        double CoveredLeft, double CoveredTop, double CoveredRight, double CoveredBottom)
    {
        public bool Covers(SvgDetailRequest other) =>
            Math.Abs(PixelsPerUnit / other.PixelsPerUnit - 1) <= 1e-5
            && CoveredLeft <= other.CoveredLeft + 1e-6 && CoveredTop <= other.CoveredTop + 1e-6
            && CoveredRight >= other.CoveredRight - 1e-6 && CoveredBottom >= other.CoveredBottom - 1e-6;
    }

    /// <summary>SVG を開くときの土台の倍率：表示領域に収まる大きさ（等倍まで）。ビューポートのフィットと同じ計算。</summary>
    private Func<double, double, double> SvgBaseScale()
    {
        var width = RenderPanel.ActualWidth * RenderPanel.CompositionScaleX;
        var height = RenderPanel.ActualHeight * RenderPanel.CompositionScaleY;
        return (svgWidth, svgHeight) => width < 16 || height < 16
            ? 1.0 // 表示領域がまだ決まっていない：等倍で描いておき、表示後に詳細で描き直す
            : Math.Min(1.0, Math.Min(width / svgWidth, height / svgHeight));
    }

    /// <summary>表示の倍率・位置が変わったとき（描画の前）に呼ぶ。土台で足りなければ、詳細の描き直しを予約する。</summary>
    private void UpdateSvgDetail()
    {
        if (_image?.Vector is not { } svg || _renderer is null)
        {
            _svgDetailTimer?.Stop();
            return;
        }
        var request = ComputeSvgDetailRequest(svg, _image.RasterScale);
        if (request is null)
        {
            // 土台がちょうど画面の解像度：詳細は要らない
            _svgDetailTimer?.Stop();
            ReleaseSvgDetail();
            return;
        }
        if (_svgDetailShown is { } shown && shown.Covers(request))
        {
            _svgDetailTimer?.Stop();
            return;
        }
        if (_svgDetailTimer is null)
        {
            _svgDetailTimer = DispatcherQueue.CreateTimer();
            _svgDetailTimer.IsRepeating = false;
            _svgDetailTimer.Interval = SvgDetailDelay;
            _svgDetailTimer.Tick += (_, _) => RenderSvgDetail();
        }
        _svgDetailTimer.Stop();
        _svgDetailTimer.Start();
    }

    /// <summary>今の表示に必要な詳細の描き方。土台が画面の解像度と一致していれば null。</summary>
    private SvgDetailRequest? ComputeSvgDetailRequest(SvgDocument svg, double baseScale)
    {
        var s = RenderPanel.CompositionScaleX;
        var ppu = _viewport.Scale * s; // 画面の画素 / SVG の 1px
        if (!(ppu > 0) || Math.Abs(ppu / baseScale - 1) <= 1e-5) return null;

        // 画面上の SVG の範囲と表示領域の重なり（画面の画素）
        var (panelWidth, panelHeight) = PanelPixelSize();
        var offsetX = _viewport.OffsetX * s;
        var offsetY = _viewport.OffsetY * s;
        var left = Math.Max(0, offsetX);
        var top = Math.Max(0, offsetY);
        var right = Math.Min(panelWidth, offsetX + svg.Width * ppu);
        var bottom = Math.Min(panelHeight, offsetY + svg.Height * ppu);
        if (right <= left || bottom <= top) return null;

        // 画面の画素の境目にそろえ、周りに余白を付ける（詳細の画素と画面の画素を一致させ、にじませない）
        var x0 = Math.Floor(left) - SvgDetailMargin;
        var y0 = Math.Floor(top) - SvgDetailMargin;
        var x1 = Math.Ceiling(right) + SvgDetailMargin;
        var y1 = Math.Ceiling(bottom) + SvgDetailMargin;
        return new SvgDetailRequest(ppu,
            (x0 - offsetX) / ppu, (y0 - offsetY) / ppu, (int)(x1 - x0), (int)(y1 - y0),
            (left - offsetX) / ppu, (top - offsetY) / ppu, (right - offsetX) / ppu, (bottom - offsetY) / ppu);
    }

    /// <summary>詳細を裏のスレッドで描き、描き終えたら表示する。描いている間に表示が変われば、終わってから描き直す。</summary>
    private async void RenderSvgDetail()
    {
        if (_svgDetailBusy)
        {
            _svgDetailPending = true;
            return;
        }
        if (_image?.Vector is not { } svg || _device is not { } device || _renderer is null) return;
        var request = ComputeSvgDetailRequest(svg, _image.RasterScale);
        if (request is null || _svgDetailShown is { } shown && shown.Covers(request)) return;

        var generation = _svgDetailGeneration;
        _svgDetailBusy = true;
        try
        {
            var svgToPixels = Matrix3x2.CreateTranslation((float)-request.OriginX, (float)-request.OriginY)
                * Matrix3x2.CreateScale((float)request.PixelsPerUnit);
            var bitmap = await Task.Run(() =>
            {
                using var ctx = device.CreateDeviceContext();
                return SvgRaster.RenderBitmap(ctx, svg, svgToPixels, request.Width, request.Height);
            });
            if (generation != _svgDetailGeneration || _image?.Vector != svg || _renderer is null)
            {
                bitmap.Dispose();
                return;
            }
            var detailToContent = Matrix3x2.CreateScale((float)(1 / request.PixelsPerUnit))
                * Matrix3x2.CreateTranslation((float)request.OriginX, (float)request.OriginY);
            var valid = new RawRectF(SvgDetailMargin, SvgDetailMargin, request.Width - SvgDetailMargin, request.Height - SvgDetailMargin);
            var old = _svgDetail;
            _svgDetail = bitmap;
            _svgDetailShown = request;
            _renderer.SetDetail(bitmap, detailToContent, valid);
            old?.Dispose();
            _renderer.Render();
        }
        catch (Exception ex)
        {
            // 描き直せなくても土台は表示できているので、記録だけして続ける
            if (generation == _svgDetailGeneration) AppLog.Warn("SVG の拡大表示を描き直せませんでした", ex);
        }
        finally
        {
            _svgDetailBusy = false;
            if (_svgDetailPending)
            {
                _svgDetailPending = false;
                UpdateSvgDetail();
            }
        }
    }

    /// <summary>詳細を外して解放する。表示中のファイルを閉じるとき・土台で足りるようになったときに呼ぶ。</summary>
    private void ReleaseSvgDetail()
    {
        if (_svgDetail is null) return;
        _renderer?.SetDetail(null, Matrix3x2.Identity, default);
        _svgDetail.Dispose();
        _svgDetail = null;
        _svgDetailShown = null;
    }

    /// <summary>表示中のファイルを閉じるとき：描き直しの予約・描いている途中の結果も捨てる。</summary>
    private void CloseSvgDetail()
    {
        _svgDetailGeneration++;
        _svgDetailTimer?.Stop();
        _svgDetailPending = false;
        ReleaseSvgDetail();
    }
}
