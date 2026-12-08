using System.Runtime.InteropServices.WindowsRuntime;
using MediaViewer.Core.Diagnostics;
using MediaViewer.Core.Session;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;

namespace MediaViewer.App.Session;

/// <summary>
/// 色の映像を出せるカメラ 1 台（仕様決定事項 D31：カメラの選択欄に並べる）。
/// </summary>
/// <param name="Name">選択欄に出す名前（同じ名前が並ぶときは「（2）」などを付ける）。</param>
/// <param name="GroupId">映像の出どころのまとまり（MediaFrameSourceGroup）の ID。</param>
/// <param name="SourceId">そのまとまりの中の、色の映像の出どころの ID。</param>
/// <param name="Front">前面（画面側）のカメラか。映像を鏡のように左右反転して見せる。</param>
internal sealed record CameraDevice(string Name, string GroupId, string SourceId, bool Front);

/// <summary>
/// カメラの映像を画面に出しながら、映像の中の QR コードを探す（仕様決定事項 D30・D31）。
/// 映像は 1 枚ずつ受け取り、前の 1 枚を処理している間に来たものは捨てる（遅れをためない）。
/// 読み取りは作業スレッドで行い、見つけた文字は画面のスレッドで知らせる。カメラはこの部品を捨てると止まる。
/// </summary>
internal sealed class QrCameraScanner : IAsyncDisposable
{
    /// <summary>読み取りの間隔（毎回読むと重いため）。</summary>
    private static readonly TimeSpan DecodeInterval = TimeSpan.FromMilliseconds(150);

    /// <summary>この幅より大きい映像は使わない（読み取りが重くなるだけのため）。</summary>
    private const uint MaxFrameWidth = 1280;

    private readonly DispatcherQueue _dispatcher;
    private readonly Image _preview;
    private readonly SoftwareBitmapSource _previewSource = new();
    private readonly Action<string> _onText;
    private MediaCapture? _capture;
    private MediaFrameReader? _reader;
    private int _busy;
    private long _lastDecodeTicks;
    private bool _disposed;

    private QrCameraScanner(DispatcherQueue dispatcher, Image preview, Action<string> onText)
    {
        _dispatcher = dispatcher;
        _preview = preview;
        _onText = onText;
    }

    /// <summary>
    /// この PC の、色の映像（プレビューか録画）を出せるカメラの一覧（Windows が返す順）。
    /// 同じカメラが複数のまとまりに出てくることがあるので、カメラ（機器）ごとに 1 つにし、プレビューの映像を優先する。
    /// 赤外線だけのカメラ（顔認証用など）は入れない。探せなければ空。
    /// </summary>
    public static async Task<IReadOnlyList<CameraDevice>> FindCamerasAsync()
    {
        try
        {
            var groups = await MediaFrameSourceGroup.FindAllAsync();
            var picked = groups
                .SelectMany(g => g.SourceInfos.Select(i => (Group: g, Info: i)))
                .Where(c => IsColorVideo(c.Info))
                .GroupBy(c => c.Info.DeviceInformation?.Id ?? c.Group.Id)
                .Select(same => same.OrderBy(c => c.Info.MediaStreamType == MediaStreamType.VideoPreview ? 0 : 1).First())
                .ToList();
            var names = picked.Select(c => c.Info.DeviceInformation?.Name is { Length: > 0 } name ? name : c.Group.DisplayName).ToList();
            var result = new List<CameraDevice>(picked.Count);
            for (var i = 0; i < picked.Count; i++)
            {
                // 同じ名前のカメラが 2 台以上あれば、2 台目から番号を付けて見分けられるようにする
                var sameBefore = names.Take(i).Count(n => n == names[i]);
                var name = sameBefore == 0 ? names[i] : $"{names[i]}（{sameBefore + 1}）";
                var front = picked[i].Info.DeviceInformation?.EnclosureLocation?.Panel == Windows.Devices.Enumeration.Panel.Front;
                result.Add(new CameraDevice(name, picked[i].Group.Id, picked[i].Info.Id, front));
            }
            return result;
        }
        catch (Exception e)
        {
            AppLog.Warn("セッション：カメラを探せませんでした。", e);
            return [];
        }
    }

    private static bool IsColorVideo(MediaFrameSourceInfo info) =>
        info.SourceKind == MediaFrameSourceKind.Color
        && info.MediaStreamType is MediaStreamType.VideoPreview or MediaStreamType.VideoRecord;

