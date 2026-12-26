# Process limits for anything this repository runs: a wall-clock timeout, a CPU-time cap and a
# working-set cap. A program that exceeds one of them is killed and the caller is told why, so a
# runaway test (or a runaway benchmark) cannot sit on the machine.
#
#   . .\tests\limits.ps1
#   $r = Invoke-WithLimits -Exe .\bin\Debug\net10.0\knot.exe -Arguments @('run', 'app.knot')
#   $r.ExitCode; $r.Killed; $r.Reason; $r.PeakMB; $r.CpuSeconds; $r.StdOut; $r.StdErr
#
# The defaults are generous for the tests here (nothing in the suite runs longer than a second or
# allocates more than a few hundred megabytes) and still tight enough to stop a runaway.

function Read-RedirectFile([string]$path) {
    for ($i = 0; $i -lt 20; $i++) {
        try {
            if (-not (Test-Path $path)) { return '' }
            return [System.IO.File]::ReadAllText($path)
        } catch {
            Start-Sleep -Milliseconds 25
        }
    }
    return ''
}

function Invoke-WithLimits {
    param(
        [Parameter(Mandatory = $true)][string]$Exe,
        [string[]]$Arguments = @(),
        [int]$TimeoutSeconds = 30,
        [int]$MaxCpuSeconds = 30,
        [int]$MaxWorkingSetMB = 2048,
        [string]$WorkingDirectory = '',
        [string]$StdInFile = '',
        [string]$StdOutFile = '',
        [string]$StdErrFile = ''
    )

    $tag = [guid]::NewGuid().ToString('N').Substring(0, 8)
    $temp = Join-Path ([System.IO.Path]::GetTempPath()) "knot-limits-$tag"
    New-Item -ItemType Directory -Force -Path $temp | Out-Null
    if ($StdOutFile -eq '') { $StdOutFile = Join-Path $temp 'out.txt' }
    if ($StdErrFile -eq '') { $StdErrFile = Join-Path $temp 'err.txt' }
    if ($StdInFile -eq '') { $StdInFile = Join-Path $temp 'empty.txt'; [System.IO.File]::WriteAllText($StdInFile, '') }

    $start = @{
        FilePath = $Exe
        PassThru = $true
        NoNewWindow = $true
        RedirectStandardInput = $StdInFile
        RedirectStandardOutput = $StdOutFile
        RedirectStandardError = $StdErrFile
    }
    if ($Arguments.Count -gt 0) {
        $quoted = $Arguments | ForEach-Object { if ($_ -match '\s') { '"' + $_ + '"' } else { $_ } }
        $start.ArgumentList = ($quoted -join ' ')
    }
    if ($WorkingDirectory -ne '') { $start.WorkingDirectory = $WorkingDirectory }

    $proc = $null
    try {
        $proc = Start-Process @start
        # PowerShell 5.1: ExitCode is only readable after the handle has been cached, and it has to
        # be cached while the process is still alive
        $null = $proc.Handle
    } catch {
        Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue
        return [pscustomobject]@{
            ExitCode = -1; Killed = $true; Reason = "could not start: $($_.Exception.Message)"
            PeakMB = 0; CpuSeconds = 0; Seconds = 0; StdOut = ''; StdErr = ''
        }
    }

    $watch = [System.Diagnostics.Stopwatch]::StartNew()
    $peak = 0
    $cpu = 0.0
    $reason = ''
    while (-not $proc.HasExited) {
        $p = Get-Process -Id $proc.Id -ErrorAction SilentlyContinue
        if ($p) {
            try { if ($p.PeakWorkingSet64 -gt $peak) { $peak = $p.PeakWorkingSet64 } } catch { }
            try { if ($p.WorkingSet64 -gt $peak) { $peak = $p.WorkingSet64 } } catch { }
            try { $cpu = $p.TotalProcessorTime.TotalSeconds } catch { }
            if ($peak -gt ($MaxWorkingSetMB * 1MB)) { $reason = "working set over $MaxWorkingSetMB MB"; break }
            if ($cpu -gt $MaxCpuSeconds) { $reason = "CPU time over $MaxCpuSeconds s"; break }
        }
        if ($watch.Elapsed.TotalSeconds -gt $TimeoutSeconds) { $reason = "wall clock over $TimeoutSeconds s"; break }
        Start-Sleep -Milliseconds 40
    }
    $watch.Stop()

    $killed = $false
    if ($reason -ne '') {
        $killed = $true
        try { if (-not $proc.HasExited) { $proc.Kill() } } catch { }
    }
    try { $null = $proc.WaitForExit(5000) } catch { }

    $exit = -1
    try { if ($proc.HasExited) { $exit = $proc.ExitCode } } catch { }

    # The child's handles close asynchronously with its exit, so a read can still fail for a moment.
    # An empty file is a legitimate answer (plenty of programs print nothing), so only the *failed*
    # read is retried.
    $out = Read-RedirectFile $StdOutFile
    $err = Read-RedirectFile $StdErrFile
    Remove-Item $temp -Recurse -Force -ErrorAction SilentlyContinue

    [pscustomobject]@{
        ExitCode = $exit
        Killed = $killed
        Reason = $reason
        PeakMB = [math]::Round($peak / 1MB, 1)
        CpuSeconds = [math]::Round($cpu, 3)
        Seconds = [math]::Round($watch.Elapsed.TotalSeconds, 3)
        StdOut = $out
        StdErr = $err
    }
}

# A short human-readable line for a run, for test scripts and benchmarks to print.
function Format-LimitsResult([string]$What, $Result) {
    if ($Result.Killed) {
        return ("{0}: KILLED after {1} s (peak {2} MB, cpu {2} s) - {3}" -f $What, $Result.Seconds, $Result.PeakMB, $Result.CpuSeconds, $Result.Reason)
    }
    return ("{0}: exit {1}, {2} s, peak {3} MB, cpu {4} s" -f $What, $Result.ExitCode, $Result.Seconds, $Result.PeakMB, $Result.CpuSeconds)
}
