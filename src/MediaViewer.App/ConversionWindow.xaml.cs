using System.Diagnostics;
using System.Runtime.InteropServices;
using MediaViewer.Core.Conversion;
using MediaViewer.Core.Diagnostics;
using MediaViewer.Core.Media;
using MediaViewer.Imaging.Conversion;
using MediaViewer.Imaging.Svg;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.Windows.Storage.Pickers;

namespace MediaViewer.App;

/// <summary>
/// 形式変換の画面（仕様 §9.1）。入力・出力形式・保存先・開始／キャンセル・進捗だけを表示する。
/// 変換は非同期で行い、変換中もビューワーは操作できる（別ウィンドウ）。
/// </summary>
public sealed partial class ConversionWindow : Window
{
    private readonly Func<string, Task> _openInViewer;
    private readonly FfmpegTools? _tools = FfmpegTools.Locate();
    private string? _input;
    private MediaKind _kind;
    private IReadOnlyList<ConversionFormat> _targets = [];
    private object? _preparation;
    private CancellationTokenSource? _prepareCts;
    private CancellationTokenSource? _convertCts;
    private Task? _conversionTask;
    private bool _converting;

    /// <summary>変換を実行中か（更新のための再起動で中断させないため）。</summary>
    public bool IsConverting => _converting;
    private bool _closeAfterCancel;
    private string? _lastOutput;

    public ConversionWindow(string? inputPath, Func<string, Task> openInViewer)
    {
        _openInViewer = openInViewer;
        InitializeComponent();
        AppWindow.TitleBar.PreferredTheme = TitleBarTheme.Dark;
        var icon = Path.Combine(AppContext.BaseDirectory, "Assets", "AppIcon.ico");
        if (File.Exists(icon)) AppWindow.SetIcon(icon);
        var scale = GetDpiForWindow(Microsoft.UI.Win32Interop.GetWindowFromWindowId(AppWindow.Id)) / 96.0;
        AppWindow.Resize(new Windows.Graphics.SizeInt32((int)(680 * scale), (int)(620 * scale)));
        AppWindow.Closing += OnWindowClosing;
        // 輪郭をなぞる作り方は SVG の部品（mvsvg.dll）を使うため、部品がなければ埋め込みだけにする
        _svgMethods = SvgDocument.IsAvailable ? AllSvgMethods : AllSvgMethods.Where(m => m.Method == SvgExportMethod.Embed).ToArray();
        MethodBox.ItemsSource = _svgMethods.Select(m => m.Label).ToList();
        MethodBox.SelectedIndex = 0;

        if (inputPath is not null) _ = SetInputAsync(inputPath);
        else StatusText.Text = "変換するファイルを選んでください。";
    }

    /// <summary>画像を SVG にするときの作り方と、その表示名（仕様決定事項 D25）。</summary>
    private static readonly (SvgExportMethod Method, string Label)[] AllSvgMethods =
    [
        (SvgExportMethod.Embed, "画像を埋め込む"),
        (SvgExportMethod.TraceIllustration, "輪郭をなぞる（イラスト）"),
        (SvgExportMethod.TracePhoto, "輪郭をなぞる（写真）"),
        (SvgExportMethod.TraceMonochrome, "輪郭をなぞる（白黒）"),
    ];

    private readonly (SvgExportMethod Method, string Label)[] _svgMethods;

    /// <summary>入力ファイルを差し替える（変換中は受け付けない）。</summary>
    public void SetInput(string path)
    {
        if (!_converting) _ = SetInputAsync(path);
    }

    private async Task SetInputAsync(string path)
    {
        _input = path;
        InputBox.Text = path;
        FolderBox.Text = Path.GetDirectoryName(path) ?? "";
        ResetResult();
        StartButton.IsEnabled = false;
        AnalyzingText.Visibility = Visibility.Visible;
        StatusText.Text = "";

        _kind = await DetectKindAsync(path);
        if (path != _input) return;
        if (_kind == MediaKind.Unknown)
        {
            AnalyzingText.Visibility = Visibility.Collapsed;
            StatusText.Text = "このファイルは変換できません。対応していない形式か、ファイルが壊れている可能性があります。";
            FormatBox.ItemsSource = null;
            return;
        }
        if (_kind != MediaKind.Image && _tools is null)
        {
            AnalyzingText.Visibility = Visibility.Collapsed;
            StatusText.Text = "動画・音声の変換に必要な FFmpeg が見つかりません。";
            FormatBox.ItemsSource = null;
            return;
        }
        if (!await SetupScaleBoxAsync(path) || path != _input) return;
        _targets = ConversionFormats.TargetsFor(_kind, path);
        FormatBox.ItemsSource = _targets.Select(t => $"{t.DisplayName()}（{t.Extension()}）").ToList();
        FormatBox.SelectedIndex = Math.Max(0, _targets.ToList().IndexOf(DefaultTarget(_kind, path)));
    }

