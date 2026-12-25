# Release (NativeAOT) vs Debug (framework-dependent, JIT): what does the release build buy?
#
#   dotnet build
#   dotnet publish knot.csproj -c Release -r win-x64 -p:KnotNative=true
#   dotnet publish lsp\knot-lsp.csproj -c Release -r win-x64 -p:KnotNative=true
#   .\tests\bench-release-vs-debug.ps1
#
# Every number is wall clock of a whole process, so it includes the ~31 ms PowerShell spends
# spawning anything; the "spawn floor" line below is the baseline to subtract.

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot

$cliRelease = Join-Path $repo 'bin\Release\net10.0\win-x64\publish\knot.exe'
$cliDebug = Join-Path $repo 'bin\Debug\net10.0\knot.exe'
$lspRelease = Join-Path $repo 'lsp\bin\Release\net10.0\win-x64\publish\knot-lsp.exe'
$lspDebug = Join-Path $repo 'lsp\bin\Debug\net10.0\knot-lsp.exe'

foreach ($exe in @($cliRelease, $cliDebug, $lspRelease, $lspDebug)) {
    if (-not (Test-Path $exe)) {
        Write-Host "missing $exe - build (and publish) first" -ForegroundColor Red
        exit 1
    }
}

function Measure-Command([string]$exe, [string[]]$arguments, [int]$runs) {
    # warm up: the JIT build pays for the tiered compilation of the first run
    & $exe @arguments *> $null
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    for ($i = 0; $i -lt $runs; $i++) { & $exe @arguments *> $null }
    $sw.Stop()
    return [math]::Round($sw.Elapsed.TotalMilliseconds / $runs, 1)
}

function Get-Size([string]$exe) {
    # a framework-dependent build is an apphost (158 KB) plus the real code in the .dll beside it
    $bytes = (Get-Item $exe).Length
    $dll = [System.IO.Path]::ChangeExtension($exe, '.dll')
    if (Test-Path $dll) { $bytes += (Get-Item $dll).Length }
    return "$([math]::Round($bytes / 1KB, 0)) KB"
}

# ---------------------------------------------------------------- spawn floor
$floor = Measure-Command "$env:SystemRoot\System32\where.exe" @('/?') 20

# ---------------------------------------------------------------- the CLI
$traits = Join-Path $repo 'tests\cases\traits.knot'
$generics = Join-Path $repo 'tests\cases\generics.knot'
$loops = Join-Path $repo 'tests\cases\loops.knot'
$comptime = Join-Path $repo 'tests\cases\comptime_prelude.knot'

$rows = @(
    @{ Label = 'knot version'; Args = @('version'); Runs = 20 },
    @{ Label = 'knot check traits.knot'; Args = @('check', $traits); Runs = 20 },
    @{ Label = 'knot check generics.knot'; Args = @('check', $generics); Runs = 20 },
    @{ Label = 'knot check comptime_prelude.knot'; Args = @('check', $comptime); Runs = 15 },
    @{ Label = 'knot run loops.knot'; Args = @('run', $loops); Runs = 10 }
)

Write-Host ""
Write-Host "knot.exe            Debug $((Get-Size $cliDebug).PadLeft(7))   Release $((Get-Size $cliRelease).PadLeft(7))" -ForegroundColor Cyan
Write-Host ("{0,-40} {1,10} {2,10} {3,8}" -f 'workload', 'Debug', 'Release', 'speedup')
foreach ($row in $rows) {
    $debug = Measure-Command $cliDebug $row.Args $row.Runs
    $release = Measure-Command $cliRelease $row.Args $row.Runs
    $faster = if ($release -gt 0) { [math]::Round($debug / $release, 1) } else { 0 }
    Write-Host ("{0,-40} {1,8} ms {2,8} ms {3,7}x" -f $row.Label, $debug, $release, $faster)
}

# ---------------------------------------------------------------- the language server
# A minimal session: initialize -> didOpen (compiles) -> hover -> shutdown. The opened document is
# the real 6-file package fixture, so the compile number is not rounded down to nothing; the
# server logs the compile time it measured itself, which is the number the editor feels.
$lspFixture = Join-Path $repo 'tests\lsp\packages\main.knot'
$lspFixtureText = [System.IO.File]::ReadAllText($lspFixture)
$lspFixtureUri = ([System.Uri]$lspFixture).AbsoluteUri

