using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace MediaViewer.App.SelfTest;

/// <summary>
/// 変換の画面の試験（仕様 §9、仕様決定事項 D24〜D26）。右クリックのメニューの「変換」で開き、
/// JPEG の品質・SVG の作り方（埋め込む・輪郭をなぞる）を選んで変換し、できたファイルを確かめる。
/// 保存先は出力先のフォルダにする（参照のボタンは Windows の画面を出すので押さない）。
/// </summary>
internal sealed partial class SelfTestRunner
{
    private async Task ConvertChecks()
    {
        var blocks = Path.Combine(_work, "convert.png");
        await CreateBlocksAsync(blocks);
        if (!await OpenImage(blocks, 1600, 1000)) return;

        Check(await PickContextMenu(ViewerCenter(), "変換"), "右クリックのメニューの「変換」を押す");
        if (!await WaitUntil(() => _window.TestConversionWindow is not null) || _window.TestConversionWindow is not { } window)
        {
            Check(false, "変換の画面が開く");
            return;
        }
        var start = Named<Button>(window, "StartButton");
        Check(await WaitUntil(() => window.Content is FrameworkElement { IsLoaded: true } && start.IsEnabled, 20000), "変換の画面が開き、入力を調べ終わる");
        Check(SameDisplay(window, _window), "変換の画面が、試験の窓と同じ画面に出る（利用者の作業の邪魔をしない）");
        Check(Named<TextBox>(window, "InputBox").Text == blocks, "入力に表示中のファイルが入っている");
        var format = Named<ComboBox>(window, "FormatBox");
        var formats = (format.ItemsSource as IEnumerable<string> ?? []).ToList();
        Check(formats.Contains("SVG（.svg）") && formats.Contains("JPEG（.jpg）"), $"出力形式に SVG と JPEG がある（{string.Join("・", formats)}）");
        Check(format.SelectedItem as string == "JPEG（.jpg）", $"PNG の画像では、初めは JPEG が選ばれている（{format.SelectedItem}）");
        Check(Named<FrameworkElement>(window, "QualityPanel").Visibility == Visibility.Visible
            && Named<FrameworkElement>(window, "MethodBox").Visibility == Visibility.Collapsed, "JPEG では品質を選べて、SVG の作り方は出ない");
        await Shot(window, "変換_開いた");

        await CheckCentered("変換：参照（入力）", Named<Button>(window, "BrowseInputButton"));
        await CheckCentered("変換：参照（保存先）", Named<Button>(window, "BrowseFolderButton"));
        await CheckCentered("変換：変換開始", start);
        await CheckCentered("変換：閉じる", Named<Button>(window, "CloseButton"));
        await CheckComboCentered("変換：出力形式", format);

        Named<TextBox>(window, "FolderBox").Text = _folder;

        // JPEG の品質：低いほど小さいファイルになる
        var slider = Named<Slider>(window, "QualitySlider");
        Check(slider.Value == 92, $"JPEG の品質の初めの値が 92（{slider.Value}）");
        slider.Value = 10;
        Check(Named<TextBlock>(window, "QualityText").Text == "10", "品質の数字の表示が変わる");
        var low = await Convert(window, "変換_品質10.jpg");
        slider.Value = 95;
        var high = await Convert(window, "変換_品質95.jpg");
        if (low is not null && high is not null)
        {
            var (lowPicture, highPicture) = (await TestPictures.ReadAsync(low), await TestPictures.ReadAsync(high));
            Check(lowPicture.Width == 1600 && highPicture.Width == 1600, "JPEG に変換した画像が 1600×1000");
            var (lowSize, highSize) = (new FileInfo(low).Length, new FileInfo(high).Length);
            Check(lowSize < highSize, $"品質 10 のほうが品質 95 より小さいファイルになる（{lowSize:N0}・{highSize:N0} バイト）");
        }

        // SVG：作り方を選べる
        format.SelectedIndex = formats.IndexOf("SVG（.svg）");
        Check(await WaitUntil(() => start.IsEnabled, 20000), "SVG を選ぶと、入力を調べ直して変換できるようになる");
        var method = Named<ComboBox>(window, "MethodBox");
        var methods = (method.ItemsSource as IEnumerable<string> ?? []).ToList();
        Check(method.Visibility == Visibility.Visible && Named<FrameworkElement>(window, "QualityPanel").Visibility == Visibility.Collapsed,
            "SVG では作り方を選べて、品質は出ない");
        Check(Named<TextBox>(window, "FileNameBox").Text == "convert.svg", $"ファイル名が SVG の名前になる（{Named<TextBox>(window, "FileNameBox").Text}）");
        Note($"SVG の作り方：{string.Join("・", methods)}");
        await Shot(window, "変換_SVG");
        await CheckComboCentered("変換：作り方", method);

        method.SelectedIndex = 0;
        if (await Convert(window, "変換_埋め込み.svg") is { } embedded)
        {
            var text = await File.ReadAllTextAsync(embedded);
            Check(text.Contains("<svg", StringComparison.Ordinal) && text.Contains("<image", StringComparison.Ordinal), "「画像を埋め込む」で、画像を入れた SVG ができる");
        }
        if (methods.Count > 1)
        {
            method.SelectedIndex = 1;
            if (await Convert(window, "変換_なぞる.svg") is { } traced)
            {
                var text = await File.ReadAllTextAsync(traced);
                Check(text.Contains("<path", StringComparison.Ordinal) && !text.Contains("<image", StringComparison.Ordinal),
                    "「輪郭をなぞる（イラスト）」で、線と塗りだけの SVG ができる");
            }
        }
        else
        {
            Note("SVG の部品（mvsvg.dll）がないので、輪郭をなぞる変換は試しません");
        }

        Press(Named<Button>(window, "CloseButton"));
        Check(await WaitUntil(() => _window.TestConversionWindow is null), "「閉じる」で変換の画面が閉じる");
    }

    /// <summary>ファイル名を入れて「変換開始」を押し、終わるのを待つ。できたファイルの場所を返す（失敗したら null）。</summary>
    private async Task<string?> Convert(Window window, string name)
    {
        var output = Path.Combine(_folder, name);
        if (File.Exists(output)) File.Delete(output);
        Named<TextBox>(window, "FileNameBox").Text = name;
        var status = Named<TextBlock>(window, "StatusText");
        var start = Named<Button>(window, "StartButton");
        await WaitUntil(() => start.IsEnabled, 20000);
        Press(start);
        var done = await WaitUntil(() => status.Text == $"変換が完了しました：{name}" || (status.Text.Length > 0 && !status.Text.StartsWith("変換しています", StringComparison.Ordinal)), 120000);
        var ok = done && status.Text == $"変換が完了しました：{name}" && File.Exists(output);
        Check(ok, $"{name} に変換できる（{status.Text}）");
        return ok ? output : null;
    }
}
