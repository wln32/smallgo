# Refresh the two native binaries: the language server the editor runs and the compiler CLI.
#
#   pwsh publish.ps1            # both
#   pwsh publish.ps1 -LspOnly   # only knot-lsp.exe
#
# This exists because a published binary is a snapshot: after a change it is the *editor's* server
# that is out of date while `knot run` on the command line (the Debug build) already behaves, which
# reads as "the IDE is wrong". The script stops the language server VS Code started - it holds a
# lock on publish\knot-lsp.exe, so the publish cannot overwrite it - publishes, and then says
# whether what it produced is newer than the sources it was built from.

param([switch]$LspOnly)

$ErrorActionPreference = 'Stop'
$repo = $PSScriptRoot
Set-Location $repo

function Stop-LanguageServer {
    $running = @(Get-Process knot-lsp -ErrorAction SilentlyContinue)
    if ($running.Count -eq 0) {
        Write-Host "no knot-lsp.exe is running" -ForegroundColor DarkGray
        return
    }
    foreach ($process in $running) {
        Write-Host ("stopping knot-lsp.exe {0} (started {1:HH:mm})" -f $process.Id, $process.StartTime) -ForegroundColor DarkGray
        try { Stop-Process -Id $process.Id -Force } catch { }
    }
    Start-Sleep -Milliseconds 300
}

function Publish([string]$project, [string]$label) {
    Write-Host "publishing $label ..." -ForegroundColor Cyan
    & dotnet publish $project -c Release -r win-x64 -p:KnotNative=true -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish $project failed" }
}

# the newest source the compiler is built from: a published exe older than this is stale
$newestSource = Get-ChildItem (Join-Path $repo 'Compiler'), (Join-Path $repo 'lsp') -Recurse -File `
        -Include *.cs, *.knot, *.props, *.csproj |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } |
    Sort-Object LastWriteTime -Descending | Select-Object -First 1

Stop-LanguageServer
Publish (Join-Path $repo 'lsp\knot-lsp.csproj') 'knot-lsp.exe (language server)'
if (-not $LspOnly) { Publish (Join-Path $repo 'knot.csproj') 'knot.exe (compiler CLI)' }

$outputs = @(
    (Join-Path $repo 'lsp\bin\Release\net10.0\win-x64\publish\knot-lsp.exe'),
    (Join-Path $repo 'bin\Release\net10.0\win-x64\publish\knot.exe'))
$stale = $false
foreach ($output in $outputs) {
    if (-not (Test-Path $output)) { continue }
    $item = Get-Item $output
    $ok = $newestSource -eq $null -or $item.LastWriteTime -ge $newestSource.LastWriteTime
    if (-not $ok) { $stale = $true }
    Write-Host ("{0,-14} {1,9:N0} bytes  {2:HH:mm:ss}  {3}" -f $item.Name, $item.Length, $item.LastWriteTime,
        ($(if ($ok) { 'up to date' } else { "STALE (newer source: $($newestSource.Name) $($newestSource.LastWriteTime.ToString('HH:mm:ss')))" }))) `
        -ForegroundColor ($(if ($ok) { 'Green' } else { 'Red' }))
}
if ($stale) { exit 1 }
Write-Host "both binaries are newer than every source file" -ForegroundColor Green
Write-Host "the editor picks up the new server with 'Knot: Restart Language Server' (it now also prefers whichever server is newest)"
