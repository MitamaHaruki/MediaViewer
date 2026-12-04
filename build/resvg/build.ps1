<#
.SYNOPSIS
  SVG の描画用 DLL（mvsvg.dll）を作る。手元の確認と GitHub Actions（CI・リリース）で共通に使う。

.DESCRIPTION
  1. resvg の元のプログラム（依存する部品をすべて同梱した版）を resvg の公式の GitHub から取得する（取得済みなら使い回す）。
  2. 決めておいた SHA-256 と照合し、一致しなければ止める（改ざん・取り違えの検出）。
  3. native/mvsvg（resvg の上に作った、アプリ用の小さな入口）を、ネットワークに出ずに Rust でビルドする。
  4. mvsvg.dll と、使った部品のライセンス表記（THIRD-PARTY-NOTICES-SVG.txt）を出力先へ置く。

.PARAMETER Output
  出力先のフォルダ。既定は tools/resvg-dl/bin（Git の対象外）。アプリのビルドはここから DLL を複写する。
#>
param(
    [string] $Output
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$version = '0.50.0'
$archiveSha256 = '816086c4173ea575807a8a3cb6c13c44dcc989710a214f265ca3058471496d3c'
$archiveUrl = "https://github.com/linebender/resvg/releases/download/v$version/resvg-$version.tar.xz"

$work = Join-Path $root 'tools/resvg-dl'
$archive = Join-Path $work "download/resvg-$version.tar.xz"
$source = Join-Path $work "src/resvg-$version"
$crate = Join-Path $root 'native/mvsvg'
if (-not $Output) { $Output = Join-Path $work 'bin' }
$Output = [IO.Path]::GetFullPath($Output)

# ---- 1・2. 元のプログラムの取得と照合 ----
if (-not (Test-Path $archive)) {
    New-Item -ItemType Directory -Force (Split-Path $archive) | Out-Null
    Write-Host "resvg $version の元のプログラムを取得します：$archiveUrl"
    $partial = "$archive.part"
    Invoke-WebRequest -Uri $archiveUrl -OutFile $partial -UseBasicParsing
    Move-Item $partial $archive -Force
}
$actual = (Get-FileHash $archive -Algorithm SHA256).Hash.ToLowerInvariant()
if ($actual -ne $archiveSha256) {
    throw "resvg の元のプログラムの SHA-256 が一致しません（想定 $archiveSha256、実際 $actual）。$archive を消してからやり直してください。"
}

if (-not (Test-Path (Join-Path $source 'Cargo.lock'))) {
    $srcRoot = Split-Path $source
    if (Test-Path $source) { Remove-Item $source -Recurse -Force }
    New-Item -ItemType Directory -Force $srcRoot | Out-Null
    # Windows に付属の tar（bsdtar）は xz を展開できる
    & "$env:SystemRoot\System32\tar.exe" -xJf $archive -C $srcRoot
    if ($LASTEXITCODE -ne 0) { throw 'resvg の元のプログラムを展開できませんでした。' }
}

# ---- 3. ビルド ----
$cargoBin = Join-Path $env:USERPROFILE '.cargo\bin'
if (-not (Get-Command cargo -ErrorAction SilentlyContinue) -and (Test-Path $cargoBin)) {
    $env:PATH = "$cargoBin;$env:PATH"
}
if (-not (Get-Command cargo -ErrorAction SilentlyContinue)) {
    throw 'Rust（cargo）が見つかりません。rustup を入れてください（winget install --id Rustlang.Rustup）。'
}
# rust-toolchain.toml で決めた版を用意する（入っていれば何もしない）
$toolchain = (Select-String -Path (Join-Path $crate 'rust-toolchain.toml') -Pattern '^channel\s*=\s*"([^"]+)"').Matches[0].Groups[1].Value
& rustup toolchain install $toolchain --profile minimal --no-self-update 2>&1 | Out-Host
if ($LASTEXITCODE -ne 0) { throw "Rust $toolchain を用意できませんでした。" }

Push-Location $crate
try {
    & cargo build --release --locked --offline
    if ($LASTEXITCODE -ne 0) { throw 'mvsvg.dll のビルドに失敗しました。' }

    # ---- 4. 出力とライセンス表記 ----
    New-Item -ItemType Directory -Force $Output | Out-Null
    Copy-Item (Join-Path $crate 'target/release/mvsvg.dll') $Output -Force

    $metadata = & cargo metadata --format-version 1 --locked --offline --filter-platform x86_64-pc-windows-msvc | ConvertFrom-Json
    if ($LASTEXITCODE -ne 0) { throw '使っている部品の一覧を取得できませんでした。' }
}
finally {
    Pop-Location
}

$used = @{}
foreach ($node in $metadata.resolve.nodes) { $used[$node.id] = $true }
$packages = $metadata.packages | Where-Object { $used.ContainsKey($_.id) -and $_.name -ne 'mvsvg' } | Sort-Object name, version
$licensePattern = '^(LICEN[CS]E|COPYING|UNLICENSE|NOTICE)([-_.].*)?$'

$text = [Text.StringBuilder]::new()
[void]$text.AppendLine('メディアビューワー SVG 描画部品（mvsvg.dll）のサードパーティ通知')
[void]$text.AppendLine('================================================================')
[void]$text.AppendLine('')
[void]$text.AppendLine("mvsvg.dll は resvg $version（https://github.com/linebender/resvg）と、以下の部品を使って作っています。")
[void]$text.AppendLine('各部品は、それぞれのライセンスに従います。以下に部品ごとのライセンスと、配布元のライセンスの条文を載せます。')
[void]$text.AppendLine('')
foreach ($p in $packages) {
    [void]$text.AppendLine('------------------------------------------------------------')
    [void]$text.AppendLine("$($p.name) $($p.version)")
    [void]$text.AppendLine("  ライセンス: $($p.license)")
    if ($p.repository) { [void]$text.AppendLine("  $($p.repository)") }
    $dir = Split-Path $p.manifest_path
    $files = Get-ChildItem $dir -File | Where-Object { $_.Name -match $licensePattern } | Sort-Object Name
    if (-not $files) { throw "$($p.name) のライセンスのファイルが見つかりません。表記を確認してください。" }
    foreach ($f in $files) {
        [void]$text.AppendLine('')
        [void]$text.AppendLine("  --- $($f.Name) ---")
        [void]$text.AppendLine((Get-Content $f.FullName -Raw -Encoding utf8).TrimEnd())
    }
    [void]$text.AppendLine('')
}
$noticePath = Join-Path $Output 'THIRD-PARTY-NOTICES-SVG.txt'
[IO.File]::WriteAllText($noticePath, $text.ToString().Replace("`r`n", "`n").Replace("`n", "`r`n"), [Text.UTF8Encoding]::new($true))

$dll = Get-Item (Join-Path $Output 'mvsvg.dll')
Write-Host ("mvsvg.dll を作りました：{0}（{1:N0} バイト、部品 {2} 個）" -f $dll.FullName, $dll.Length, $packages.Count)
