<#
.SYNOPSIS
  SVG 用の DLL（mvsvg.dll）を作る。手元の確認と GitHub Actions（CI・リリース）で共通に使う。

.DESCRIPTION
  1. native/mvsvg（resvg と vtracer の上に作った、アプリ用の小さな入口）を Rust でビルドする。
     使う部品（resvg・vtracer と、それらが使う部品）は crates.io から取り、Cargo.lock に記録した版とチェックサムで照合する
     （--locked。記録と違う版・中身なら止まる）。
  2. mvsvg.dll と、使った部品のライセンス表記（THIRD-PARTY-NOTICES-SVG.txt）を出力先へ置く。

.PARAMETER Output
  出力先のフォルダ。既定は tools/resvg-dl/bin（Git の対象外）。アプリのビルドはここから DLL を複写する。
#>
param(
    [string] $Output
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$crate = Join-Path $root 'native/mvsvg'
if (-not $Output) { $Output = Join-Path $root 'tools/resvg-dl/bin' }
$Output = [IO.Path]::GetFullPath($Output)

# ---- 1. ビルド ----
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
    & cargo build --release --locked
    if ($LASTEXITCODE -ne 0) { throw 'mvsvg.dll のビルドに失敗しました。' }

    # ---- 2. 出力とライセンス表記 ----
    New-Item -ItemType Directory -Force $Output | Out-Null
    Copy-Item (Join-Path $crate 'target/release/mvsvg.dll') $Output -Force

    # cargo の出力は UTF-8。日本語を含むフォルダの場所を正しく読むため、読み取りのときだけ UTF-8 として受け取る
    $savedEncoding = [Console]::OutputEncoding
    try {
        [Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
        $metadataJson = & cargo metadata --format-version 1 --locked --filter-platform x86_64-pc-windows-msvc
        if ($LASTEXITCODE -ne 0) { throw '使っている部品の一覧を取得できませんでした。' }
    }
    finally {
        [Console]::OutputEncoding = $savedEncoding
    }
    $metadata = $metadataJson | ConvertFrom-Json
}
finally {
    Pop-Location
}

$used = @{}
foreach ($node in $metadata.resolve.nodes) { $used[$node.id] = $true }
$packages = $metadata.packages | Where-Object { $used.ContainsKey($_.id) -and $_.name -ne 'mvsvg' } | Sort-Object name, version
$licensePattern = '^(LICEN[CS]E|COPYING|UNLICENSE|NOTICE)([-_.].*)?$'
# Apache License 2.0 の条文（ライセンスのファイルを同梱していない部品の表記に使う）
$apacheText = Join-Path $PSScriptRoot 'Apache-2.0.txt'

$text = [Text.StringBuilder]::new()
[void]$text.AppendLine('メディアビューワー SVG 部品（mvsvg.dll）のサードパーティ通知')
[void]$text.AppendLine('================================================================')
[void]$text.AppendLine('')
$versionOf = { param($name) ($metadata.packages | Where-Object name -eq $name | Select-Object -First 1).version }
[void]$text.AppendLine("mvsvg.dll は resvg $(& $versionOf 'resvg')（https://github.com/linebender/resvg）・vtracer $(& $versionOf 'vtracer')（https://github.com/visioncortex/vtracer）と、以下の部品を使って作っています。")
[void]$text.AppendLine('各部品は、それぞれのライセンスに従います。以下に部品ごとのライセンスと、配布元のライセンスの条文を載せます。')
[void]$text.AppendLine('')
foreach ($p in $packages) {
    [void]$text.AppendLine('------------------------------------------------------------')
    [void]$text.AppendLine("$($p.name) $($p.version)")
    [void]$text.AppendLine("  ライセンス: $($p.license)")
    if ($p.repository) { [void]$text.AppendLine("  $($p.repository)") }
    $dir = Split-Path $p.manifest_path
    $files = Get-ChildItem $dir -File | Where-Object { $_.Name -match $licensePattern } | Sort-Object Name
    if (-not $files) {
        # 配布物にライセンスのファイルがない部品（vtracer など）：Apache-2.0 で使えるなら、その条文と著作者を載せる
        if ($p.license -notmatch '(^|[\s(])Apache-2\.0([\s)]|$)') {
            throw "$($p.name) のライセンスのファイルが見つかりません。表記を確認してください。"
        }
        $authors = ($p.authors | ForEach-Object { ($_ -replace '<[^>]*>', '').Trim() }) -join '、'
        [void]$text.AppendLine("  著作者: $authors")
        [void]$text.AppendLine('  （この部品の配布物にはライセンスのファイルがないため、Apache License 2.0 の条文を載せます）')
        $files = @(Get-Item $apacheText)
    }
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
