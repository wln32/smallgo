# extern func: the FFI path from a Knot program to C.
#
#   pwsh tests/test-extern.ps1
#
# The golden case tests/cases/extern_calls.knot covers libm functions (float64 only, no shim). What
# is left is what a C shim provides: int64, bool, string and void across the boundary, the linker
# argument that brings the shim in, the interpreter's refusal, and the message when an extern clashes
# with a header's own declaration.

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'bin\Debug\net10.0\knot.exe'
if (-not (Test-Path $exe)) { $exe = Join-Path $repo 'bin\Release\net10.0\win-x64\publish\knot.exe' }
if (-not (Test-Path $exe)) {
    Write-Host "knot.exe not found: run 'dotnet build' first" -ForegroundColor Red
    exit 1
}
. (Join-Path $PSScriptRoot 'limits.ps1')

$work = Join-Path ([System.IO.Path]::GetTempPath()) 'knot-extern-test'
if (Test-Path $work) { Remove-Item $work -Recurse -Force -ErrorAction SilentlyContinue }
New-Item -ItemType Directory -Force -Path $work | Out-Null

$fail = 0
function Check([bool]$ok, [string]$what) {
    if ($ok) { Write-Host ("ok   {0}" -f $what) -ForegroundColor Green }
    else { Write-Host ("FAIL {0}" -f $what) -ForegroundColor Red; $script:fail++ }
}

# the C side: int64, string in and out, bool, and a function that returns nothing
$shim = Join-Path $work 'shim.c'
Set-Content -Path $shim -Encoding ascii -Value @'
#include <stdio.h>
#include <stdint.h>
#include <string.h>

int64_t kn_abs64(int64_t x) { return x < 0 ? -x : x; }

const char* kn_join(const char* a, const char* b) {
    static char buf[256];
    snprintf(buf, sizeof buf, "%s%s", a, b);
    return buf;
}

int kn_is_even(int64_t n) { return (n % 2) == 0; }

void kn_log(const char* text) { printf("shim: %s\n", text); }
'@

$source = Join-Path $work 'ffi.knot'
Set-Content -Path $source -Encoding ascii -Value @'
extern func kn_abs64(x int64) int64
extern func kn_join(a string, b string) string
extern func kn_is_even(n int64) bool
extern func kn_log(text string)

public func main() {
    println(kn_abs64(-42))
    println(kn_join("hello ", "ffi"))
    println(kn_is_even(4))
    println(kn_is_even(5))
    kn_log("done")
}
'@

$target = Join-Path $work 'ffi.exe'
$build = Invoke-WithLimits -Exe $exe -Arguments @('build', $source, '-o', $target, '--link-arg', $shim) -WorkingDirectory $repo
Check ($build.ExitCode -eq 0 -and (Test-Path $target)) "an extern shim builds with --link-arg"

$run = Invoke-WithLimits -Exe $target
$lines = ($run.StdOut -replace "`r`n", "`n").TrimEnd() -split "`n"
Check ($lines.Count -ge 5) "the program printed something"
Check ($lines[0] -eq '42') "int64 crosses the boundary (-42 becomes 42)"
Check ($lines[1] -eq 'hello ffi') "string in and out (const char* both ways)"
Check ($lines[2] -eq 'true' -and $lines[3] -eq 'false') "bool crosses the boundary (C int -> Knot bool)"
Check ($run.StdOut -like '*shim: done*') "a void extern runs for its effect"
Check ($run.ExitCode -eq 0) "the program exits 0"

# the interpreter cannot call C, and says so before running anything
$interp = Invoke-WithLimits -Exe $exe -Arguments @('run', $source) -WorkingDirectory $repo
Check ($interp.ExitCode -ne 0) "knot run refuses a program with extern functions"
Check ($interp.StdErr -like '*is an extern function*') "and the refusal names the function"

# a name a header already declares with another type: the hint has to say what to do about it
$clash = Join-Path $work 'clash.knot'
Set-Content -Path $clash -Encoding ascii -Value @'
extern func abs(x int64) int64

public func main() { println(abs(-1)) }
'@
$clashBuild = Invoke-WithLimits -Exe $exe -Arguments @('build', $clash, '-o', (Join-Path $work 'clash.exe')) -WorkingDirectory $repo
Check ($clashBuild.ExitCode -ne 0) "an extern that clashes with a header fails to build"
Check ($clashBuild.StdErr -like '*conflicting types*') "the C compiler says what clashed"
Check ($clashBuild.StdErr -like '*--link-arg shim.c*') "and knot says how to provide your own function"

Write-Host $run.StdOut.TrimEnd()

Write-Host ""
if ($fail -eq 0) {
    Write-Host "passed: 11  failed: 0"
    exit 0
}
Write-Host ("failed: {0}" -f $fail) -ForegroundColor Red
exit 1
