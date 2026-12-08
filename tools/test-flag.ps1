<#
.SYNOPSIS
  試験でアプリを起動するときの「実行中」の印（フラグファイル）を扱う。ほかのアプリの試験とぶつからないようにする。

.DESCRIPTION
  開発者の PC では、試験でアプリを起動する前に、共通の「実行中」フォルダにほかのアプリの印（アプリ名.txt）が
  ないことを確かめ、自分の印（MediaViewer.txt）を置いてから起動し、終わったら（うまくいかなかったときも）消す決まりにしている。
  このファイルを読み込む（. ./tools/test-flag.ps1）と、次の関数が使える。

  - Enter-TestFlag -Kind <試験の種類>：ほかの印が消えるのを待ってから、自分の印を置く。
  - Exit-TestFlag：自分の印を消す（このプロセスが置いた印だけ）。

  印のフォルダは、環境変数 MEDIAVIEWER_TEST_FLAG_DIR。なければ、リポジトリと同じ階層の「_共通事項\実行中」。
  フォルダがない PC（GitHub Actions など）では何もしない。
  外側のスクリプトが印を持っている間は、環境変数 MEDIAVIEWER_TEST_FLAG_HELD を子のプロセスにも伝え、子では何もしない
  （中で別の試験のスクリプトを呼んでも、自分の印を待ち続けないため）。
  ほかのアプリの印は、そのアプリが止まっていても消さない。
#>

$MediaViewerTestFlagFile = 'MediaViewer.txt'
$MediaViewerTestFlagRepo = Split-Path -Parent $PSScriptRoot

function Get-TestFlagDir {
    if ($env:MEDIAVIEWER_TEST_FLAG_DIR) { return $env:MEDIAVIEWER_TEST_FLAG_DIR }
    return Join-Path (Split-Path -Parent $MediaViewerTestFlagRepo) '_共通事項\実行中'
}

function Get-TestFlagOwner([string] $path) {
    # 印に書いたプロセス番号（読めなければ $null）
    try {
        $text = [IO.File]::ReadAllText($path)
        if ($text -match 'プロセス：(\d+)') { return [int]$Matches[1] }
    }
    catch { }
    return $null
}

function Get-OtherTestFlags([string] $dir) {
    return @(Get-ChildItem -LiteralPath $dir -Filter '*.txt' -File -ErrorAction SilentlyContinue |
        Where-Object Name -ne $MediaViewerTestFlagFile)
}

function Enter-TestFlag {
    param(
        [Parameter(Mandatory)] [string] $Kind,
        [int] $TimeoutMinutes = 30
    )
    if ($env:MEDIAVIEWER_TEST_FLAG_HELD) { return }
    $dir = Get-TestFlagDir
    if (-not (Test-Path -LiteralPath $dir -PathType Container)) {
        Write-Host "印のフォルダ（$dir）がないので、印は扱いません。"
        return
    }
    $own = Join-Path $dir $MediaViewerTestFlagFile
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    $told = $false
    while ($true) {
        # 前に落ちて残った自分の印（置いたプロセスがもう無い）は消す
        if (Test-Path -LiteralPath $own) {
            $owner = Get-TestFlagOwner $own
            if ($owner -and -not (Get-Process -Id $owner -ErrorAction SilentlyContinue)) {
                Write-Host "前の試験で残ったメディアビューワーの印を消します（プロセス $owner は終わっています）。"
                Remove-Item -LiteralPath $own -Force -ErrorAction SilentlyContinue
            }
        }
        $others = Get-OtherTestFlags $dir
        if ($others.Count -eq 0 -and -not (Test-Path -LiteralPath $own)) {
            $text = "アプリ：MediaViewer（メディアビューワー）`r`n試験：$Kind`r`n開始：$((Get-Date).ToString('yyyy-MM-dd HH:mm:ss'))`r`nプロセス：$PID`r`n"
            $placed = $false
            try {
                # 同じ名前の印がもうあれば失敗する開き方で、同時に置こうとしても片方だけが置ける
                $stream = [IO.File]::Open($own, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::Read)
                try {
                    $bytes = [Text.UTF8Encoding]::new($false).GetBytes($text)
                    $stream.Write($bytes, 0, $bytes.Length)
                }
                finally { $stream.Dispose() }
                $placed = $true
            }
            catch [IO.IOException] { }
            if ($placed) {
                # 置いた後にもう一度確かめ、同じときにほかの印が置かれていたら、自分のを消して待ち直す
                if ((Get-OtherTestFlags $dir).Count -eq 0) {
                    $env:MEDIAVIEWER_TEST_FLAG_HELD = "$PID"
                    return
                }
                Remove-Item -LiteralPath $own -Force -ErrorAction SilentlyContinue
            }
        }
        $names = @((Get-OtherTestFlags $dir) | ForEach-Object Name) + @(if (Test-Path -LiteralPath $own) { $MediaViewerTestFlagFile })
        if ((Get-Date) -gt $deadline) {
            throw "ほかの試験が $TimeoutMinutes 分たっても終わらないので、起動をやめます（印：$($names -join '、')）。長く残っている場合は、開発者に知らせてください。"
        }
        if (-not $told) {
            Write-Host "ほかの試験が終わるのを待っています（印：$($names -join '、')）。"
            $told = $true
        }
        Start-Sleep -Seconds 5
    }
}

function Exit-TestFlag {
    if ($env:MEDIAVIEWER_TEST_FLAG_HELD -ne "$PID") { return }
    $own = Join-Path (Get-TestFlagDir) $MediaViewerTestFlagFile
    if ((Test-Path -LiteralPath $own) -and (Get-TestFlagOwner $own) -eq $PID) {
        Remove-Item -LiteralPath $own -Force -ErrorAction SilentlyContinue
    }
    Remove-Item Env:MEDIAVIEWER_TEST_FLAG_HELD -ErrorAction SilentlyContinue
}
