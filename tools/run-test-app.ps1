<#
.SYNOPSIS
  試験用の設定でアプリを起動する。起動の前後に「実行中」の印（tools/test-flag.ps1）を扱う。

.DESCRIPTION
  ふだんの設定（%LocalAppData%\MediaViewer）を書き換えないよう、試験用の設定ファイルと更新のフォルダ
  （%TEMP%\MediaViewer-test）を使う。環境変数 MEDIAVIEWER_SETTINGS_PATH・MEDIAVIEWER_UPDATES_DIR が
  すでにあれば、それを使う。
  -HealthCheck のときは起動確認（--health-check）をして、その終了コードで終わる。
  それ以外は、アプリが閉じられるまで待ってから印を消す。

.PARAMETER Exe
  起動する MediaViewer.exe。既定は開発用の Debug 版（src/MediaViewer.App/bin/x64/Debug の下）。
  公開用と同じ作り方で作ったものを確かめるときは、build/publish.ps1 の出力先の MediaViewer.exe を指定する。

.PARAMETER HealthCheck
  起動確認だけをする。結果は %LocalAppData%\MediaViewer\logs の最新の記録にも出る。

.PARAMETER File
  開くファイル。

.PARAMETER Kind
  印に書く試験の種類（既定は「起動確認」または「手での確認」）。

.EXAMPLE
  ./tools/run-test-app.ps1 -Exe artifacts/publish/MediaViewer.exe -HealthCheck
#>
param(
    [string] $Exe,
    [switch] $HealthCheck,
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
if (-not $Kind) { $Kind = if ($HealthCheck) { '起動確認' } else { '手での確認' } }

$testDir = Join-Path ([IO.Path]::GetTempPath()) 'MediaViewer-test'
New-Item -ItemType Directory -Force (Join-Path $testDir 'updates') | Out-Null
if (-not $env:MEDIAVIEWER_SETTINGS_PATH) { $env:MEDIAVIEWER_SETTINGS_PATH = Join-Path $testDir 'settings.json' }
if (-not $env:MEDIAVIEWER_UPDATES_DIR) { $env:MEDIAVIEWER_UPDATES_DIR = Join-Path $testDir 'updates' }

Enter-TestFlag -Kind $Kind
try {
    $arguments = @()
    if ($HealthCheck) { $arguments += '--health-check' }
    if ($File) { $arguments += '"' + [IO.Path]::GetFullPath($File) + '"' }
    $start = Get-Date
    $p = if ($arguments.Count -gt 0) { Start-Process -FilePath $Exe -ArgumentList $arguments -PassThru } else { Start-Process -FilePath $Exe -PassThru }
    Write-Host "起動しました（プロセス $($p.Id)）：$Exe"
    $p.WaitForExit()
    $code = $p.ExitCode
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
