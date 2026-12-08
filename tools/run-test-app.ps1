<#
.SYNOPSIS
  試験用の設定でアプリを起動する。起動の前後に「実行中」の印（tools/test-flag.ps1）を扱う。

.DESCRIPTION
  ふだんの設定（%LocalAppData%\MediaViewer）を書き換えないよう、試験用の設定ファイルと更新のフォルダ
  （%TEMP%\MediaViewer-test）を使う。環境変数 MEDIAVIEWER_SETTINGS_PATH・MEDIAVIEWER_UPDATES_DIR が
  すでにあれば、それを使う。
  -HealthCheck のときは起動確認（--health-check）をして、その終了コードで終わる。
  -SelfTest のときは自己試験（--self-test）をして、結果（self-test.txt）を表示し、その終了コードで終わる。
  自己試験はクリックやキー操作を使わず、アプリの中からメニューやボタンを押して確かめる（仕様決定事項 D29）。
  それ以外は、アプリが閉じられるまで待ってから印を消す。

.PARAMETER Exe
  起動する MediaViewer.exe。既定は開発用の Debug 版（src/MediaViewer.App/bin/x64/Debug の下）。
  公開用と同じ作り方で作ったものを確かめるときは、build/publish.ps1 の出力先の MediaViewer.exe を指定する。

.PARAMETER HealthCheck
  起動確認だけをする。結果は %LocalAppData%\MediaViewer\logs の最新の記録にも出る。

.PARAMETER SelfTest
  自己試験をする。ウィンドウは -Monitor の画面に、入力の対象を奪わずに出る。

.PARAMETER Output
  自己試験の結果を書くフォルダ。既定は %TEMP%\MediaViewer-test\self-test-<日時>。

.PARAMETER Only
  自己試験で行う組（crop・convert・session）。省略するとすべて行う。

.PARAMETER Monitor
  自己試験のウィンドウを出す画面（primary・top-right・top-left・bottom-right・bottom-left）。既定は top-right。

.PARAMETER TimeoutMinutes
  自己試験・起動確認を待つ長さ（分）。過ぎたら試験用のアプリを閉じて失敗とする。既定は 10。

.PARAMETER File
  開くファイル。

.PARAMETER Kind
  印に書く試験の種類（既定は「起動確認」または「手での確認」）。

.EXAMPLE
  ./tools/run-test-app.ps1 -Exe artifacts/publish/MediaViewer.exe -HealthCheck

.EXAMPLE
  ./tools/run-test-app.ps1 -SelfTest -Only crop
#>
param(
    [string] $Exe,
    [switch] $HealthCheck,
    [switch] $SelfTest,
    [string] $Output,
    [string[]] $Only,
    [string] $Monitor = 'top-right',
    [double] $TimeoutMinutes = 10,
    [string] $File,
    [string] $Kind
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot 'test-flag.ps1')

if (-not $Exe) {
    $Exe = Get-ChildItem (Join-Path $root 'src/MediaViewer.App/bin/x64/Debug') -Recurse -Filter 'MediaViewer.exe' -ErrorAction SilentlyContinue |
        Sort-Object LastWriteTime -Descending | Select-Object -First 1 -ExpandProperty FullName
    if (-not $Exe) { throw '開発用のアプリが見つかりません。先に dotnet build でアプリを作ってください。' }
}
$Exe = [IO.Path]::GetFullPath($Exe)
if (-not (Test-Path -LiteralPath $Exe)) { throw "アプリが見つかりません：$Exe" }
if ($HealthCheck -and $SelfTest) { throw '-HealthCheck と -SelfTest は一緒に使えません。' }
if (-not $Kind) { $Kind = if ($HealthCheck) { '起動確認' } elseif ($SelfTest) { '自己試験' } else { '手での確認' } }

$testDir = Join-Path ([IO.Path]::GetTempPath()) 'MediaViewer-test'
New-Item -ItemType Directory -Force (Join-Path $testDir 'updates') | Out-Null
if (-not $env:MEDIAVIEWER_SETTINGS_PATH) { $env:MEDIAVIEWER_SETTINGS_PATH = Join-Path $testDir 'settings.json' }
if (-not $env:MEDIAVIEWER_UPDATES_DIR) { $env:MEDIAVIEWER_UPDATES_DIR = Join-Path $testDir 'updates' }

if ($SelfTest) {
    if (-not $Output) { $Output = Join-Path $testDir ('self-test-' + (Get-Date -Format 'yyyyMMdd-HHmmss')) }
    $Output = [IO.Path]::GetFullPath($Output)
}

Enter-TestFlag -Kind $Kind
try {
    $arguments = @()
    if ($HealthCheck) { $arguments += '--health-check' }
    if ($SelfTest) {
        $arguments += '--self-test', ('"' + $Output + '"')
        if ($Only) { $arguments += '--only', (($Only | ForEach-Object { $_ -split ',' }) -join ',') }
        if ($Monitor) { $arguments += '--monitor', $Monitor }
    }
    if ($File) { $arguments += '"' + [IO.Path]::GetFullPath($File) + '"' }
    $start = Get-Date
    $p = if ($arguments.Count -gt 0) { Start-Process -FilePath $Exe -ArgumentList $arguments -PassThru } else { Start-Process -FilePath $Exe -PassThru }
    Write-Host "起動しました（プロセス $($p.Id)）：$Exe"
    if ($HealthCheck -or $SelfTest) {
        if (-not $p.WaitForExit([int]($TimeoutMinutes * 60000))) {
            # 閉じるのは、ここで起動した試験用のアプリだけ
            Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue
            throw "$TimeoutMinutes 分たっても終わらないため、試験用のアプリを閉じました（プロセス $($p.Id)）"
        }
    }
    else {
        $p.WaitForExit()
    }
    $code = $p.ExitCode
    if ($SelfTest) {
        $report = Join-Path $Output 'self-test.txt'
        if (Test-Path -LiteralPath $report) { Get-Content -LiteralPath $report -Encoding utf8 }
        Write-Host "結果のフォルダ：$Output"
        if ($code -ne 0) { throw "自己試験に失敗しました（終了コード $code）" }
        Write-Host '自己試験：OK'
    }
    if ($HealthCheck) {
        $logs = Join-Path $env:LOCALAPPDATA 'MediaViewer/logs'
        Get-ChildItem $logs -Filter *.log -ErrorAction SilentlyContinue | Where-Object LastWriteTime -ge $start |
            Sort-Object LastWriteTime | Select-Object -Last 1 | Get-Content
        if ($code -ne 0) { throw "起動確認に失敗しました（終了コード $code）" }
        Write-Host '起動確認：OK'
    }
}
finally {
    Exit-TestFlag
}
