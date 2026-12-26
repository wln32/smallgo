# panic() in a native build: what it prints and what it exits with.
#
#   pwsh tests/test-panic.ps1
#
# A release build (the default) prints the message alone; a debug build (--debug) prints the call
# stack underneath it. Both stop with exit code 2 - panic is the program saying "stop", not a
# runtime error (those keep exit code 1), and the two have to stay distinguishable.

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'bin\Debug\net10.0\knot.exe'
if (-not (Test-Path $exe)) { $exe = Join-Path $repo 'bin\Release\net10.0\win-x64\publish\knot.exe' }
if (-not (Test-Path $exe)) {
    Write-Host "knot.exe not found: run 'dotnet build' first" -ForegroundColor Red
    exit 1
}

$work = Join-Path ([System.IO.Path]::GetTempPath()) 'knot-panic-test'
if (Test-Path $work) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force -Path $work | Out-Null

$source = Join-Path $work 'boom.knot'
Set-Content -Path $source -Encoding ascii -Value @'
class Box {
    public n int64
}

func (b Box) Show() int64 {
    panic("too big: " + str(b.n))
}

func inner(b Box) int64 {
    return b.Show()
}

public func main() {
    println(inner(Box{n: 5}))
}
'@

# a runtime error is not a panic: it keeps exit code 1 and says "runtime error"
$runtimeSource = Join-Path $work 'nilpoint.knot'
Set-Content -Path $runtimeSource -Encoding ascii -Value @'
class Box {
    public n int64
}

public func main() {
    var missing Box
    println(missing.n)
}
'@

$fail = 0
function Check([bool]$ok, [string]$what) {
    if ($ok) { Write-Host ("ok   {0}" -f $what) -ForegroundColor Green }
    else { Write-Host ("FAIL {0}" -f $what) -ForegroundColor Red; $script:fail++ }
}

function Build([string]$file, [string]$target, [string[]]$extra) {
    $arguments = @('build', $file, '-o', $target) + $extra
    $text = & $exe @arguments 2>&1 | Out-String
    if ($LASTEXITCODE -ne 0 -or -not (Test-Path $target)) {
        Write-Host ("FAIL: knot build {0} failed" -f ($extra -join ' ')) -ForegroundColor Red
        Write-Host ($text.Trim() -split "`n" | Select-Object -First 6 | Out-String).Trim()
        exit 1
    }
}

# runs a program; its stderr goes to a file so the two streams stay apart
function Run([string]$target) {
    $errFile = Join-Path $work ((Split-Path -Leaf $target) + '.err')
    $outFile = Join-Path $work ((Split-Path -Leaf $target) + '.out')
    & cmd /c "`"$target`" >`"$outFile`" 2>`"$errFile`"" | Out-Null
    [pscustomobject]@{
        Code = $LASTEXITCODE
        Err = (Get-Content -Raw $errFile) -replace "`r`n", "`n"
    }
}

$release = Join-Path $work 'boom_release.exe'
$debug = Join-Path $work 'boom_debug.exe'
Build $source $release @()
Build $source $debug @('--debug')

$a = Run $release
$b = Run $debug

Check ($a.Code -eq 2) "release: panic exits with 2"
Check ($b.Code -eq 2) "debug: panic exits with 2"
Check ($a.Err -like '*panic: too big: 5*') "release: prints the panic message"
Check ($a.Err -notlike '*stack trace*') "release: prints no stack trace"
Check ($b.Err -like '*panic: too big: 5*') "debug: prints the panic message"
Check ($b.Err -like '*stack trace (most recent call first):*') "debug: prints the stack trace"
Check ($b.Err -like '*  at Box.Show (boom.knot:10)*') "debug: the trace names the method"
Check ($b.Err -like '*  at inner (boom.knot:14)*') "debug: the trace names its caller"
Check ($b.Err -like '*  at main (boom.knot:13)*') "debug: the trace reaches main"

$runtime = Join-Path $work 'nilpoint.exe'
Build $runtimeSource $runtime @()
$c = Run $runtime
Check ($c.Code -eq 1) "a runtime error keeps exit code 1"
Check ($c.Err -like '*runtime error: nil pointer dereference*') "a runtime error says 'runtime error'"

Write-Host "release stderr:"; Write-Host $a.Err.TrimEnd()
Write-Host "debug stderr:"; Write-Host $b.Err.TrimEnd()

Write-Host ""
if ($fail -eq 0) {
    Write-Host "passed: 11  failed: 0"
    exit 0
}
Write-Host ("failed: {0}" -f $fail) -ForegroundColor Red
exit 1
