# Differential tester: the interpreter and the C++ backend have to agree.
#
#   powershell tests/test-differential.ps1              # 40 seeds, starting at 1
#   powershell tests/test-differential.ps1 -Seeds 200   # more of them
#   powershell tests/test-differential.ps1 -Start 500 -Seeds 100
#
# For every seed it generates a random program ('knot gen <seed>'), runs it through the interpreter
# and - if the program compiles - builds and runs it through the C++ backend, then compares what
# came out: the bytes on stdout, the exit code and the message on stderr (the file, line and column
# of a runtime error are compared too).
#
# A program that does not compile is *not* a failure: the generator is type directed, not a proof,
# so it is counted and skipped. A program the two backends disagree about is a bug in one of them;
# the program and the C++ it produced are left in the work directory for a repro.

param(
    [int]$Start = 1,
    [int]$Seeds = 40,
    [string]$WorkDir = '',
    [switch]$Gc,
    [switch]$Verbose
)

$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'bin\Debug\net10.0\knot.exe'
. (Join-Path $PSScriptRoot 'limits.ps1')

if (-not (Test-Path $exe)) {
    Write-Host "knot.exe not found: run 'dotnet build' first" -ForegroundColor Red
    exit 2
}
if ($WorkDir -eq '') { $WorkDir = Join-Path ([System.IO.Path]::GetTempPath()) 'knot-diff' }
New-Item -ItemType Directory -Force -Path $WorkDir | Out-Null

# -Gc runs the same programs under the Boehm collector: it must not change what they print. A
# probe build is cheaper than a failed one later, and it is the compiler itself that says whether
# the toolchain can find gc.h / libgc.
$buildExtra = @()
if ($Gc) {
    $probe = Join-Path $WorkDir 'gc-probe.knot'
    $probeExe = Join-Path $WorkDir 'gc-probe.exe'
    [System.IO.File]::WriteAllText($probe, "public func main() {`n    println(1)`n}`n")
    $null = & $exe build $probe -o $probeExe --gc 2>&1
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $probeExe)) {
        Write-Host "skip: this toolchain has no Boehm collector (no gc.h / libgc)" -ForegroundColor DarkGray
        exit 0
    }
    $buildExtra += '--gc'
}

# Both sides print 'path:line:col: kind: message'. The path is spelled differently - the interpreter
# echoes what it was handed, the native exe its own file name - so compare everything after it.
function Get-Message([string]$text) {
    $line = (($text -replace "`r`n", "`n").Trim() -split "`n")[0]
    if ($line -match '^.*?:\d+:\d+:\s+(.*)$') { return $Matches[1] }
    return $line
}

# The first line that differs, so the report says what actually went wrong.
function Get-FirstDiff([string]$a, [string]$b) {
    $left = ($a -replace "`r`n", "`n").TrimEnd() -split "`n"
    $right = ($b -replace "`r`n", "`n").TrimEnd() -split "`n"
    for ($i = 0; $i -lt [Math]::Max($left.Count, $right.Count); $i++) {
        $l = if ($i -lt $left.Count) { $left[$i] } else { '<missing>' }
        $r = if ($i -lt $right.Count) { $right[$i] } else { '<missing>' }
        if ($l -cne $r) { return ("line {0}: interpreter '{1}' vs c++ '{2}'" -f ($i + 1), $l, $r) }
    }
    return 'the same line by line'
}

$pass = 0
$fail = 0
$skip = 0
$failures = @()

