# メディアビューワー（MediaViewer）

画像・動画・音声を、同じ画面・同じ操作で扱う Windows 向けの軽量メディアビューワーです。
画像の色管理（埋め込みICC・広色域・HDR／自動色管理）を最重要の品質要件としています。

- 開発者：三玉春樹 / はるたまプロジェクト
- アカウント：https://x.com/MitamaHaruki
- 対象OS：Windows 11 24H2 以降（x64）
- ライセンス：GNU General Public License v3.0 以降（[LICENSE](LICENSE)）。Windows App SDK とのリンクについて GPLv3 第7条の追加許可あり（[LICENSE-ADDITIONAL-PERMISSION.txt](LICENSE-ADDITIONAL-PERMISSION.txt)）

> 最新版は [Releases](https://github.com/MitamaHaruki/MediaViewer/releases/latest) から入手できます。

## インストール

1. [Releases](https://github.com/MitamaHaruki/MediaViewer/releases/latest) から `MediaViewer-x.y.z-x64.msi` をダウンロードして実行します。
2. 全ユーザー共通で `C:\Program Files\MediaViewer\` にインストールされます（インストール先は変更できます）。管理者権限の確認（ユーザーアカウント制御）が表示されます。
3. スタートメニューの「メディアビューワー」から起動します。対応するファイルの「プログラムから開く」にも追加されます（既定のアプリは変更しません。Windows の設定 → アプリ → 既定のアプリ で選べます）。

コード署名証明書を使っていないため、ダウンロードや初回の実行時に Microsoft Defender SmartScreen の警告が表示されることがあります。その場合は「詳細情報」→「実行」を選んでください。

アンインストールは Windows の設定 → アプリ → インストールされているアプリ から行います。設定ファイル（`%LocalAppData%\MediaViewer`）は残ります。

## 更新

- 起動後しばらくしてから、GitHub Releases の最新の安定版を確認します（前回の確認から約24時間は確認しません。「ヘルプ → 更新を確認」ではすぐに確認します）。
- 新しい版があれば自動でダウンロードし、ファイルのサイズ・SHA-256・署名（ECDSA P-256、公開鍵はアプリに埋め込み）を確認します。確認できないファイルは使いません。
- 既定では、アプリを終了するときに更新します（ほかのウィンドウが開いている間は更新しません）。「今すぐ再起動して更新」や、終了時に確認する設定も選べます（設定 → 更新設定）。
- 更新は別のプログラム（`MediaViewer.Updater.exe`）が行い、インストーラーの実行時に管理者権限の確認が表示されます。更新後に新しい版が正常に起動するかを確かめ、起動しなければ直前の版に戻します。途中で失敗した場合は Windows Installer が元の状態に戻します。
- 更新しても設定は消えません。通信できない環境や GitHub の利用制限中でも、更新以外の機能はそのまま使えます。

## 主な機能

- **画像の色管理**：埋め込み ICC プロファイル（sRGB・Display P3・Adobe RGB などの広色域、CMYK、グレー）、PNG の cICP・gAMA/cHRM、EXIF の色空間指定に対応。SDR のモニターではモニターの ICC プロファイルへ変換し、Windows の HDR／自動色管理が有効なときは二重の色変換をせず、広色域のまま表示します。HDR 画像（PNG の PQ / BT.2020）も表示できます。
- **画像**：EXIF の向き、透過（アルファ）、8000×6000 などの大きな画像。SVG（.svg・.svgz）も開けます。SVG は拡大しても粗くならないよう、見えている範囲を描き直します。
- **動画・音声**：FFmpeg でデコード（対応する形式はハードウェアデコード）。開くと自動で再生し、最後で停止します（リピートも可能）。複数の音声トラックの切り替え、音声のアルバムアート表示（なければ音符アイコン）。
- **共通の操作**：画像と動画を同じ操作で拡大縮小・移動（マウス・タッチ）。同じフォルダ内の前後のファイルへの移動（画像のみ・動画のみ・音声のみの絞り込み）、仮想フルスクリーン、右クリックメニュー。
- **サイドバー**：表示中のファイルがあるフォルダの中身を、サムネイル付きの一覧、またはサムネイルだけの2列で表示します。画像のみ・音声のみなどの絞り込みと連動します（初回は閉じています。開閉の状態と表示形式は次回も引き継ぎます）。項目をエクスプローラーなどへドラッグすると、そのファイルをコピーできます。
- **スライドショー・連続再生**：「画像のみ」で絞り込んでいるときはスライドショー（画像の切り替えはクロスフェード）、「動画のみ」「音声のみ」のときは連続再生ができます。絞り込みが「すべて」でも、フォルダの中が画像だけ・動画だけ・音声だけなら使えます。リピートが ON なら最後のファイルの次は最初に戻ります。
- **印刷**：表示中の画像を、色管理したうえで用紙に収めて印刷します（Windows の印刷画面でプレビューできます）。
- **形式の変換**：元のファイルは上書きしません。動画・音声は、できる限り再エンコードせずに変換します。SVG は 1・2・4・8 倍から大きさを選んで画像にできます。画像は SVG にもでき、画素をそのまま埋め込むか、輪郭をなぞって図形にするか（イラスト・写真・白黒）を選べます。JPEG の品質は 0～100 から選べます（初期値 92）。
- **トリミング**：右クリックメニューの「トリミング」で、画像の切り抜く範囲を枠とつまみで決め、右下のアイコンから「名前を付けて保存」「上書き保存」（確認あり）「クリップボードにコピー」ができます。Shift を押しながらドラッグすると縦横比を保ちます。編集中の右クリックで、正方形（1:1）・横長（16:9）・縦長（9:16）の範囲や、幅・高さを指定した範囲にできます。
- **自動更新**：GitHub Releases から新しい版を確認し、署名を確かめてから、アプリの終了時に更新します。
- **軽量**：起動は約0.3秒、何も開いていないときの CPU 使用率はほぼ 0%（[測定結果](docs/Phase6_検証報告.md)）。ウィンドウは複数開けます。

設定は `%LocalAppData%\MediaViewer\settings.json` に保存されます（インストール先とは別の場所のため、更新しても消えません）。

## 対応ファイル

| 種類 | 開ける拡張子 | 変換で保存できる形式 |
|---|---|---|
| 画像 | .png .jpg .jpeg .jpe .jfif .bmp .dib .gif .webp .tif .tiff .svg .svgz | PNG・JPEG・BMP・GIF・WebP・TIFF・SVG（SVG から SVG へは除く） |
| 動画 | .mp4 .m4v .mkv .mov .avi .webm | MP4・MKV・MOV・AVI・WebM |
| 音声 | .mp3 .wav .flac .m4a .aac .ogg .oga .opus | MP3・WAV・FLAC・M4A・OGG |

上の表にない拡張子のファイルも、画像または動画・音声として読める場合は開けます。

## 操作方法

アプリの「ヘルプ → 操作方法」でも確認できます。

| 操作 | マウス・キーボード | タッチ |
|---|---|---|
| ファイルを開く | `Ctrl+O`、ドラッグ＆ドロップ | 「ファイルを開く」ボタン |
| 拡大・縮小 | マウスホイール | ピンチアウト／ピンチイン |
| 移動（拡大中） | 左ドラッグ | 1本指でドラッグ |
| フィット ↔ 等倍 | ダブルクリック | ダブルタップ |
| 倍率を元に戻す | `Ctrl+0`、フィットボタン | フィットボタン |
| 前／次のファイル | `PageUp`／`PageDown`（画像表示中は `←`／`→` も可） | 横にスワイプ（フィット表示のとき） |
| 再生／一時停止 | `Space` | 再生ボタン |
| 停止（先頭へ戻る） | 停止ボタン | 停止ボタン |
| リピートの ON／OFF（動画・音声、スライドショー） | `R` | リピートボタン |
| スライドショー／連続再生 | `F5`（`Esc` で終了） | スライドショー（連続再生）ボタン |
| 早送り・巻き戻し（動画・音声） | `→`／`←`（5秒。「設定 → 一般設定」で 10・30 秒に変更可） | シークバー |
| 音量・ミュート | `↑`／`↓`、`M` | 音量スライダー、スピーカーボタン |
| サイドバー（フォルダ内の一覧） | `Ctrl+B`（見出しの横のボタンで一覧／サムネイル2列を切り替え） | サイドバーボタン |
| ファイルをコピー（サイドバーから） | 項目をエクスプローラーなどへドラッグ | 項目を長押ししてからドラッグ |
| 印刷（画像） | `Ctrl+P` | メニュー「ファイル → 印刷」 |
| トリミング（画像） | 右クリック →「トリミング」、枠をドラッグ（`Shift` で縦横比を保つ。編集中の右クリックで正方形・横長・縦長・サイズ指定・リセット・キャンセル。`Esc` でやめる） | 長押し →「トリミング」、枠をドラッグ（編集中の長押しで同じメニュー） |
| メニューを出す | 右クリック | 長押し |
| フルスクリーン | `F11`（`Esc` で戻る） | フルスクリーンボタン |

スライドショーは「表示 → 移動フィルター」が「画像のみ」のとき、連続再生は「動画のみ」「音声のみ」のときに使えます。「すべて」のときも、フォルダの中が画像だけならスライドショー、動画だけ・音声だけなら連続再生を使えます（テキストなど対応していないファイルは数えません）。リピートが ON なら最後のファイルの次は最初に戻り、OFF なら最後で止まります。切り替え間隔（初期値5秒）は「設定 → 一般設定」で変更できます。

フルスクリーンでは、操作しないと約5秒で操作バーが隠れます。

## 既知の制約

- GIF・WebP のアニメーションは、最初のフレームだけを表示します。
- WebP の表示には Windows の WebP コーデック（Windows 11 に標準搭載）を使います。
- SVG のアニメーション・スクリプト・リンクには対応しません。文字は PC にあるフォントで描きます。安全のため、SVG から読む外部の画像は SVG と同じフォルダ（とその中）にあるものだけで、ネットワーク上の場所や URL の画像は読みません。
- 画像を「輪郭をなぞる」で SVG にすると、細かいところは元の画像と変わります。約400万画素を超える画像は、縮めてからなぞります（SVG の表示上の大きさは元の画像と同じです）。
- HDR の動画は SDR に変換して表示します（HDR の画像は HDR のまま表示できます）。
- トリミングは画像だけで、SVG と HDR の画像には使えません。上書き保存は、元と同じ形式で書ける1枚だけの画像（PNG・JPEG・BMP・GIF・TIFF・WebP）のときだけ使えます。
- 印刷できるのは画像だけです。HDR の画像は印刷できません。
- サイドバーの項目をドラッグしてほかのアプリへ渡すときは、このアプリの窓の外で離してください。このアプリの窓に重なっているほかの窓の上で離すと、このアプリ自身が受け取り、そのファイルを開きます（画面の部品 WinUI の仕組みによるもの）。
- コード署名証明書を使っていないため、初回のインストール時に SmartScreen の警告が出ることがあります。
- Program Files にインストールするため、更新の適用時に管理者権限の確認が出ます。

## ビルド方法

必要なもの：Windows 11、.NET SDK 10（10.0.403 以降）、Rust（rustup）、Visual Studio 2026 の「C++ によるデスクトップ開発」（または Build Tools の C++ の道具）。Rust と C++ の道具は、SVG の部品を作るのに使います（Windows の Rust は、リンクに Visual Studio の C++ の道具を使います）。C++ の道具は、配布用の発行で更新プログラム（Native AOT）を作るのにも使います。リポジトリ直下の `global.json` で、.NET 10 の SDK を使うよう決めています。.NET 11 などの新しい SDK が入っていても、ビルドには .NET 10 の SDK が使われます。

SVG の部品（`mvsvg.dll`）を先に作ります。resvg・vtracer などの部品を crates.io から取得し（初回のみ。インターネットへの接続が必要）、`native/mvsvg/Cargo.lock` に記録した照合値で中身を確かめてから、`native/mvsvg` を Rust でビルドして `tools/resvg-dl/bin`（Git 管理外）に置きます。アプリと試験のビルドは、そこから DLL を複写します。

```powershell
./build/resvg/build.ps1
```

```bash
dotnet build MediaViewer.slnx -c Debug
```

```bash
dotnet test tests/MediaViewer.Tests/MediaViewer.Tests.csproj
```

動画・音声の変換と WebP の保存には FFmpeg（ffmpeg.exe・ffprobe.exe）が必要です。開発中は次のいずれかに置きます：アプリと同じ場所の `ffmpeg` フォルダ、環境変数 `MEDIAVIEWER_FFMPEG_DIR` のフォルダ、またはリポジトリの `tools/ffmpeg-dl`（Git 管理外）。FFmpeg がない環境では、変換の結合テストは結論保留になります。

試験でアプリを起動するとき（手での確認・起動確認）は、`tools/run-test-app.ps1` を使います。ふだんの設定を書き換えないよう、試験用の設定・更新フォルダ（`%TEMP%\MediaViewer-test`）で起動します。開発者の PC では、ほかのアプリの試験とぶつからないよう、起動の前後に「実行中」の印（`tools/test-flag.ps1`）を置いて消します（印のフォルダがない環境では何もしません）。

```powershell
./tools/run-test-app.ps1
```

```powershell
./tools/run-test-app.ps1 -Exe artifacts/publish/MediaViewer.exe -HealthCheck
```

画面の操作の試験は、クリックやキー操作をしなくても、アプリ自身にさせられます（自己試験、`--self-test`）。トリミングと変換の画面を、本物のウィンドウの上で順に操作して確かめ、結果（`self-test.txt`）・画面の写真・部品の中身が真ん中にあるかを測った画像を出力先に残します。ウィンドウは前面に出さず、右上の画面（`-Monitor` で変えられます）に出ます。ふだんの設定・クリップボードには触れません。

```powershell
./tools/run-test-app.ps1 -SelfTest
```

```powershell
./tools/run-test-app.ps1 -SelfTest -Only crop -Output artifacts/self-test
```

配布用の発行（アプリ本体は自己完結・トリミング・ReadyToRun、更新プログラムは Native AOT。同梱する FFmpeg のフォルダを指定）：

```powershell
./build/publish.ps1 -Version 0.1.0 -Output artifacts/publish -FfmpegDir <ffmpeg.exe のあるフォルダ>
```

インストーラー（MSI）の作成（WiX Toolset v5）：

```bash
dotnet build installer/MediaViewer.Installer.wixproj --no-incremental -c Release -p:Version=0.1.0 -p:PublishDir=artifacts/publish/
```

### リリースの手順（開発者向け）

1. `Directory.Build.props` の `Version` を更新してコミットし、`main` へ push します。
2. 変更内容を書いた注釈付きタグを作って push します（例：`git tag -a v1.2.3 --cleanup=verbatim -F 変更内容.txt`、`git push origin v1.2.3`）。`--cleanup=verbatim` を付けないと、`## 新機能` のような `#` で始まる行（見出し）が消えます。
3. GitHub Actions の「リリース」が、テスト・発行・起動確認・MSI の作成・署名を行い、安定版として公開します。タグの説明文がリリースノートになります。

更新ファイルの署名に使う秘密鍵は、リポジトリの Secrets（`UPDATE_SIGNING_KEY`）に登録しています。対になる公開鍵は `src/MediaViewer.Core/Updates/UpdateConfiguration.cs` にあります（古い版のアプリは別の鍵で署名した更新を受け付けないため、鍵は作り直さない前提です）。

同梱する FFmpeg は「FFmpeg ビルド」のワークフロー（`build/ffmpeg/build.sh`、MSYS2）で作り、プレリリースとして公開しています。

## 構成

```text
MediaViewer.slnx
├─ src/MediaViewer.App       WinUI 3 の画面・入力・再生制御
├─ src/MediaViewer.Core      UI非依存のロジック（表示倍率・前後移動・設定・変換・更新・ログ）
├─ src/MediaViewer.Imaging   画像デコード（WIC）・ICC色変換（Direct2D）・scRGB描画（Direct3D 11）
├─ src/MediaViewer.Updater   更新プログラム（MSI の適用・起動確認・ロールバック、Native AOT）
├─ tests/MediaViewer.Tests   単体テスト（色変換の数値検証、更新ファイルの検証を含む）
├─ installer/                MSI インストーラー（WiX Toolset v5）
├─ native/mvsvg              SVG の部品（resvg で描き、vtracer で画像の輪郭をなぞる Rust の DLL）
├─ build/                    発行スクリプト、配布用 FFmpeg・SVG の部品のビルド手順
└─ tools/                    アイコン生成・リリース署名・ライセンス文（RTF）生成のツール、試験用の起動スクリプト（開発用）
```

アイコンを差し替えるときは、元画像（`アイコン.png`）を更新して次を実行します。

```bash
dotnet run --project tools/IconBuilder/IconBuilder.csproj -- アイコン.png src/MediaViewer.App/Assets
```

仕様は `MediaViewer_開発指示書.md`、合意済みの変更は [MediaViewer_仕様決定事項.md](MediaViewer_仕様決定事項.md) を参照してください。

## 外部ライブラリ

外部ライブラリとそのライセンスは [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) を参照してください（アプリの「ヘルプ → このアプリについて」からも開けます）。