    private bool _updatingScale;

    /// <summary>
    /// SVG なら倍率の選択欄（1・2・4・8 倍と、その出力の大きさ）を出し、それ以外なら隠す（仕様決定事項 D22）。
    /// SVG を読めなければ理由を表示して false。
    /// </summary>
    private async Task<bool> SetupScaleBoxAsync(string path)
    {
        _updatingScale = true;
        try
        {
            ScaleBox.ItemsSource = null;
            ScaleBox.Visibility = Visibility.Collapsed;
            if (!SvgDocument.IsSvgPath(path)) return true;
            IReadOnlyList<(int Width, int Height)> sizes;
            try
            {
                sizes = await Task.Run(() => ImageConverter.SvgOutputSizes(path, CancellationToken.None));
            }
            catch (Exception ex)
            {
                if (path != _input) return false;
                AppLog.Warn("SVG を読めませんでした", ex);
                AnalyzingText.Visibility = Visibility.Collapsed;
                StatusText.Text = Describe(ex);
                FormatBox.ItemsSource = null;
                return false;
            }
            if (path != _input) return false;
            ScaleBox.ItemsSource = ImageConverter.SvgScales
                .Select((s, i) => $"{s:0.##} 倍（{sizes[i].Width:N0}×{sizes[i].Height:N0}）")
                .ToList();
            ScaleBox.SelectedIndex = 0;
            ScaleBox.Visibility = Visibility.Visible;
            return true;
        }
        finally
        {
            _updatingScale = false;
        }
    }

    /// <summary>選んだ SVG の倍率（SVG 以外は 1）。</summary>
    private double SelectedSvgScale =>
        ScaleBox.Visibility == Visibility.Visible && ScaleBox.SelectedIndex >= 0 && ScaleBox.SelectedIndex < ImageConverter.SvgScales.Count
            ? ImageConverter.SvgScales[ScaleBox.SelectedIndex]
            : 1.0;

