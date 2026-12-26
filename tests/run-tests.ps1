# Knot test runner.
#   pwsh tests/run-tests.ps1            run all tests
#   pwsh tests/run-tests.ps1 -Update    regenerate the .out files from the current compiler
#
# cases/<name>.knot      must exit 0, print exactly <name>.out on stdout and nothing on stderr
# cases/<name>.files   optional list of files to pass (paths relative to the repo root)
# cases/<dir>/<name>.knot  a case in a subdirectory (used for module fixtures with a knot.mod)
# errors/<name>.knot     must fail and every line of <name>.err must appear in the output
#                        (a line starting with '!' must NOT appear — error recovery must stay quiet)

param([switch]$Update)

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'bin\Debug\net10.0\knot.exe'
if (-not (Test-Path $exe)) {
    Write-Host "knot.exe not found: run 'dotnet build' first" -ForegroundColor Red
    exit 1
}

# every case runs under the process limits (wall clock, CPU time, working set): see limits.ps1
. (Join-Path $PSScriptRoot 'limits.ps1')

$stdoutFile = $null
$stderrFile = $null

function Normalize([string]$text) {
    if ($null -eq $text) { return '' }
    return ($text -replace "`r`n", "`n").TrimEnd()
}

function To-Relative([string]$path) {
    # the compiler prints paths verbatim, so hand it repo-relative ones: golden files stay portable
    if ($path.StartsWith($repo + '\', [System.StringComparison]::OrdinalIgnoreCase)) {
        return $path.Substring($repo.Length + 1).Replace('\', '/')
    }
    return $path
}

function Get-ArgList([string]$caseFile) {
    $listFile = [IO.Path]::ChangeExtension($caseFile, '.files')
    if (Test-Path $listFile) {
        $paths = Get-Content $listFile |
            Where-Object { $_.Trim() -ne '' } |
            ForEach-Object { $_.Trim() }
        return , [string[]]$paths
    }
    return , [string[]]@(To-Relative $caseFile)
}

function Get-CaseMode([string]$caseFile) {
    # optional <name>.mode: run (default) | check | symbols | types | ast
    $modeFile = [IO.Path]::ChangeExtension($caseFile, '.mode')
    if (Test-Path $modeFile) { return (Get-Content -Raw $modeFile).Trim() }
    return 'run'
}

function Invoke-Knot([string[]]$runArgs, [string]$mode = 'run') {
    # every case runs under the limits: a program that hangs or eats memory is killed and the case
    # fails with the reason, instead of holding the machine
    $parts = @($mode.Split(' ', [System.StringSplitOptions]::RemoveEmptyEntries))
    $result = Invoke-WithLimits -Exe $exe -Arguments ($parts + $runArgs) -WorkingDirectory $repo
    if ($result.Killed) {
        Write-Host ("KILLED by the limits: {0} ({1})" -f $result.Reason, ($runArgs -join ' ')) -ForegroundColor Red
    }
    $script:lastExitCode = $result.ExitCode
    $script:lastStdout = Normalize $result.StdOut
    $script:lastStderr = Normalize $result.StdErr
}

function Get-Cases([string]$kind) {
    # <kind>/*.knot plus <kind>/<dir>/*.knot, so a case can own a directory (module fixtures)
    $root = Join-Path $PSScriptRoot $kind
    $list = @()
    $list += Get-ChildItem (Join-Path $root '*.knot') -ErrorAction SilentlyContinue
    $list += Get-ChildItem (Join-Path $root '*\*.knot') -ErrorAction SilentlyContinue
    return $list | Sort-Object FullName
}

$pass = 0
$fail = 0

# ---------------------------------------------------------------- output cases

foreach ($case in Get-Cases 'cases') {
    if ($case.Name -like '*.part.knot') { continue }
    # a .native case needs a native build (an 'extern func' calls C, which the interpreter cannot do)
    $nativeFile = [IO.Path]::ChangeExtension($case.FullName, '.native')
    if (Test-Path $nativeFile) {
        Write-Host ("skip {0}: native build only ({1})" -f $case.Name, (Get-Content -Raw $nativeFile).Trim()) -ForegroundColor DarkGray
        continue
    }
    $expectedFile = [IO.Path]::ChangeExtension($case.FullName, '.out')
    $warnFile = [IO.Path]::ChangeExtension($case.FullName, '.warn')
    Invoke-Knot (Get-ArgList $case.FullName) (Get-CaseMode $case.FullName)

    if ($Update) {
        if ($lastExitCode -ne 0) {
            Write-Host "SKIP update $($case.Name): compiler exited with $lastExitCode" -ForegroundColor Yellow
            Write-Host $lastStderr
            continue
        }
        $lastStdout | Set-Content -NoNewline -Path $expectedFile
        Write-Host "updated $($case.BaseName).out" -ForegroundColor DarkGray
        continue
    }

    if ($lastExitCode -ne 0) {
        Write-Host "FAIL $($case.Name): compiler exited with $lastExitCode" -ForegroundColor Red
        Write-Host $lastStderr
        $fail++
        continue
    }
    if (-not (Test-Path $warnFile)) {
        if ($lastStderr -ne '') {
            Write-Host "FAIL $($case.Name): unexpected output on stderr" -ForegroundColor Red
            Write-Host $lastStderr
            $fail++
            continue
        }
    } else {
        # <name>.warn: the case compiles, but these warnings must appear on stderr
        $missingWarn = @()
        foreach ($needle in (Get-Content $warnFile | Where-Object { $_.Trim() -ne '' })) {
            if (-not $lastStderr.Contains($needle.Trim())) { $missingWarn += $needle.Trim() }
        }
        if ($missingWarn.Count -gt 0) {
            Write-Host "FAIL $($case.Name): missing expected warning(s)" -ForegroundColor Red
            foreach ($m in $missingWarn) { Write-Host "  expected: $m" }
            Write-Host "--- actual stderr ---"
            Write-Host $lastStderr
            $fail++
            continue
        }
    }
    if (-not (Test-Path $expectedFile)) {
        Write-Host "FAIL $($case.Name): missing $($case.BaseName).out" -ForegroundColor Red
        $fail++
        continue
    }
    $expected = Normalize (Get-Content -Raw -Encoding utf8 $expectedFile)
    if ($lastStdout -ne $expected) {
        Write-Host "FAIL $($case.Name): output mismatch" -ForegroundColor Red
        Write-Host "--- expected ---"
        Write-Host $expected
        Write-Host "--- actual ---"
        Write-Host $lastStdout
        $fail++
        continue
    }
    Write-Host "ok   $($case.Name)" -ForegroundColor Green
    $pass++
}

# ----------------------------------------------------------------- error cases

foreach ($case in Get-Cases 'errors') {
    if ($case.Name -like '*.part.knot') { continue }
    $errFile = [IO.Path]::ChangeExtension($case.FullName, '.err')
    Invoke-Knot (Get-ArgList $case.FullName)

    if ($lastExitCode -eq 0) {
        Write-Host "FAIL $($case.Name): expected a failure but the compiler succeeded" -ForegroundColor Red
        $fail++
        continue
    }
    if (-not (Test-Path $errFile)) {
        Write-Host "FAIL $($case.Name): missing $($case.BaseName).err" -ForegroundColor Red
        $fail++
        continue
    }
    $missing = @()
    $unexpected = @()
    foreach ($needle in (Get-Content $errFile | Where-Object { $_.Trim() -ne '' })) {
        $text = $needle.Trim()
        # a line starting with '!' must NOT appear: used to pin down error recovery (a duplicate
        # declaration is one error, not an avalanche of follow-up ones)
        if ($text.StartsWith('!')) {
            $banned = $text.Substring(1).Trim()
            if ($lastStderr.Contains($banned)) { $unexpected += $banned }
            continue
        }
        # plain substring match: wildcards would treat '[' ']' in messages as character classes
        if (-not $lastStderr.Contains($text)) { $missing += $text }
    }
    if ($missing.Count -gt 0 -or $unexpected.Count -gt 0) {
        if ($missing.Count -gt 0) {
            Write-Host "FAIL $($case.Name): missing expected diagnostic(s)" -ForegroundColor Red
            foreach ($m in $missing) { Write-Host "  expected: $m" }
        }
        if ($unexpected.Count -gt 0) {
            Write-Host "FAIL $($case.Name): diagnostic(s) that must not appear" -ForegroundColor Red
            foreach ($m in $unexpected) { Write-Host "  unexpected: $m" }
        }
        Write-Host "--- actual stderr ---"
        Write-Host $lastStderr
        $fail++
        continue
    }
    Write-Host "ok   $($case.Name)" -ForegroundColor Green
    $pass++
}

Write-Host ""
Write-Host "passed: $pass  failed: $fail"
if ($fail -gt 0) { exit 1 }
