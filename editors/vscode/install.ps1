# Installs this folder as an unpacked VS Code extension.
# No npm, no vsce: VS Code scans ~/.vscode/extensions and reads package.json from any folder in it.
#
#   pwsh editors/vscode/install.ps1            install / update
#   pwsh editors/vscode/install.ps1 -Link      install as a junction (edits apply without recopying)
#   pwsh editors/vscode/install.ps1 -Remove    uninstall

param([switch]$Link, [switch]$Remove)

$source = $PSScriptRoot
$extensionsDir = Join-Path $env:USERPROFILE '.vscode\extensions'
$target = Join-Path $extensionsDir 'smallgo.smallgo-0.1.0'

if ($Remove) {
    if (Test-Path $target) {
        # a junction must be removed as a link, not recursively
        $item = Get-Item $target -Force
        if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { cmd /c rmdir "$target" } else { Remove-Item $target -Recurse -Force }
        Write-Host "removed $target"
    } else {
        Write-Host "nothing to remove ($target not found)"
    }
    exit 0
}

if (-not (Test-Path $extensionsDir)) { New-Item -ItemType Directory -Path $extensionsDir -Force | Out-Null }
if (Test-Path $target) {
    $item = Get-Item $target -Force
    if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { cmd /c rmdir "$target" } else { Remove-Item $target -Recurse -Force }
}

if ($Link) {
    New-Item -ItemType Junction -Path $target -Target $source | Out-Null
    Write-Host "linked $target -> $source"
} else {
    New-Item -ItemType Directory -Path $target -Force | Out-Null
    Copy-Item (Join-Path $source '*') $target -Recurse -Force
    Write-Host "copied $source -> $target"
}

Write-Host ""
Write-Host "Next: restart VS Code (or run the 'Developer: Reload Window' command),"
Write-Host "then open any .sg file and check the 'SmallGo' output channel."
