# The Boehm collector in the C backend: build one allocation-heavy program twice, once with
# `--gc` and once without, and check the two properties that matter -
#   1. both print the same thing (the collector must not change program behaviour), and
#   2. the peak working set of the --gc build is a small fraction of the leaking build's.
#
#   pwsh tests/test-gc.ps1
#
# The script skips itself (exit 0) when the C toolchain cannot find the Boehm collector (gc.h /
# libgc); see README, "C backend: Boehm GC", for how to build bdwgc for MinGW.

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'bin\Debug\net10.0\knot.exe'
if (-not (Test-Path $exe)) { $exe = Join-Path $repo 'bin\Release\net10.0\win-x64\publish\knot.exe' }
if (-not (Test-Path $exe)) {
    Write-Host "knot.exe not found: run 'dotnet build' first" -ForegroundColor Red
    exit 1
}

$work = Join-Path ([System.IO.Path]::GetTempPath()) 'knot-gc-test'
if (Test-Path $work) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force -Path $work | Out-Null

# Does this toolchain have bdwgc? A probe is cheaper than a failed build later.
$probeC = Join-Path $work 'probe.c'
Set-Content -Path $probeC -Encoding ascii -Value "#include <gc.h>`nint main(void) { GC_INIT(); void* p = GC_MALLOC(8); return p == 0; }"
$probeExe = Join-Path $work 'probe.exe'
& gcc -O2 -std=c99 -DGC_THREADS -DGC_BUILTIN_ATOMIC $probeC -o $probeExe -lgc 2>$null | Out-Null
if ($LASTEXITCODE -ne 0 -or -not (Test-Path $probeExe)) {
    Write-Host "skip: the Boehm collector is not available to gcc (no gc.h / libgc)" -ForegroundColor DarkGray
    exit 0
}

# Roughly half a gigabyte of garbage, a few hundred bytes live at a time: the strings double
# twelve times per outer iteration, so each iteration allocates ~128 KB and keeps only the last.
$source = Join-Path $work 'garbage.knot'
Set-Content -Path $source -Encoding ascii -Value @'
package garbage

public func main() {
    total := 0
    for i := 0; i < 2000; i++ {
        s := "0123456789abcdef"
        for k := 0; k < 12; k++ {
            s = s + s
        }
        total = total + len(s)
    }
    println(total)
}
'@

function Build([string]$target, [string[]]$extra) {
    $arguments = @('build', $source, '-o', $target) + $extra
    $text = & $exe @arguments 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $target)) {
        Write-Host ("FAIL: knot build {0} failed" -f ($extra -join ' ')) -ForegroundColor Red
        Write-Host ($text.Trim() -split "`n" | Select-Object -First 6 | Out-String).Trim()
        exit 1
    }
}

# Peak working set has to be sampled while the process is alive; Windows keeps the real peak, so a
# 40 ms poll catches it as long as the program runs for a while. (Not named 'Measure': that is a
# PowerShell alias for Measure-Object, and an alias wins over a function of the same name.)
function Measure-Run([string]$target) {
    $p = Start-Process -FilePath $target -PassThru -NoNewWindow -RedirectStandardOutput (Join-Path $work ((Split-Path -Leaf $target) + '.out'))
    $peak = 0
    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    while (-not $p.HasExited) {
        $q = Get-Process -Id $p.Id -ErrorAction SilentlyContinue
        if ($q -and $q.PeakWorkingSet64 -gt $peak) { $peak = $q.PeakWorkingSet64 }
        Start-Sleep -Milliseconds 40
    }
    $watch.Stop()
    [pscustomobject]@{
        Peak = $peak
        Ms = $watch.ElapsedMilliseconds
        Out = (Get-Content -Raw (Join-Path $work ((Split-Path -Leaf $target) + '.out'))) -replace "`r`n", "`n"
    }
}

$plain = Join-Path $work 'garbage_plain.exe'
$collected = Join-Path $work 'garbage_gc.exe'
Build $plain @()
Build $collected @('--gc')

$a = Measure-Run $plain
$b = Measure-Run $collected

$fail = 0
if ($a.Out.TrimEnd() -ne $b.Out.TrimEnd()) {
    Write-Host "FAIL: the two builds print different output" -ForegroundColor Red
    Write-Host ("  leaking build: [{0}]" -f $a.Out.Trim()) -ForegroundColor DarkYellow
    Write-Host ("  --gc build:    [{0}]" -f $b.Out.Trim()) -ForegroundColor DarkYellow
    $fail++
}

$ratio = if ($a.Peak -gt 0) { $a.Peak / [Math]::Max(1, $b.Peak) } else { 0 }
Write-Host ("leaking  peak {0,8:N1} MiB  {1,6} ms" -f ($a.Peak / 1MB), $a.Ms)
Write-Host ("--gc    peak {0,8:N1} MiB  {1,6} ms  ({2:N0}x smaller)" -f ($b.Peak / 1MB), $b.Ms, $ratio)
if ($ratio -lt 5) {
    Write-Host "FAIL: --gc did not make the peak working set much smaller" -ForegroundColor Red
    $fail++
}

Write-Host ""
if ($fail -eq 0) {
    Write-Host "passed: 2  failed: 0"
    exit 0
}
Write-Host ("passed: {0}  failed: {1}" -f (2 - $fail), $fail)
exit 1