    /// <summary>選んだカメラを始める。使う許可がなければ <see cref="UnauthorizedAccessException"/>。</summary>
    public static async Task<QrCameraScanner> StartAsync(DispatcherQueue dispatcher, Image preview, CameraDevice camera, Action<string> onText)
    {
        var scanner = new QrCameraScanner(dispatcher, preview, onText);
        try
        {
            await scanner.InitializeAsync(camera);
            return scanner;
        }
        catch
        {
            await scanner.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync(CameraDevice camera)
    {
        // 一覧を作った後に外されたカメラは、ここで見つからない
        var group = await MediaFrameSourceGroup.FromIdAsync(camera.GroupId)
            ?? throw new InvalidOperationException($"カメラ（{camera.Name}）が見つかりません。");

        _capture = new MediaCapture();
        var exclusive = true;
        try
        {
            await _capture.InitializeAsync(Settings(group, MediaCaptureSharingMode.ExclusiveControl));
        }
        catch (Exception e) when (e is not UnauthorizedAccessException)
        {
            // ほかのアプリが使っているなどで自由に使えなければ、見るだけで使う（映像の大きさは選べない）
            _capture.Dispose();
            _capture = new MediaCapture();
            await _capture.InitializeAsync(Settings(group, MediaCaptureSharingMode.SharedReadOnly));
            exclusive = false;
        }
        if (!_capture.FrameSources.TryGetValue(camera.SourceId, out var source))
            throw new InvalidOperationException($"カメラ（{camera.Name}）の映像の出どころが見つかりません。");
        if (exclusive)
        {
            var format = source.SupportedFormats
                .Where(f => f.VideoFormat.Width is > 0 and <= MaxFrameWidth)
                .OrderByDescending(f => (long)f.VideoFormat.Width * f.VideoFormat.Height)
                .ThenByDescending(f => f.FrameRate.Denominator == 0 ? 0 : (double)f.FrameRate.Numerator / f.FrameRate.Denominator)
                .FirstOrDefault();
            if (format is not null && format != source.CurrentFormat)
            {
                try
                {
                    await source.SetFormatAsync(format);
                }
                catch (Exception e)
                {
                    AppLog.Warn("セッション：カメラの映像の大きさを選べませんでした（既定のまま使います）。", e);
                }
            }
        }
        _reader = await _capture.CreateFrameReaderAsync(source, MediaEncodingSubtypes.Bgra8);
        _reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
        _reader.FrameArrived += OnFrameArrived;

        _preview.Source = _previewSource;
        _preview.RenderTransform = camera.Front ? new ScaleTransform { ScaleX = -1 } : null;

        var status = await _reader.StartAsync();
        if (status != MediaFrameReaderStartStatus.Success)
            throw new InvalidOperationException($"カメラの映像を受け取れませんでした（{status}）。");
        AppLog.Info($"セッション：カメラ（{camera.Name}）で QR コードを探し始めました。");
    }

    private static MediaCaptureInitializationSettings Settings(MediaFrameSourceGroup group, MediaCaptureSharingMode mode) => new()
    {
        SourceGroup = group,
        SharingMode = mode,
        MemoryPreference = MediaCaptureMemoryPreference.Cpu,
        StreamingCaptureMode = StreamingCaptureMode.Video,
    };

    private void OnFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (_disposed || Interlocked.CompareExchange(ref _busy, 1, 0) != 0) return;
        var handedOff = false;
        SoftwareBitmap? shown = null;
        try
        {
            using var frame = sender.TryAcquireLatestFrame();
            if (frame?.VideoMediaFrame?.SoftwareBitmap is not { } bitmap) return;
            // 画面に出すには、透過を掛け合わせた BGRA の形にする
            shown = SoftwareBitmap.Convert(bitmap, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);

            var now = Environment.TickCount64;
            if (now - _lastDecodeTicks >= DecodeInterval.TotalMilliseconds)
            {
                _lastDecodeTicks = now;
                var pixels = new byte[shown.PixelWidth * shown.PixelHeight * 4];
                shown.CopyToBuffer(pixels.AsBuffer());
                if (SessionQrCode.Decode(pixels, shown.PixelWidth, shown.PixelHeight) is { } text)
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (!_disposed) _onText(text);
                    });
                }
            }

            // 画面に出し終えたら次の 1 枚を受け付ける（それまでに来た映像は捨てる）
            var toShow = shown;
            handedOff = _dispatcher.TryEnqueue(async () =>
            {
                try
                {
                    if (!_disposed) await _previewSource.SetBitmapAsync(toShow);
                }
                catch (Exception e)
                {
                    AppLog.Warn("セッション：カメラの映像を出せませんでした。", e);
                }
                finally
                {
                    toShow.Dispose();
                    Volatile.Write(ref _busy, 0);
                }
            });
            if (handedOff) shown = null;
        }
        catch (Exception e)
        {
            AppLog.Warn("セッション：カメラの映像を読めませんでした。", e);
        }
        finally
        {
            shown?.Dispose();
            if (!handedOff) Volatile.Write(ref _busy, 0);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            if (_reader is { } reader)
            {
                reader.FrameArrived -= OnFrameArrived;
                await reader.StopAsync();
                reader.Dispose();
            }
        }
        catch (Exception e)
        {
            AppLog.Warn("セッション：カメラの映像を止められませんでした。", e);
        }
        _reader = null;
        _capture?.Dispose();
        _capture = null;
        _previewSource.Dispose();
        AppLog.Info("セッション：カメラを止めました。");
    }
}