function Invoke-Session([string]$exe) {
    $uri = $lspFixtureUri
    $text = $lspFixtureText
    $escaped = $text.Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
    $frames = @()
    $frames += '{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"processId":null,"rootUri":null,"capabilities":{}}}'
    $frames += '{"jsonrpc":"2.0","method":"initialized","params":{}}'
    $frames += '{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $uri + '","languageId":"knot","version":1,"text":"' + $escaped + '"}}}'
    $frames += '{"jsonrpc":"2.0","id":2,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $uri + '"},"position":{"line":5,"character":11}}}'
    $frames += '{"jsonrpc":"2.0","id":3,"method":"shutdown","params":null}'
    $frames += '{"jsonrpc":"2.0","method":"exit","params":null}'
    $session = ''
    foreach ($frame in $frames) {
        $bytes = [System.Text.Encoding]::UTF8.GetBytes($frame)
        $session += "Content-Length: $($bytes.Length)`r`n`r`n$frame"
    }
    $in = Join-Path $env:TEMP 'knot-bench-in.txt'
    $out = Join-Path $env:TEMP 'knot-bench-out.txt'
    $err = Join-Path $env:TEMP 'knot-bench-err.txt'
    [System.IO.File]::WriteAllBytes($in, [System.Text.Encoding]::UTF8.GetBytes($session))
    $sw = [System.Diagnostics.Stopwatch]::StartNew()
    $proc = Start-Process -FilePath $exe -NoNewWindow -PassThru -RedirectStandardInput $in `
        -RedirectStandardOutput $out -RedirectStandardError $err
    if (-not $proc.WaitForExit(20000)) { $proc.Kill() }
    $sw.Stop()
    $log = Get-Content $err -Raw -ErrorAction SilentlyContinue
    $compile = if ($log -match 'compiled \d+ file\(s\) in (\d+) ms') { [int]$Matches[1] } else { -1 }
    return [pscustomobject]@{ Wall = $sw.Elapsed.TotalMilliseconds; Compile = $compile }
}

Write-Host ""
Write-Host "knot-lsp.exe        Debug $((Get-Size $lspDebug).PadLeft(7))   Release $((Get-Size $lspRelease).PadLeft(7))" -ForegroundColor Cyan
$sessions = @{}
foreach ($pair in @(@('Debug', $lspDebug), @('Release', $lspRelease))) {
    $null = Invoke-Session $pair[1]        # warm up
    $walls = @()
    $compiles = @()
    for ($i = 0; $i -lt 8; $i++) {
        $result = Invoke-Session $pair[1]
        $walls += $result.Wall
        if ($result.Compile -ge 0) { $compiles += $result.Compile }
    }
    $sessions[$pair[0]] = [pscustomobject]@{
        Wall = [math]::Round((($walls | Measure-Object -Average).Average), 1)
        Compile = if ($compiles.Count -gt 0) { [math]::Round((($compiles | Measure-Object -Average).Average), 1) } else { -1 }
    }
}
$d = $sessions['Debug']
$r = $sessions['Release']
$wallFaster = if ($r.Wall -gt 0) { [math]::Round($d.Wall / $r.Wall, 1) } else { 0 }
Write-Host ("{0,-40} {1,8} ms {2,8} ms {3,7}x" -f 'whole session (spawn..exit)', $d.Wall, $r.Wall, $wallFaster)
# the release build compiles the same package in under a millisecond, so the ratio is meaningless:
# print both raw numbers instead of dividing by something that rounds to zero
$fasterText = if ($r.Compile -gt 0) { "{0,6}x" -f [math]::Round($d.Compile / $r.Compile, 1) } else { '  (sub-ms)' }
Write-Host ("{0,-40} {1,8} ms {2,8} ms {3}" -f 'its own first compile (server log)', $d.Compile, $r.Compile, $fasterText)

Write-Host ""
Write-Host ("spawn floor (where.exe /?): {0} ms - subtract it from every number above" -f $floor) -ForegroundColor DarkGray
Write-Host ""
