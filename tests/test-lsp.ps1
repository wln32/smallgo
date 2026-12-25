# Scripted LSP test: drives `knot lsp` with a recorded session and asserts on the
# JSON-RPC answers. No editor required.
#
#   pwsh tests/test-lsp.ps1

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'bin\Debug\net10.0\knot.exe'
if (-not (Test-Path $exe)) {
    Write-Host "knot.exe not found: run 'dotnet build' first" -ForegroundColor Red
    exit 1
}

$fixtureDir = Join-Path $PSScriptRoot 'lsp'
$fixture = Join-Path $fixtureDir 'main.knot'
$fixtureUri = ([System.Uri](Resolve-Path $fixture).Path).AbsoluteUri
$fixtureRoot = ([System.Uri](Resolve-Path $fixtureDir).Path).AbsoluteUri
$fixtureText = [System.IO.File]::ReadAllText($fixture)

# VS Code spells file URIs as file:///c%3A/... (lower-case drive, percent-encoded colon) while
# .NET prints file:///C:/...: the session uses the VS Code form, because that is what clients send.
$full = (Resolve-Path $fixture).Path
$fixtureVsUri = 'file:///' + $full.Substring(0, 1).ToLower() + '%3A' + $full.Substring(2).Replace('\', '/')

function Frame([string]$json) {
    $bytes = [System.Text.Encoding]::UTF8.GetBytes($json)
    return "Content-Length: $($bytes.Length)`r`n`r`n$json"
}

function Read-Messages([string]$stream) {
    $messages = @()
    $index = 0
    while ($index -lt $stream.Length) {
        $headerEnd = $stream.IndexOf("`r`n`r`n", $index)
        if ($headerEnd -lt 0) { break }
        $header = $stream.Substring($index, $headerEnd - $index)
        $length = 0
        foreach ($line in ($header -split "`r`n")) {
            if ($line -like 'Content-Length:*') { $length = [int]($line.Substring(15).Trim()) }
        }
        $bodyStart = $headerEnd + 4
        if ($length -le 0 -or ($bodyStart + $length) -gt $stream.Length) { break }
        $messages += ($stream.Substring($bodyStart, $length) | ConvertFrom-Json)
        $index = $bodyStart + $length
    }
    return $messages
}

# ---------------------------------------------------------------- build the session

$escapedText = $fixtureText.Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')

$session = @()
$session += Frame ('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"processId":null,"rootUri":"' + $fixtureRoot + '","capabilities":{}}}')
$session += Frame '{"jsonrpc":"2.0","method":"initialized","params":{}}'
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $fixtureVsUri + '","languageId":"knot","version":1,"text":"' + $escapedText + '"}}}')
$session += Frame ('{"jsonrpc":"2.0","id":2,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":15,"character":4}}}')
$session += Frame ('{"jsonrpc":"2.0","id":3,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":16,"character":15}}}')
$session += Frame ('{"jsonrpc":"2.0","id":4,"method":"textDocument/documentSymbol","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"}}}')
# completion inside main(), and member completion right after "p."
$session += Frame ('{"jsonrpc":"2.0","id":6,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":17,"character":12}}}')
$session += Frame ('{"jsonrpc":"2.0","id":7,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":16,"character":15}}}')
# references of "Point": its declaration, the receiver type of Sum and the class literal
$session += Frame ('{"jsonrpc":"2.0","id":8,"method":"textDocument/references","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":15,"character":9},"context":{"includeDeclaration":true}}}')
$session += Frame ('{"jsonrpc":"2.0","id":9,"method":"textDocument/references","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":15,"character":9},"context":{"includeDeclaration":false}}}')
$session += Frame ('{"jsonrpc":"2.0","id":10,"method":"textDocument/prepareRename","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":15,"character":9}}}')
$session += Frame ('{"jsonrpc":"2.0","id":11,"method":"textDocument/rename","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":16,"character":4},"newName":"sum"}}')
$session += Frame ('{"jsonrpc":"2.0","id":12,"method":"textDocument/rename","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":15,"character":9},"newName":"class"}}')
$session += Frame ('{"jsonrpc":"2.0","id":13,"method":"textDocument/foldingRange","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"}}}')

