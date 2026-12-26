# The C backend: build every golden case with `knot build` and diff what the native exe prints
# against the same .out file the interpreter is held to.
#
#   pwsh tests/test-c-backend.ps1                 # every case
#   pwsh tests/test-c-backend.ps1 -Filter loops   # one case (substring match)
#   pwsh tests/test-c-backend.ps1 -Keep           # keep the generated .c files under temp\knot-c-keep
#   pwsh tests/test-c-backend.ps1 -Gc             # build every case with --gc (Boehm collector)
#
# Cases with a <name>.files list are multi-file programs: those files are passed to knot build.
# A case nobody can build yet (the backend reports "not supported") fails loudly, with the reason.

param([string]$Filter = '', [switch]$Keep, [switch]$Gc)

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'bin\Debug\net10.0\knot.exe'
if (-not (Test-Path $exe)) { $exe = Join-Path $repo 'bin\Release\net10.0\win-x64\publish\knot.exe' }
if (-not (Test-Path $exe)) {
    Write-Host "knot.exe not found: run 'dotnet build' first" -ForegroundColor Red
    exit 1
}

$work = Join-Path ([System.IO.Path]::GetTempPath()) 'knot-c-cases'
. (Join-Path $PSScriptRoot 'limits.ps1')
if (Test-Path $work) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force -Path $work | Out-Null

$cases = @()
$cases += Get-ChildItem (Join-Path $PSScriptRoot 'cases\*.knot') -ErrorAction SilentlyContinue
$cases += Get-ChildItem (Join-Path $PSScriptRoot 'cases\*\*.knot') -ErrorAction SilentlyContinue
$cases = $cases | Where-Object { $_.Name -notlike '*.part.knot' } | Sort-Object FullName
if ($Filter -ne '') { $cases = $cases | Where-Object { $_.FullName -like "*$Filter*" } }

$pass = 0
$fail = 0
foreach ($case in $cases) {
    $outFile = [System.IO.Path]::ChangeExtension($case.FullName, '.out')
    if (-not (Test-Path $outFile)) { continue }

    # a .mode file means the case is a dump (`knot symbols`, `--dump-ast`, `--dump-packages`), not
    # a program to run - the C backend compiles and runs programs, so those cases are not its job
    $modeFile = [System.IO.Path]::ChangeExtension($case.FullName, '.mode')
    if (Test-Path $modeFile) {
        Write-Host ("skip {0}: dump case ({1})" -f $case.Name, (Get-Content $modeFile -Raw).Trim()) -ForegroundColor DarkGray
        continue
    }

    # a .cskip file means the case uses something the C backend does not emit yet
    $skipFile = [System.IO.Path]::ChangeExtension($case.FullName, '.cskip')
    if (Test-Path $skipFile) {
        Write-Host ("skip {0}: {1}" -f $case.Name, (Get-Content $skipFile -Raw).Trim()) -ForegroundColor DarkGray
        continue
    }

    # a .files list names the files of a multi-file program
    $filesFile = [System.IO.Path]::ChangeExtension($case.FullName, '.files')
    $inputs = @()
    if (Test-Path $filesFile) {
        foreach ($line in (Get-Content $filesFile | Where-Object { $_.Trim() -ne '' })) {
            $inputs += (Join-Path $repo $line.Trim())
        }
    } else {
        $inputs = @($case.FullName)
    }

    # several cases are called main.knot (one per fixture directory): the work name must be unique
    $tag = ($case.FullName.Substring($PSScriptRoot.Length) -replace '[^A-Za-z0-9]+', '_')
    $target = Join-Path $work ($case.BaseName + $tag + '.exe')
    $keepDir = if ($Keep) { Join-Path $work ($case.BaseName + $tag + '.c') } else { $null }

    $buildArgs = @('build') + $inputs + @('-o', $target)
    if ($Keep) { $buildArgs += @('--keep-c', $keepDir) }
    if ($Gc) { $buildArgs += @('--gc') }
    $build = Invoke-WithLimits -Exe $exe -Arguments $buildArgs -WorkingDirectory $repo
    if ($build.Killed -or $build.ExitCode -ne 0 -or -not (Test-Path $target)) {
        Write-Host ("FAIL {0}: knot build failed" -f $case.Name) -ForegroundColor Red
        if ($build.Killed) { Write-Host ("  killed: {0}" -f $build.Reason) -ForegroundColor DarkYellow }
        $buildLog = ($build.StdOut + $build.StdErr)
        Write-Host ($buildLog.Trim() -split "`n" | Select-Object -First 6 | Out-String).Trim()
        $fail++
        continue
    }

    # the built program runs under the same limits as everything else
    $run = Invoke-WithLimits -Exe $target
    if ($run.Killed) {
        Write-Host ("FAIL {0}: killed by the limits - {1}" -f $case.Name, $run.Reason) -ForegroundColor Red
        $fail++
        continue
    }
    $stdout = $run.StdOut
    $stderr = $run.StdErr
    $expected = (Get-Content -Raw -Encoding utf8 $outFile) -replace "`r`n", "`n"
    $actual = ($stdout -replace "`r`n", "`n")
    if ($actual.TrimEnd() -ne $expected.TrimEnd()) {
        Write-Host ("FAIL {0}: output differs" -f $case.Name) -ForegroundColor Red
        $exp = $expected.TrimEnd() -split "`n"
        $act = $actual.TrimEnd() -split "`n"
        for ($i = 0; $i -lt [Math]::Max($exp.Count, $act.Count); $i++) {
            $e = if ($i -lt $exp.Count) { $exp[$i] } else { '<missing>' }
            $a = if ($i -lt $act.Count) { $act[$i] } else { '<missing>' }
            if ($e -ne $a) {
                Write-Host ("  line {0}: expected [{1}]  got [{2}]" -f ($i + 1), $e, $a) -ForegroundColor DarkYellow
                break
            }
        }
        $fail++
        continue
    }
    Write-Host ("ok   {0}" -f $case.Name) -ForegroundColor Green
    $pass++
}

Write-Host ""
Write-Host "passed: $pass  failed: $fail"
if ($fail -gt 0) { exit 1 }
