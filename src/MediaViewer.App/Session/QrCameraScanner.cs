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
/// カメラの映像を画面に出しながら、映像の中の QR コードを探す（仕様決定事項 D30）。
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

    /// <summary>この PC にカメラがあるか。</summary>
    public static async Task<bool> HasCameraAsync()
    {
        try
        {
            return (await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture)).Count > 0;
        }
        catch (Exception e)
        {
            AppLog.Warn("セッション：カメラを探せませんでした。", e);
            return false;
        }
    }

    /// <summary>カメラを始める。使う許可がなければ <see cref="UnauthorizedAccessException"/>。</summary>
    public static async Task<QrCameraScanner> StartAsync(DispatcherQueue dispatcher, Image preview, Action<string> onText)
    {
        var scanner = new QrCameraScanner(dispatcher, preview, onText);
        try
        {
            await scanner.InitializeAsync();
            return scanner;
        }
        catch
        {
            await scanner.DisposeAsync();
            throw;
        }
    }

    private async Task InitializeAsync()
    {
        // 色の映像（プレビューか録画）を出せるカメラを選ぶ。前面のカメラなら、映像を鏡のように左右反転して見せる
        var groups = await MediaFrameSourceGroup.FindAllAsync();
        var choice = groups
            .SelectMany(g => g.SourceInfos.Select(i => (Group: g, Info: i)))
            .Where(c => c.Info.SourceKind == MediaFrameSourceKind.Color
                && c.Info.MediaStreamType is Windows.Media.Capture.MediaStreamType.VideoPreview or Windows.Media.Capture.MediaStreamType.VideoRecord)
            .OrderBy(c => c.Info.MediaStreamType == Windows.Media.Capture.MediaStreamType.VideoPreview ? 0 : 1)
            .FirstOrDefault();
        if (choice.Group is null) throw new InvalidOperationException("色の映像を出せるカメラがありません。");
        var front = choice.Info.DeviceInformation?.EnclosureLocation?.Panel == Windows.Devices.Enumeration.Panel.Front;

        _capture = new MediaCapture();
        var exclusive = true;
        try
        {
            await _capture.InitializeAsync(Settings(choice.Group, MediaCaptureSharingMode.ExclusiveControl));
        }
        catch (Exception e) when (e is not UnauthorizedAccessException)
        {
            // ほかのアプリが使っているなどで自由に使えなければ、見るだけで使う（映像の大きさは選べない）
            _capture.Dispose();
            _capture = new MediaCapture();
            await _capture.InitializeAsync(Settings(choice.Group, MediaCaptureSharingMode.SharedReadOnly));
            exclusive = false;
        }
        var source = _capture.FrameSources[choice.Info.Id];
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
        _preview.RenderTransform = front ? new ScaleTransform { ScaleX = -1 } : null;

        var status = await _reader.StartAsync();
        if (status != MediaFrameReaderStartStatus.Success)
            throw new InvalidOperationException($"カメラの映像を受け取れませんでした（{status}）。");
        AppLog.Info("セッション：カメラで QR コードを探し始めました。");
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