# ---- packages: a second fixture that imports "lpkg/shapes"
$packageDir = Join-Path $fixtureDir 'packages'
$packageFile = Join-Path $packageDir 'main.knot'
$packageUri = 'file:///' + ((Resolve-Path $packageFile).Path.Substring(0, 1).ToLower()) + '%3A' + ((Resolve-Path $packageFile).Path.Substring(2).Replace('\', '/'))
$packageText = ([System.IO.File]::ReadAllText($packageFile)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
$shapesUri = ([System.Uri](Resolve-Path (Join-Path $packageDir 'shapes\point.knot')).Path).AbsoluteUri
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $packageUri + '","languageId":"knot","version":1,"text":"' + $packageText + '"}}}')
# go to definition of shapes.Point (line 6, the class literal): it must jump into the imported package
$session += Frame ('{"jsonrpc":"2.0","id":20,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $packageUri + '"},"position":{"line":5,"character":16}}}')
# completion right after "shapes." offers what the imported package exports
$session += Frame ('{"jsonrpc":"2.0","id":21,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $packageUri + '"},"position":{"line":7,"character":19}}}')
# hover on the package name itself (the "shapes" of shapes.Point)
$session += Frame ('{"jsonrpc":"2.0","id":22,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $packageUri + '"},"position":{"line":5,"character":11}}}')
# go to definition on the package name jumps to its "package shapes" clause
$session += Frame ('{"jsonrpc":"2.0","id":23,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $packageUri + '"},"position":{"line":5,"character":11}}}')
# hover on the import path line
$session += Frame ('{"jsonrpc":"2.0","id":24,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $packageUri + '"},"position":{"line":2,"character":10}}}')
# completion inside the import path string offers the module's packages
$session += Frame ('{"jsonrpc":"2.0","id":25,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $packageUri + '"},"position":{"line":2,"character":8}}}')

$session += Frame '{"jsonrpc":"2.0","id":14,"method":"shutdown","params":null}'
$session += Frame '{"jsonrpc":"2.0","method":"exit","params":null}'

# --------------------------------------------------------------- run the server
# The session goes through files rather than pipes: writing a whole session before reading any
# reply would deadlock once the server's output fills the pipe buffer.

$temp = [System.IO.Path]::GetTempPath()
$inFile = Join-Path $temp 'knot-lsp-in.txt'
$outFile = Join-Path $temp 'knot-lsp-out.txt'
$errFile = Join-Path $temp 'knot-lsp-err.txt'
[System.IO.File]::WriteAllBytes($inFile, [System.Text.Encoding]::UTF8.GetBytes(($session -join '')))

$proc = Start-Process -FilePath $exe -ArgumentList 'lsp' -WorkingDirectory $repo -NoNewWindow -PassThru `
    -RedirectStandardInput $inFile -RedirectStandardOutput $outFile -RedirectStandardError $errFile
$exited = $proc.WaitForExit(20000)
if (-not $exited) {
    $proc.Kill()
    Write-Host "FAIL the language server did not exit after the exit notification" -ForegroundColor Red
    exit 1
}

$stdout = [System.IO.File]::ReadAllText($outFile)
$stderr = [System.IO.File]::ReadAllText($errFile)

# ---------------------------------------------------------------- assertions

$failures = @()
function Check([bool]$condition, [string]$what) {
    if ($condition) {
        Write-Host "ok   $what" -ForegroundColor Green
    } else {
        Write-Host "FAIL $what" -ForegroundColor Red
        $script:failures += $what
    }
}

$messages = @(Read-Messages $stdout)
Check ($messages.Count -gt 0) "server produced JSON-RPC messages"
Check $exited "server exits after shutdown/exit"

$initialize = $messages | Where-Object { $_.id -eq 1 } | Select-Object -First 1
Check ($null -ne $initialize) "initialize answered"
Check ($initialize.result.capabilities.textDocumentSync -eq 1) "capabilities: textDocumentSync = 1 (full)"
Check ($initialize.result.capabilities.hoverProvider -eq $true) "capabilities: hoverProvider"
Check ($initialize.result.capabilities.definitionProvider -eq $true) "capabilities: definitionProvider"
Check ($initialize.result.capabilities.documentSymbolProvider -eq $true) "capabilities: documentSymbolProvider"
Check ($null -ne $initialize.result.capabilities.completionProvider) "capabilities: completionProvider"
Check ($initialize.result.capabilities.referencesProvider -eq $true) "capabilities: referencesProvider"
Check ($initialize.result.capabilities.renameProvider.prepareProvider -eq $true) "capabilities: renameProvider with prepareProvider"
Check ($initialize.result.capabilities.foldingRangeProvider -eq $true) "capabilities: foldingRangeProvider"

$published = @($messages | Where-Object { $_.method -eq 'textDocument/publishDiagnostics' })
Check ($published.Count -ge 1) "publishDiagnostics sent after didOpen"

$forFile = $published | Where-Object { $_.params.uri -eq $fixtureUri } | Select-Object -First 1
Check ($null -ne $forFile) "diagnostics published for the opened file"
$diagnostics = @($forFile.params.diagnostics)
Check ($diagnostics.Count -ge 2) "the fixture reports several diagnostics"

$first = $diagnostics | Select-Object -First 1
Check ($first.range.start.line -eq 10) "first diagnostic is on line 11 (0-based 10)"
Check ($first.range.end.character -gt $first.range.start.character) "diagnostic has a non-empty range"
Check ($first.severity -eq 1) "diagnostic severity is Error"
Check ($first.source -eq 'knot') "diagnostic carries the source name"
Check ($first.message -like '*cannot use value of type string as int64*') "diagnostic message preserved"

$second = $diagnostics | Select-Object -Last 1
Check ($second.range.start.line -eq 18) "second diagnostic is on line 19 (0-based 18)"
Check (($second.range.end.character - $second.range.start.character) -eq 'missingThing'.Length) "range covers the identifier"

$hover = $messages | Where-Object { $_.id -eq 2 } | Select-Object -First 1
Check ($null -ne $hover) "hover answered"
Check ($hover.result.contents.value -like '*Point*') "hover shows the type of the symbol"
Check ($hover.result.range.start.line -eq 15) "hover range covers the identifier"

$definition = $messages | Where-Object { $_.id -eq 3 } | Select-Object -First 1
Check ($null -ne $definition) "definition answered"
Check ($definition.result.uri -eq $fixtureUri) "definition points at the same file"
Check ($definition.result.range.start.line -eq 6) "definition points at the declaration line"

$symbols = $messages | Where-Object { $_.id -eq 4 } | Select-Object -First 1
Check ($null -ne $symbols) "documentSymbol answered"
$top = @($symbols.result)
$topNames = @($top | ForEach-Object { $_.name })
Check ($topNames -contains 'Point') "documentSymbol lists the class"
Check ($topNames -contains 'helper') "documentSymbol lists the function"
Check ($topNames -contains 'main') "documentSymbol lists main"

$point = $top | Where-Object { $_.name -eq 'Point' } | Select-Object -First 1
$pointChildren = @($point.children | ForEach-Object { $_.name })
Check ($pointChildren -contains 'x') "documentSymbol nests fields under the class"
Check ($pointChildren -contains 'Sum') "documentSymbol nests methods under the class"

$completion = $messages | Where-Object { $_.id -eq 6 } | Select-Object -First 1
Check ($null -ne $completion) "completion answered"
$completionLabels = @($completion.result.items | ForEach-Object { $_.label })
Check ($completionLabels -contains 'p') "completion offers the local declared before the cursor"
Check ($completionLabels -contains 'Point') "completion offers the class"
Check ($completionLabels -contains 'helper') "completion offers the function"

# right after "p." only the receiver's members come back
$members = $messages | Where-Object { $_.id -eq 7 } | Select-Object -First 1
$memberLabels = @($members.result.items | ForEach-Object { $_.label })
Check ($memberLabels -contains 'x') "member completion offers the field x"
Check ($memberLabels -contains 'Sum') "member completion offers the method Sum"
Check ($memberLabels.Count -eq 3) "member completion returns only the members of Point (x, y, Sum)"

$references = $messages | Where-Object { $_.id -eq 8 } | Select-Object -First 1
$referenceList = @($references.result)
Check ($referenceList.Count -eq 3) "references lists the declaration and the two uses"
Check (@($referenceList | Where-Object { $_.range.start.line -eq 1 }).Count -eq 1) "references includes the declaration"
Check (@($referenceList | Where-Object { $_.range.start.line -eq 6 }).Count -eq 1) "references includes the method receiver type"
Check (@($referenceList | Where-Object { $_.range.start.line -eq 15 }).Count -eq 1) "references includes the class literal in main"

$withoutDeclaration = $messages | Where-Object { $_.id -eq 9 } | Select-Object -First 1
Check (@($withoutDeclaration.result).Count -eq 2) "references can leave out the declaration"

$prepare = $messages | Where-Object { $_.id -eq 10 } | Select-Object -First 1
Check ($prepare.result.placeholder -eq 'Point') "prepareRename names the symbol"
Check ($prepare.result.range.start.line -eq 15) "prepareRename highlights the identifier under the cursor"

$rename = $messages | Where-Object { $_.id -eq 11 } | Select-Object -First 1
$changes = $rename.result.changes
$journal = $changes.PSObject.Properties | Select-Object -First 1
Check ($journal.Name -eq $fixtureUri) "rename edits the same file"
$edits = @($journal.Value)
Check ($edits.Count -eq 2) "rename edits the declaration and the use of total"
Check (@($edits | Where-Object { $_.newText -eq 'sum' }).Count -eq 2) "rename carries the new name"
Check (@($edits | Where-Object { $_.range.start.line -eq 16 }).Count -eq 1) "rename covers the declaration line"

$badRename = $messages | Where-Object { $_.id -eq 12 } | Select-Object -First 1
Check ($null -ne $badRename.error) "rename to a reserved word is rejected"
Check ($badRename.error.message -like '*reserved word*') "rejection says why"

$folding = $messages | Where-Object { $_.id -eq 13 } | Select-Object -First 1
$foldingRanges = @($folding.result)
Check ($foldingRanges.Count -eq 4) "foldingRange finds the four blocks of the fixture"
Check (@($foldingRanges | Where-Object { $_.startLine -eq 1 -and $_.endLine -eq 4 }).Count -eq 1) "the class body folds"
Check (@($foldingRanges | Where-Object { $_.startLine -eq 14 -and $_.endLine -eq 19 }).Count -eq 1) "the main body folds"

$packageDefinition = $messages | Where-Object { $_.id -eq 20 } | Select-Object -First 1
Check ($null -ne $packageDefinition) "definition across packages answered"
Check ($packageDefinition.result.uri -eq $shapesUri) "definition jumps into the imported package"
Check ($packageDefinition.result.range.start.line -eq 2) "definition points at the class line in that package"

$packageCompletion = $messages | Where-Object { $_.id -eq 21 } | Select-Object -First 1
$packageLabels = @($packageCompletion.result.items | ForEach-Object { $_.label })
Check ($packageLabels -contains 'Point') "completion after 'shapes.' offers the exported class"
Check ($packageLabels -contains 'Distance') "completion after 'shapes.' offers the exported function"
Check ($packageLabels -contains 'Limit') "completion after 'shapes.' offers the exported constant"
Check (-not ($packageLabels -contains 'secret')) "completion after 'shapes.' hides private names"

$packageHover = $messages | Where-Object { $_.id -eq 22 } | Select-Object -First 1
Check ($packageHover.result.contents.value -like '*package shapes*') "hover on a package name shows the package"
Check ($packageHover.result.contents.value -like '*lpkg/shapes*') "hover on a package name shows its import path"

$packageClause = $messages | Where-Object { $_.id -eq 23 } | Select-Object -First 1
Check ($packageClause.result.uri -eq $shapesUri) "definition on a package name opens the package"
Check ($packageClause.result.range.start.line -eq 0) "definition on a package name lands on its package clause"

$importHover = $messages | Where-Object { $_.id -eq 24 } | Select-Object -First 1
Check ($importHover.result.contents.value -like '*package shapes*') "hover on the import path explains the package"

$importCompletion = $messages | Where-Object { $_.id -eq 25 } | Select-Object -First 1
$importLabels = @($importCompletion.result.items | ForEach-Object { $_.label })
Check ($importLabels -contains 'lpkg/shapes') "completion inside an import path offers the package"
Check ($importLabels -contains 'lpkg') "completion inside an import path offers the module's own package"

$shutdown = $messages | Where-Object { $_.id -eq 14 } | Select-Object -First 1
Check ($null -ne $shutdown) "shutdown answered"

Write-Host ""
if ($failures.Count -gt 0) {
    Write-Host "LSP tests failed: $($failures.Count)" -ForegroundColor Red
    Write-Host "--- server stderr ---"
    Write-Host $stderr
    Write-Host "--- raw stdout ---"
    Write-Host $stdout
    exit 1
}
Write-Host "LSP tests passed" -ForegroundColor Green