    private async void OnScaleChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingScale || _input is null || SelectedTarget is not { } target) return;
        await PrepareAsync(_input, target);
    }

    /// <summary>よく使う出力形式を最初に選んでおく。</summary>
    private static ConversionFormat DefaultTarget(MediaKind kind, string path)
    {
        var current = ConversionFormats.FromPath(path);
        return kind switch
        {
            MediaKind.Image => current == ConversionFormat.Png ? ConversionFormat.Jpeg : ConversionFormat.Png,
            MediaKind.Video => current == ConversionFormat.Mp4 ? ConversionFormat.Mkv : ConversionFormat.Mp4,
            _ => current == ConversionFormat.Mp3 ? ConversionFormat.Flac : ConversionFormat.Mp3,
        };
    }

    /// <summary>拡張子だけで決めず、中身を調べて種類を判定する（映像のない MP4 は音声として扱う）。</summary>
    private async Task<MediaKind> DetectKindAsync(string path)
    {
        var byExtension = MediaKinds.FromPath(path);
        if (byExtension == MediaKind.Image) return MediaKind.Image;
        if (_tools is null) return byExtension;
        try
        {
            var probe = await FfmpegRunner.ProbeAsync(_tools, path, CancellationToken.None);
            if (probe.Video.Any() && byExtension != MediaKind.Audio) return MediaKind.Video;
            if (probe.Audio.Any()) return MediaKind.Audio;
            return byExtension == MediaKind.Unknown ? MediaKind.Unknown : byExtension;
        }
        catch (FfmpegException)
        {
            return byExtension == MediaKind.Video || byExtension == MediaKind.Audio ? byExtension : MediaKind.Unknown;
        }
    }

    private ConversionFormat? SelectedTarget =>
        FormatBox.SelectedIndex >= 0 && FormatBox.SelectedIndex < _targets.Count ? _targets[FormatBox.SelectedIndex] : null;

    private async void OnFormatChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_input is null || SelectedTarget is not { } target)
        {
            QualityPanel.Visibility = MethodBox.Visibility = Visibility.Collapsed;
            return;
        }
        // JPEG なら品質、SVG なら作り方を選べるようにする（仕様決定事項 D25・D26）
        QualityPanel.Visibility = target == ConversionFormat.Jpeg ? Visibility.Visible : Visibility.Collapsed;
        MethodBox.Visibility = target == ConversionFormat.Svg ? Visibility.Visible : Visibility.Collapsed;
        FileNameBox.Text = Path.GetFileName(ConversionPaths.Suggest(_input, target));
        await PrepareAsync(_input, target);
    }

    private void OnQualityChanged(object sender, Microsoft.UI.Xaml.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        // 画面を作る途中（InitializeComponent の中）でも呼ばれるため、表示の部品がまだないことがある
        if (QualityText is not null) QualityText.Text = ((int)Math.Round(e.NewValue)).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>選んだ JPEG の品質（0～100）。</summary>
    private int SelectedJpegQuality => (int)Math.Clamp(Math.Round(QualitySlider.Value), 0, 100);

    /// <summary>選んだ SVG の作り方。</summary>
    private SvgExportMethod SelectedSvgMethod =>
        MethodBox.SelectedIndex >= 0 && MethodBox.SelectedIndex < _svgMethods.Length ? _svgMethods[MethodBox.SelectedIndex].Method : SvgExportMethod.Embed;

    /// <summary>変換前に入力を調べる（仕様 §9.2）。注意書きは画面に出さない（仕様決定事項 D24）。</summary>
    private async Task PrepareAsync(string input, ConversionFormat target)
    {
        _prepareCts?.Cancel();
        var cts = _prepareCts = new CancellationTokenSource();
        _preparation = null;
        StartButton.IsEnabled = false;
        ResetResult();
        AnalyzingText.Visibility = Visibility.Visible;
        StatusText.Text = "";
        try
        {
            if (_kind == MediaKind.Image)
            {
                var svgScale = SelectedSvgScale;
                _preparation = await Task.Run(() => ImageConverter.Prepare(input, target, svgScale, cts.Token), cts.Token);
            }
            else
            {
                _preparation = await MediaConverter.PrepareAsync(_tools!, input, target, cts.Token);
            }
            if (cts.IsCancellationRequested) return;
            StartButton.IsEnabled = true;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            if (cts.IsCancellationRequested) return;
            AppLog.Warn("変換の準備に失敗しました", ex);
            StatusText.Text = Describe(ex);
        }
        finally
        {
            if (!cts.IsCancellationRequested) AnalyzingText.Visibility = Visibility.Collapsed;
        }
    }

    private void OnOutputTextChanged(object sender, TextChangedEventArgs e) => ResetResult();

    // ---- 変換の実行 ----

    private async void OnStartClick(object sender, RoutedEventArgs e)
    {
        if (_input is null || _preparation is null) return;
        var folder = FolderBox.Text.Trim();
        var name = FileNameBox.Text.Trim();
        if (name.Length == 0 || name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            StatusText.Text = "ファイル名に使えない文字が含まれているか、空です。";
            return;
        }
        if (!Directory.Exists(folder))
        {
            StatusText.Text = "保存先フォルダが見つかりません。";
            return;
        }
        var output = Path.Combine(folder, name);
        if (ConversionPaths.IsSameFile(_input, output))
        {
            // 元ファイルは上書きしない（仕様 §9.1）
            output = ConversionPaths.MakeUnique(output);
            FileNameBox.Text = Path.GetFileName(output);
        }
        var overwrite = false;
        if (File.Exists(output))
        {
            switch (await AskExistingAsync(Path.GetFileName(output)))
            {
                case ContentDialogResult.Primary:
                    overwrite = true;
                    break;
                case ContentDialogResult.Secondary:
                    output = ConversionPaths.MakeUnique(output);
                    FileNameBox.Text = Path.GetFileName(output);
                    break;
                default:
                    return;
            }
        }

        _converting = true;
        _convertCts = new CancellationTokenSource();
        SetConvertingUi(true);
        StatusText.Text = "変換しています";
        var progress = new Progress<double>(p =>
        {
            Progress.Value = p;
            if (!_convertCts.IsCancellationRequested) StatusText.Text = $"変換しています {p:P0}";
        });
        try
        {
            _conversionTask = _preparation switch
            {
                ImageConversionPreparation img => ImageConverter.ExecuteAsync(
                    img with { JpegQuality = SelectedJpegQuality, SvgMethod = SelectedSvgMethod }, output, overwrite, _tools, progress, _convertCts.Token),
                MediaConversionPreparation media => MediaConverter.ExecuteAsync(_tools!, media, output, overwrite, progress, _convertCts.Token),
                _ => Task.CompletedTask,
            };
            await _conversionTask;
            _lastOutput = output;
            StatusText.Text = $"変換が完了しました：{Path.GetFileName(output)}";
            OpenFolderButton.Visibility = OpenResultButton.Visibility = Visibility.Visible;
        }
        catch (OperationCanceledException)
        {
            StatusText.Text = "変換をキャンセルしました。";
        }
        catch (Exception ex)
        {
            AppLog.Error("変換に失敗しました", ex);
            StatusText.Text = Describe(ex);
        }
        finally
        {
            _converting = false;
            SetConvertingUi(false);
            if (_closeAfterCancel) Close();
        }
    }

    private static string Describe(Exception ex) => ex switch
    {
        FfmpegException f => f.Message + "（詳細はログに記録しました）",
        NotSupportedException or InvalidOperationException or InvalidDataException or SvgException => ex.Message,
        UnauthorizedAccessException => "保存先に書き込む権限がありません。",
        IOException io => $"ファイルの読み書きに失敗しました：{io.Message}",
        SharpGen.Runtime.SharpGenException => "画像を読み書きできませんでした。対応していない形式か、ファイルが壊れている可能性があります。",
        _ => "変換に失敗しました。（詳細はログに記録しました）",
    };

    private async Task<ContentDialogResult> AskExistingAsync(string name)
    {
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "同じ名前のファイルがあります",
            Content = $"「{name}」は既にあります。どうしますか？",
            PrimaryButtonText = "上書き",
            SecondaryButtonText = "連番で保存",
            CloseButtonText = "キャンセル",
            DefaultButton = ContentDialogButton.Secondary,
            RequestedTheme = ElementTheme.Dark,
        };
        return await dialog.ShowAsync();
    }

    private void SetConvertingUi(bool converting)
    {
        Progress.Visibility = converting ? Visibility.Visible : Visibility.Collapsed;
        if (converting) Progress.Value = 0;
        StartButton.Visibility = converting ? Visibility.Collapsed : Visibility.Visible;
        CancelButton.Visibility = converting ? Visibility.Visible : Visibility.Collapsed;
        CancelButton.IsEnabled = true;
        FormatBox.IsEnabled = ScaleBox.IsEnabled = MethodBox.IsEnabled = QualitySlider.IsEnabled = !converting;
        BrowseInputButton.IsEnabled = BrowseFolderButton.IsEnabled = !converting;
        FolderBox.IsEnabled = FileNameBox.IsEnabled = !converting;
    }

    private void ResetResult()
    {
        if (_converting) return;
        _lastOutput = null;
        OpenFolderButton.Visibility = OpenResultButton.Visibility = Visibility.Collapsed;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _convertCts?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "キャンセルしています";
    }

    private async void OnWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!_converting) return;
        args.Cancel = true;
        var dialog = new ContentDialog
        {
            XamlRoot = Content.XamlRoot,
            Title = "変換中です",
            Content = "変換を中止して閉じますか？途中のファイルは残しません。",
            PrimaryButtonText = "中止して閉じる",
            CloseButtonText = "続ける",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = ElementTheme.Dark,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            _closeAfterCancel = true;
            _convertCts?.Cancel();
        }
    }

    // ---- ファイル・フォルダの選択 ----

    private async void OnBrowseInputClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FileOpenPicker(AppWindow.Id);
            picker.FileTypeFilter.Add("*");
            var result = await picker.PickSingleFileAsync();
            if (result is not null && !string.IsNullOrEmpty(result.Path)) await SetInputAsync(result.Path);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"ファイルを選択できませんでした：{ex.Message}";
        }
    }

    private async void OnBrowseFolderClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var picker = new FolderPicker(AppWindow.Id);
            var result = await picker.PickSingleFolderAsync();
            if (result is not null && !string.IsNullOrEmpty(result.Path)) FolderBox.Text = result.Path;
        }
        catch (Exception ex)
        {
            StatusText.Text = $"フォルダを選択できませんでした：{ex.Message}";
        }
    }

    private void OnOpenFolderClick(object sender, RoutedEventArgs e)
    {
        if (_lastOutput is null) return;
        try
        {
            var psi = new ProcessStartInfo("explorer.exe") { UseShellExecute = false };
            psi.ArgumentList.Add($"/select,{_lastOutput}");
            Process.Start(psi);
        }
        catch (Exception ex)
        {
            StatusText.Text = $"フォルダを開けませんでした：{ex.Message}";
        }
    }

    private async void OnOpenResultClick(object sender, RoutedEventArgs e)
    {
        if (_lastOutput is not null) await _openInViewer(_lastOutput);
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    [LibraryImport("user32.dll")]
    private static partial uint GetDpiForWindow(IntPtr hwnd);
}