for ($i = 0; $i -lt $Seeds; $i++) {
    $seed = $Start + $i
    $program = Join-Path $WorkDir "seed$seed.knot"
    $nativeExe = Join-Path $WorkDir "seed$seed.exe"
    foreach ($stale in @($program, $nativeExe, (Join-Path $WorkDir "seed$seed.cpp"))) {
        Remove-Item $stale -Force -ErrorAction SilentlyContinue
    }

    # the generator writes straight to the file: no text decoding in between
    $gen = Invoke-WithLimits -Exe $exe -Arguments @('gen', "$seed") -WorkingDirectory $repo `
        -StdOutFile $program -TimeoutSeconds 30
    if ($gen.Killed -or $gen.ExitCode -ne 0) {
        Write-Host ("FAIL seed {0}: 'knot gen' exited {1}" -f $seed, $gen.ExitCode) -ForegroundColor Red
        Write-Host $gen.StdErr
        $fail++
        continue
    }

    $interp = Invoke-WithLimits -Exe $exe -Arguments @('run', $program) -WorkingDirectory $repo -TimeoutSeconds 30
    if ($interp.Killed) {
        Write-Host ("FAIL seed {0}: interpreter KILLED - {1}" -f $seed, $interp.Reason) -ForegroundColor Red
        Write-Host ("  repro: knot run {0}" -f $program)
        $fail++
        $failures += $seed
        continue
    }

    # A program the checker rejects says nothing about the two backends agreeing: count it and move
    # on. 'runtime error: ' and 'panic: ' both contain 'error: ', so look for a plain compiler one.
    $rejected = ($interp.StdErr -match ': error: ') -and ($interp.StdErr -notmatch 'runtime error: |panic: ')
    if ($rejected) {
        $skip++
        if ($Verbose) { Write-Host ("skip seed {0}: does not compile" -f $seed) -ForegroundColor DarkGray }
        continue
    }

    $build = Invoke-WithLimits -Exe $exe -Arguments (@('build', $program, '-o', $nativeExe) + $buildExtra) `
        -WorkingDirectory $repo -TimeoutSeconds 300
    if ($build.Killed) {
        Write-Host ("FAIL seed {0}: 'knot build' KILLED - {1}" -f $seed, $build.Reason) -ForegroundColor Red
        $fail++
        $failures += $seed
        continue
    }
    if ($build.ExitCode -ne 0) {
        # the interpreter accepted the program, so the C++ backend owes us a build
        Write-Host ("FAIL seed {0}: the interpreter ran it, the C++ build failed" -f $seed) -ForegroundColor Red
        Write-Host $build.StdErr
        Write-Host ("  repro: knot build {0} -o {1}" -f $program, $nativeExe)
        $fail++
        $failures += $seed
        continue
    }

    $native = Invoke-WithLimits -Exe $nativeExe -Arguments @() -WorkingDirectory $WorkDir -TimeoutSeconds 30
    if ($native.Killed) {
        Write-Host ("FAIL seed {0}: the native exe was KILLED - {1}" -f $seed, $native.Reason) -ForegroundColor Red
        Write-Host ("  repro: {0}" -f $nativeExe)
        $fail++
        $failures += $seed
        continue
    }

    $problems = @()
    if ($interp.ExitCode -ne $native.ExitCode) {
        $problems += ("exit code: interpreter {0}, c++ {1}" -f $interp.ExitCode, $native.ExitCode)
    }
    if ($interp.StdOut -cne $native.StdOut) {
        $problems += "stdout differs - " + (Get-FirstDiff $interp.StdOut $native.StdOut)
    }
    $interpErr = Get-Message $interp.StdErr
    $nativeErr = Get-Message $native.StdErr
    if ($interpErr -cne $nativeErr) {
        $problems += ("stderr differs: interpreter '{0}' vs c++ '{1}'" -f $interpErr, $nativeErr)
    }

    if ($problems.Count -eq 0) {
        $pass++
        if ($Verbose) {
            Write-Host ("ok   seed {0} (exit {1}, {2} bytes of output)" -f $seed, $interp.ExitCode, $interp.StdOut.Length)
        } else {
            Write-Host ("{0} " -f $seed) -NoNewline
        }
    } else {
        $fail++
        $failures += $seed
        Write-Host ""
        Write-Host ("FAIL seed {0}" -f $seed) -ForegroundColor Red
        foreach ($problem in $problems) { Write-Host ("  " + $problem) -ForegroundColor Red }
        Write-Host ("  repro: knot run {0}" -f $program)
    }
}

if (-not $Verbose) { Write-Host "" }
Write-Host ("differential: {0} passed, {1} failed, {2} did not compile (seeds {3}..{4}{5})" -f `
    $pass, $fail, $skip, $Start, ($Start + $Seeds - 1), $(if ($Gc) { ', --gc' } else { '' }))
if ($fail -gt 0) {
    Write-Host ("failing seeds: {0}" -f ($failures -join ', ')) -ForegroundColor Red
    Write-Host ("the programs and the C++ they produced are in {0}" -f $WorkDir)
    exit 1
}
exit 0
