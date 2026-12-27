# Scripted LSP test: drives the language server with a recorded session and asserts on the
# JSON-RPC answers. No editor required.
#
#   pwsh tests/test-lsp.ps1
#
# The server is its own executable (knot-lsp.exe): `knot lsp` is gone, and the compiler CLI does
# not link System.Text.Json or the LSP loop. The newest build wins, the same order the VS Code
# client uses: the native Release publish, then the Release build, then the Debug build.
# KNOT_LSP overrides the choice.

$ErrorActionPreference = 'Continue'
$repo = Split-Path -Parent $PSScriptRoot
# The editor runs the newest server it can find (see editors/vscode/findServer.js): the native
# publish when it is the newest, the plain build otherwise. These tests have to run the same one,
# or they pass against a server the user never sees.
$exe = $env:KNOT_LSP
if (-not $exe) {
    $newestTime = [datetime]::MinValue
    foreach ($candidate in @(
            'lsp\bin\Release\net10.0\win-x64\publish\knot-lsp.exe',
            'lsp\bin\Release\net10.0\knot-lsp.exe',
            'lsp\bin\Debug\net10.0\knot-lsp.exe')) {
        $full = Join-Path $repo $candidate
        if (-not (Test-Path $full)) { continue }
        $time = (Get-Item $full).LastWriteTime
        # the list above is the tie-break: the faster native build wins when both are as new
        if ($time -gt $newestTime) { $newestTime = $time; $exe = $full }
    }
}
if (-not $exe -or -not (Test-Path $exe)) {
    Write-Host "knot-lsp.exe not found: run 'dotnet build' first (or publish: lsp\knot-lsp.csproj)" -ForegroundColor Red
    exit 1
}
# The editor runs the newest published binary, so that is what these tests have to run too - but a
# publish is a snapshot: if it is older than the sources the compiler is built from, the session
# below would be testing a language server that no longer exists in the tree. That is how a stale
# publish went unnoticed: the tests ran against the Debug build while the editor got the old one.
$sources = @(Get-ChildItem (Join-Path $repo 'Compiler'), (Join-Path $repo 'lsp') -Recurse -File -Include *.cs, *.knot, *.props, *.csproj |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' } | Sort-Object LastWriteTime -Descending)
if ($sources.Count -gt 0) {
    $newest = $sources[0]
    if ((Get-Item $exe).LastWriteTime -lt $newest.LastWriteTime) {
        Write-Host ("FAIL: {0} is older than {1} (built {2:HH:mm}, source changed {3:HH:mm})" -f `
            (Split-Path -Leaf $exe), $newest.Name, (Get-Item $exe).LastWriteTime, $newest.LastWriteTime) -ForegroundColor Red
        Write-Host "  rebuild it: dotnet build lsp\knot-lsp.csproj   (or publish: dotnet publish -c Release -r win-x64 -p:KnotNative=true)"
        exit 1
    }
}
Write-Host "server: $exe" -ForegroundColor DarkGray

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
# semantic tokens for the same file
$session += Frame ('{"jsonrpc":"2.0","id":26,"method":"textDocument/semanticTokens/full","params":{"textDocument":{"uri":"' + $packageUri + '"}}}')

# ---- quick fixes: a file with a private call and an unqualified package, plus an unused import
$fixmeFile = Join-Path $packageDir 'fixme.knot'
$fixmeUri = 'file:///' + ((Resolve-Path $fixmeFile).Path.Substring(0, 1).ToLower()) + '%3A' + ((Resolve-Path $fixmeFile).Path.Substring(2).Replace('\', '/'))
$fixmeText = ([System.IO.File]::ReadAllText($fixmeFile)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
$unusedFile = Join-Path $packageDir 'unused.knot'
$unusedUri = 'file:///' + ((Resolve-Path $unusedFile).Path.Substring(0, 1).ToLower()) + '%3A' + ((Resolve-Path $unusedFile).Path.Substring(2).Replace('\', '/'))
$unusedText = ([System.IO.File]::ReadAllText($unusedFile)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
$extraUri = ([System.Uri](Resolve-Path (Join-Path $packageDir 'shapes\extra.knot')).Path).AbsoluteUri
$fixmeServerUri = ([System.Uri](Resolve-Path $fixmeFile).Path).AbsoluteUri
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $fixmeUri + '","languageId":"knot","version":1,"text":"' + $fixmeText + '"}}}')
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $unusedUri + '","languageId":"knot","version":1,"text":"' + $unusedText + '"}}}')
# line 7: println(shapes.hidden()) — private, so "Make 'hidden' public" is offered
$session += Frame ('{"jsonrpc":"2.0","id":30,"method":"textDocument/codeAction","params":{"textDocument":{"uri":"' + $fixmeUri + '"},"range":{"start":{"line":7,"character":19},"end":{"line":7,"character":25}},"context":{"diagnostics":[]}}}')
# line 8: println(colours.Red()) — no such import yet, so "Import package \"lpkg/colours\"" is offered
$session += Frame ('{"jsonrpc":"2.0","id":31,"method":"textDocument/codeAction","params":{"textDocument":{"uri":"' + $fixmeUri + '"},"range":{"start":{"line":8,"character":12},"end":{"line":8,"character":19}},"context":{"diagnostics":[]}}}')
# line 2 of unused.knot: the import is never used, so "Remove unused import colours" is offered
$session += Frame ('{"jsonrpc":"2.0","id":32,"method":"textDocument/codeAction","params":{"textDocument":{"uri":"' + $unusedUri + '"},"range":{"start":{"line":2,"character":2},"end":{"line":2,"character":8}},"context":{"diagnostics":[]}}}')


# switching tabs sends nothing: a request on a file that is open but no longer the active one
# must still be answered (the server moves the program to it)
$session += Frame ('{"jsonrpc":"2.0","id":40,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":15,"character":4}}}')

# typing: a change is debounced, but a request must still see the new text immediately
$editedText = ($fixtureText + "`npublic func added() int64 {`n    return 7`n}`n").Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didChange","params":{"textDocument":{"uri":"' + $fixtureVsUri + '","version":2},"contentChanges":[{"text":"' + $editedText + '"}]}}')
$session += Frame ('{"jsonrpc":"2.0","id":41,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":21,"character":13}}}')

# ---- keywords and builtin functions: no declaration, so hover/completion/tokens come from the
# language surface. The fixture is still the active document here.
# line 2 (0-based 1): "public class Point {" -> hover on 'class'
$session += Frame ('{"jsonrpc":"2.0","id":60,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":1,"character":10}}}')
# line 18 (0-based 17): "    println(total)" -> hover on 'println'
$session += Frame ('{"jsonrpc":"2.0","id":61,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":17,"character":6}}}')
# line 3 (0-based 2): "    public x int64" -> hover on 'int64'
$session += Frame ('{"jsonrpc":"2.0","id":62,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":2,"character":14}}}')
# line 18 (0-based 17): "    println(total is int64)" -> hover on 'is' (char 18)
$session += Frame ('{"jsonrpc":"2.0","id":64,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":17,"character":18}}}')
# completion at the start of a statement: builtin functions are offered next to the keywords
$session += Frame ('{"jsonrpc":"2.0","id":63,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $fixtureVsUri + '"},"position":{"line":17,"character":4}}}')
# ---- a file full of duplicate declarations: the repeats are errors, the analysis goes on
$dupDir = Join-Path $fixtureDir 'duplicates'
$dupFile = Join-Path $dupDir 'main.knot'
$dupUri = 'file:///' + ((Resolve-Path $dupFile).Path.Substring(0, 1).ToLower()) + '%3A' + ((Resolve-Path $dupFile).Path.Substring(2).Replace('\', '/'))
# published diagnostics arrive with the server's own URI form, not the VS Code one above
$dupServerUri = ([System.Uri](Resolve-Path $dupFile).Path).AbsoluteUri
$dupText = ([System.IO.File]::ReadAllText($dupFile)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $dupUri + '","languageId":"knot","version":1,"text":"' + $dupText + '"}}}')
# line 23: "    var z int64 = Limit" inside the SECOND helper: its body is still checked
$session += Frame ('{"jsonrpc":"2.0","id":50,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $dupUri + '"},"position":{"line":23,"character":8}}}')
# line 12: "    return b.x + b.y" -> the 'y' of the second class Box
$session += Frame ('{"jsonrpc":"2.0","id":51,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $dupUri + '"},"position":{"line":12,"character":19}}}')
# line 30: println(helper()) -> the first helper, the one the program can name
$session += Frame ('{"jsonrpc":"2.0","id":52,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $dupUri + '"},"position":{"line":30,"character":13}}}')
# line 23: the 'Limit' of the second const, read from inside the duplicate body
$session += Frame ('{"jsonrpc":"2.0","id":53,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $dupUri + '"},"position":{"line":23,"character":18}}}')
$session += Frame ('{"jsonrpc":"2.0","id":54,"method":"textDocument/documentSymbol","params":{"textDocument":{"uri":"' + $dupUri + '"}}}')
$session += Frame ('{"jsonrpc":"2.0","id":55,"method":"textDocument/semanticTokens/full","params":{"textDocument":{"uri":"' + $dupUri + '"}}}')


# ---- extern func: a declaration C provides (its own tiny module, so nothing else is affected)
$externDir = Join-Path $fixtureDir 'extern'
$externFile = Join-Path $externDir 'main.knot'
$externUri = 'file:///' + ((Resolve-Path $externFile).Path.Substring(0, 1).ToLower()) + '%3A' + ((Resolve-Path $externFile).Path.Substring(2).Replace('\', '/'))
$externText = ([System.IO.File]::ReadAllText($externFile)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $externUri + '","languageId":"knot","version":1,"text":"' + $externText + '"}}}')
# line 8 (0-based 7): println(sqrt(16.0)) - hover says it is an extern, definition lands on the declaration
$session += Frame ('{"jsonrpc":"2.0","id":70,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $externUri + '"},"position":{"line":7,"character":13}}}')
$session += Frame ('{"jsonrpc":"2.0","id":71,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $externUri + '"},"position":{"line":7,"character":13}}}')
# line 9 (0-based 8): println(absolute(-3)) - the C symbol differs from the Knot name, so hover names it
$session += Frame ('{"jsonrpc":"2.0","id":72,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $externUri + '"},"position":{"line":8,"character":13}}}')
$session += Frame ('{"jsonrpc":"2.0","id":73,"method":"textDocument/documentSymbol","params":{"textDocument":{"uri":"' + $externUri + '"}}}')

# ---- generic trait: 'trait Iterator[T]' is a template, but the editor has to see all of it
$traitDir = Join-Path $fixtureDir 'generic_trait'
$traitFile = Join-Path $traitDir 'main.knot'
$traitUri = 'file:///' + ((Resolve-Path $traitFile).Path.Substring(0, 1).ToLower()) + '%3A' + ((Resolve-Path $traitFile).Path.Substring(2).Replace('\', '/'))
$traitText = ([System.IO.File]::ReadAllText($traitFile)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $traitUri + '","languageId":"knot","version":1,"text":"' + $traitText + '"}}}')
# line 4 (0-based 3): 'trait Iterator[T] {' - hover on the trait and on its type parameter
$session += Frame ('{"jsonrpc":"2.0","id":80,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $traitUri + '"},"position":{"line":3,"character":6}}}')
$session += Frame ('{"jsonrpc":"2.0","id":81,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $traitUri + '"},"position":{"line":3,"character":15}}}')
# line 12 (0-based 11): 'impl Iterator[int64] for Countdown {' - the name links back to the template
$session += Frame ('{"jsonrpc":"2.0","id":82,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $traitUri + '"},"position":{"line":11,"character":5}}}')
$session += Frame ('{"jsonrpc":"2.0","id":83,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $traitUri + '"},"position":{"line":11,"character":5}}}')
# line 20 (0-based 19): 'func drain(it Iterator[int64]) int64 {' - the instantiated trait as a type
$session += Frame ('{"jsonrpc":"2.0","id":84,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $traitUri + '"},"position":{"line":19,"character":17}}}')
$session += Frame ('{"jsonrpc":"2.0","id":85,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $traitUri + '"},"position":{"line":19,"character":17}}}')
# the outline: the template, its type parameter and its method
$session += Frame ('{"jsonrpc":"2.0","id":86,"method":"textDocument/documentSymbol","params":{"textDocument":{"uri":"' + $traitUri + '"}}}')
# inside the method signature: 'T' is in scope
$session += Frame ('{"jsonrpc":"2.0","id":87,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $traitUri + '"},"position":{"line":4,"character":20}}}')
# semantic tokens: 'T' is coloured as a type parameter
$session += Frame ('{"jsonrpc":"2.0","id":88,"method":"textDocument/semanticTokens/full","params":{"textDocument":{"uri":"' + $traitUri + '"}}}')

# ---- standard library: 'import "std/strings"' is compiled into the server, not read from disk
$stdDir = Join-Path $fixtureDir 'stdlib'
$stdFile = Join-Path $stdDir 'main.knot'
$stdUri = 'file:///' + ((Resolve-Path $stdFile).Path.Substring(0, 1).ToLower()) + '%3A' + ((Resolve-Path $stdFile).Path.Substring(2).Replace('\', '/'))
$stdText = ([System.IO.File]::ReadAllText($stdFile)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $stdUri + '","languageId":"knot","version":1,"text":"' + $stdText + '"}}}')
# completion inside the import path offers the standard library
$session += Frame ('{"jsonrpc":"2.0","id":90,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $stdUri + '"},"position":{"line":3,"character":8}}}')
# line 8 (0-based): println("knot".ToUpper()) - completion after the dot of a string value
$session += Frame ('{"jsonrpc":"2.0","id":91,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $stdUri + '"},"position":{"line":8,"character":19}}}')
# hover and definition on ToUpper: the jump has to land in a file that exists
$session += Frame ('{"jsonrpc":"2.0","id":92,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $stdUri + '"},"position":{"line":8,"character":21}}}')
$session += Frame ('{"jsonrpc":"2.0","id":93,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $stdUri + '"},"position":{"line":8,"character":21}}}')
# rename must be refused: the library's source is not a file this program owns
$session += Frame ('{"jsonrpc":"2.0","id":94,"method":"textDocument/prepareRename","params":{"textDocument":{"uri":"' + $stdUri + '"},"position":{"line":8,"character":21}}}')
$session += Frame ('{"jsonrpc":"2.0","id":95,"method":"textDocument/rename","params":{"textDocument":{"uri":"' + $stdUri + '"},"position":{"line":8,"character":21},"newName":"Cat"}}')
# line 11 (0-based 10): println(s[1:3]) - the 's' of the substring is an ordinary identifier
$session += Frame ('{"jsonrpc":"2.0","id":96,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $stdUri + '"},"position":{"line":10,"character":12}}}')
$session += Frame ('{"jsonrpc":"2.0","id":97,"method":"textDocument/documentSymbol","params":{"textDocument":{"uri":"' + $stdUri + '"}}}')

# ---- a method of a builtin container: what it is, and what it is offered as
$methodDir = Join-Path $fixtureDir 'stdlib_methods'
$methodFile = Join-Path $methodDir 'main.knot'
$methodUri = 'file:///' + ((Resolve-Path $methodFile).Path.Substring(0, 1).ToLower()) + '%3A' + ((Resolve-Path $methodFile).Path.Substring(2).Replace('\', '/'))
$methodText = ([System.IO.File]::ReadAllText($methodFile)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $methodUri + '","languageId":"knot","version":1,"text":"' + $methodText + '"}}}')
# line 7 (0-based 6): println(xs.Contains(2)) - hover on the method name
$session += Frame ('{"jsonrpc":"2.0","id":100,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $methodUri + '"},"position":{"line":6,"character":17}}}')
# right after "xs." on the same line: the methods a List has
$session += Frame ('{"jsonrpc":"2.0","id":101,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $methodUri + '"},"position":{"line":6,"character":15}}}')
# line 8 (0-based 7): xs.Map[string](...) - a method with a type parameter of its own
$session += Frame ('{"jsonrpc":"2.0","id":102,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $methodUri + '"},"position":{"line":7,"character":17}}}')
# line 9 (0-based 8): println(list.Range(0, 2)) - right after "list."
$session += Frame ('{"jsonrpc":"2.0","id":103,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $methodUri + '"},"position":{"line":8,"character":17}}}')
# line 9 (0-based 8): println(list.Range(0, 2)) - a plain function, hovered for its parameters
$session += Frame ('{"jsonrpc":"2.0","id":104,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $methodUri + '"},"position":{"line":8,"character":20}}}')
# go to definition of a container method: the jump lands in the copy written out for the editor,
# which the second session below opens
$session += Frame ('{"jsonrpc":"2.0","id":105,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $methodUri + '"},"position":{"line":6,"character":17}}}')
# ---- a method that declares type parameters of its own: 'b.Map[string](f)'
$genDir = Join-Path $fixtureDir 'generic_methods'
$genFile = Join-Path $genDir 'main.knot'
$genUri = 'file:///' + ((Resolve-Path $genFile).Path.Substring(0, 1).ToLower()) + '%3A' + ((Resolve-Path $genFile).Path.Substring(2).Replace('\', '/'))
$genText = ([System.IO.File]::ReadAllText($genFile)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')
$session += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $genUri + '","languageId":"knot","version":1,"text":"' + $genText + '"}}}')
# line 17 (0-based 16): println(b.Map[string](func(n int64) ...)) - hover on the method name
$session += Frame ('{"jsonrpc":"2.0","id":110,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $genUri + '"},"position":{"line":16,"character":15}}}')
# its declaration is the 'func (b Box[T]) Map[U](...)' above
$session += Frame ('{"jsonrpc":"2.0","id":111,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $genUri + '"},"position":{"line":16,"character":15}}}')
# right after "b." on the next line: what a Box offers
$session += Frame ('{"jsonrpc":"2.0","id":112,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $genUri + '"},"position":{"line":17,"character":14}}}')
# line 16 (0-based 15): b := Box[int64]{v: 1} - hover on the class name: the instance, not the template
$session += Frame ('{"jsonrpc":"2.0","id":113,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $genUri + '"},"position":{"line":15,"character":9}}}')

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

$proc = Start-Process -FilePath $exe -WorkingDirectory $repo -NoNewWindow -PassThru `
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
Check ($initialize.result.capabilities.semanticTokensProvider.full -eq $true) "capabilities: semanticTokensProvider (full)"
Check (@($initialize.result.capabilities.semanticTokensProvider.legend.tokenTypes).Count -ge 7) "capabilities: semantic token legend"
Check ($initialize.result.capabilities.codeActionProvider.codeActionKinds -contains 'quickfix') "capabilities: codeActionProvider (quickfix)"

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
Check ($pointChildren -contains 'x') "documentSymbol nests properties under the class"
$xSymbol = @($point.children) | Where-Object { $_.name -eq 'x' } | Select-Object -First 1
Check ($xSymbol.kind -eq 7) "documentSymbol reports a property as Property (kind 7)"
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
Check ($memberLabels -contains 'x') "member completion offers the property x"
Check ($memberLabels -contains 'Sum') "member completion offers the method Sum"
Check ($memberLabels.Count -eq 3) "member completion returns only the members of Point (x, y, Sum)"
$xMember = @($members.result.items) | Where-Object { $_.label -eq 'x' } | Select-Object -First 1
Check ($xMember.kind -eq 10) "member completion reports a property as Property (kind 10)"
Check ($xMember.detail -like '*auto*get*set*') "member completion says an auto-property is get+set"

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
Check ($packageClause.result.uri -like '*/packages/shapes/*') "definition on a package name opens the package"
Check ($packageClause.result.range.start.line -eq 0) "definition on a package name lands on its package clause"

$importHover = $messages | Where-Object { $_.id -eq 24 } | Select-Object -First 1
Check ($importHover.result.contents.value -like '*package shapes*') "hover on the import path explains the package"

$importCompletion = $messages | Where-Object { $_.id -eq 25 } | Select-Object -First 1
$importLabels = @($importCompletion.result.items | ForEach-Object { $_.label })
Check ($importLabels -contains 'lpkg/shapes') "completion inside an import path offers the package"
Check ($importLabels -contains 'lpkg') "completion inside an import path offers the module's own package"

# semantic tokens: decode the delta-encoded stream from packages/main.knot
$tokenResponse = $messages | Where-Object { $_.id -eq 26 } | Select-Object -First 1
$tokenData = @($tokenResponse.result.data)
Check (($tokenData.Count % 5) -eq 0 -and $tokenData.Count -gt 0) "semanticTokens answered with a well formed stream"
$tokens = @()
$tokenLine = 0
$tokenChar = 0
for ($i = 0; $i -lt $tokenData.Count; $i += 5) {
    $deltaLine = $tokenData[$i]
    $deltaChar = $tokenData[$i + 1]
    if ($deltaLine -gt 0) { $tokenLine += $deltaLine; $tokenChar = $deltaChar } else { $tokenChar += $deltaChar }
    $tokens += [pscustomobject]@{
        Line = $tokenLine; Char = $tokenChar; Length = $tokenData[$i + 2]
        Type = $tokenData[$i + 3]; Modifiers = $tokenData[$i + 4]
    }
}
# legend: 0 namespace, 1 class, 2 method, 3 property, 4 function, 5 variable, 6 typeParameter
Check (@($tokens | Where-Object { $_.Line -eq 5 -and $_.Char -eq 9 -and $_.Type -eq 0 }).Count -eq 1) "semanticTokens marks the package qualifier as a namespace"
Check (@($tokens | Where-Object { $_.Type -eq 0 -and $_.Line -eq 2 }).Count -eq 1) "semanticTokens marks the import path as a namespace"
Check (@($tokens | Where-Object { $_.Line -eq 5 -and $_.Char -eq 16 -and $_.Type -eq 1 }).Count -eq 1) "semanticTokens marks shapes.Point as a class"
Check (@($tokens | Where-Object { $_.Type -eq 2 }).Count -ge 1) "semanticTokens marks method names"
Check (@($tokens | Where-Object { $_.Type -eq 5 -and ($_.Modifiers -band 4) -ne 0 }).Count -ge 1) "semanticTokens marks the constant as readonly"

# quick fixes
$publicFix = $messages | Where-Object { $_.id -eq 30 } | Select-Object -First 1
$publicActions = @($publicFix.result)
Check ($publicActions.Count -ge 1) "codeAction offers a fix for a private call"
$makePublic = $publicActions | Where-Object { $_.title -like '*Make*public*' } | Select-Object -First 1
Check ($null -ne $makePublic) "the fix is 'Make hidden public'"
Check ($makePublic.kind -eq 'quickfix') "the fix is a quickfix"
$publicEdit = $makePublic.edit.changes.PSObject.Properties | Select-Object -First 1
Check ($publicEdit.Name -eq $extraUri) "the fix edits the file that declares the private function"
Check (@($publicEdit.Value)[0].newText -eq 'public ') "the fix inserts 'public' before the declaration"

$importFix = $messages | Where-Object { $_.id -eq 31 } | Select-Object -First 1
$importActions = @($importFix.result | Where-Object { $_.title -like '*Import package*' })
Check ($importActions.Count -eq 1) "codeAction offers to import the missing package"
Check ($importActions[0].title -like '*lpkg/colours*') "the offered import path is the module path of that package"
$importEdit = $importActions[0].edit.changes.PSObject.Properties | Select-Object -First 1
Check ($importEdit.Name -eq $fixmeServerUri) "the import is inserted into the file being edited"
Check (@($importEdit.Value)[0].newText -like '*import "lpkg/colours"*') "the fix inserts an import line"

$unusedFix = $messages | Where-Object { $_.id -eq 32 } | Select-Object -First 1
$unusedActions = @($unusedFix.result)
Check (@($unusedActions | Where-Object { $_.title -like '*Remove unused import colours*' }).Count -eq 1) "codeAction offers to remove an unused import"
$removeEdit = ($unusedActions | Where-Object { $_.title -like '*Remove unused import*' } | Select-Object -First 1).edit.changes.PSObject.Properties | Select-Object -First 1
Check (@($removeEdit.Value)[0].newText -eq '') "removing the import deletes the line"

# the request above came after the packages fixture took over as the active document
$backHover = $messages | Where-Object { $_.id -eq 40 } | Select-Object -First 1
Check ($null -ne $backHover.result) "a request on another open file is answered after switching tabs"
Check ($backHover.result.contents.value -like '*Point*') "the answer comes from that file's own program"

$editHover = $messages | Where-Object { $_.id -eq 41 } | Select-Object -First 1
Check ($null -ne $editHover.result) "a request after a change sees the new text (debounce flushes on demand)"
Check ($editHover.result.contents.value -like '*added*') "the hover describes the symbol that was just typed"

# a diagnostic underlines the whole construct, not just its first character
$fixmePublished = $published | Where-Object { $_.params.uri -eq $fixmeServerUri -and @($_.params.diagnostics).Count -gt 0 } | Select-Object -Last 1
$fixmeDiagnostics = @($fixmePublished.params.diagnostics)
$privateDiag = $fixmeDiagnostics | Where-Object { $_.message -like '*is private*' } | Select-Object -First 1
Check ($null -ne $privateDiag) "the private access is reported in fixme.knot"
Check (($privateDiag.range.end.character - $privateDiag.range.start.character) -eq 'shapes.hidden'.Length) "the range covers the whole 'shapes.hidden', not just the dot"
$duplicateDiag = $fixmeDiagnostics | Where-Object { $_.message -like '*already declared*' } | Select-Object -First 1
Check ($null -ne $duplicateDiag) "a duplicate declaration is reported"
Check ($duplicateDiag.range.end.line -eq $duplicateDiag.range.start.line) "a duplicate declaration marks one line, not the whole function"
Check (($duplicateDiag.range.end.character - $duplicateDiag.range.start.character) -eq 'fixme'.Length) "a duplicate declaration marks only the name"

$missingDiag = $fixmeDiagnostics | Where-Object { $_.message -like '*undefined*' } | Select-Object -First 1
Check (($missingDiag.range.end.character - $missingDiag.range.start.character) -eq 'colours'.Length) "an undefined package underlines the whole name"

$shutdown = $messages | Where-Object { $_.id -eq 14 } | Select-Object -First 1
Check ($null -ne $shutdown) "shutdown answered"

# ---- duplicate declarations: three errors, and every editor feature still works below them
$dupPublished = $published | Where-Object { $_.params.uri -eq $dupServerUri -and @($_.params.diagnostics).Count -gt 0 } | Select-Object -Last 1
$dupDiagnostics = @($dupPublished.params.diagnostics)
Check ($dupDiagnostics.Count -eq 3) "a file with three duplicates reports exactly three errors (no cascade)"
Check (@($dupDiagnostics | Where-Object { $_.message -like "*class 'Box'*already declared*" }).Count -eq 1) "the repeated class is reported"
Check (@($dupDiagnostics | Where-Object { $_.message -like "*'Limit'*already declared*" }).Count -eq 1) "the repeated constant is reported"
Check (@($dupDiagnostics | Where-Object { $_.message -like "*function 'helper'*already declared*" }).Count -eq 1) "the repeated function is reported"
$dupClassDiag = $dupDiagnostics | Where-Object { $_.message -like "*class 'Box'*" } | Select-Object -First 1
Check (($dupClassDiag.range.end.character - $dupClassDiag.range.start.character) -eq 'Box'.Length) "the repeated class underlines only its name"
$dupFuncDiag = $dupDiagnostics | Where-Object { $_.message -like "*'function 'helper'*" -or $_.message -like "*function 'helper'*" } | Select-Object -First 1
Check (($dupFuncDiag.range.end.character - $dupFuncDiag.range.start.character) -eq 'helper'.Length) "the repeated function underlines only its name"

$dupHover = $messages | Where-Object { $_.id -eq 50 } | Select-Object -First 1
Check ($null -ne $dupHover.result) "hover works inside the body of a duplicate function"
Check ($dupHover.result.contents.value -like '*z : int64*') "the duplicate body keeps the type of its local"

$dupMember = $messages | Where-Object { $_.id -eq 51 } | Select-Object -First 1
Check ($null -ne $dupMember.result) "a member of the duplicate class is not a phantom error"
Check ($dupMember.result.range.start.line -eq 8) "the member jumps to the property of the second class"

$dupCall = $messages | Where-Object { $_.id -eq 52 } | Select-Object -First 1
Check ($dupCall.result.range.start.line -eq 18) "a call to a duplicated function goes to the first declaration"

$dupGlobal = $messages | Where-Object { $_.id -eq 53 } | Select-Object -First 1
Check ($dupGlobal.result.range.start.line -eq 15) "a duplicated constant inside a duplicate body resolves to the first one"

$dupSymbols = @(($messages | Where-Object { $_.id -eq 54 } | Select-Object -First 1).result)
$dupSymbolNames = @($dupSymbols | ForEach-Object { $_.name })
Check (@($dupSymbolNames | Where-Object { $_ -eq 'Box' }).Count -eq 2) "the outline lists both classes"
Check (@($dupSymbolNames | Where-Object { $_ -eq 'helper' }).Count -eq 2) "the outline lists both functions"

$dupTokenResponse = $messages | Where-Object { $_.id -eq 55 } | Select-Object -First 1
$dupTokenData = @($dupTokenResponse.result.data)
$dupTokens = @()
$dupLine = 0
$dupChar = 0
for ($i = 0; $i -lt $dupTokenData.Count; $i += 5) {
    $deltaLine = $dupTokenData[$i]
    $deltaChar = $dupTokenData[$i + 1]
    if ($deltaLine -gt 0) { $dupLine += $deltaLine; $dupChar = $deltaChar } else { $dupChar += $deltaChar }
    $dupTokens += [pscustomobject]@{
        Line = $dupLine; Char = $dupChar; Length = $dupTokenData[$i + 2]
        Type = $dupTokenData[$i + 3]; Modifiers = $dupTokenData[$i + 4]
    }
}
Check (@($dupTokens | Where-Object { $_.Line -eq 23 -and $_.Char -eq 8 -and $_.Type -eq 5 }).Count -eq 1) "semanticTokens colours the local of a duplicate body"
Check ($null -ne $shutdown) "shutdown answered"

# ---- keywords / builtin functions
$keywordHover = $messages | Where-Object { $_.id -eq 60 } | Select-Object -First 1
Check ($null -ne $keywordHover.result) "hover on a keyword answered"
Check ($keywordHover.result.contents.value -like '*keyword*') "hover on 'class' says it is a keyword"
Check ($keywordHover.result.contents.value -like '*auto-propert*') "hover on a keyword explains what it does"
Check (($keywordHover.result.range.end.character - $keywordHover.result.range.start.character) -eq 'class'.Length) "the keyword range covers the word"

$builtinHover = $messages | Where-Object { $_.id -eq 61 } | Select-Object -First 1
Check ($builtinHover.result.contents.value -like '*builtin function*') "hover on 'println' says it is a builtin function"
Check ($builtinHover.result.contents.value -like '*println(values...)*') "hover on a builtin shows its signature"
Check (($builtinHover.result.range.end.character - $builtinHover.result.range.start.character) -eq 'println'.Length) "the builtin range covers the name"

$typeHover = $messages | Where-Object { $_.id -eq 62 } | Select-Object -First 1
Check ($typeHover.result.contents.value -like '*builtin type*') "hover on 'int64' says it is a builtin type"

$surfaceCompletion = @(($messages | Where-Object { $_.id -eq 63 } | Select-Object -First 1).result.items)
$surfaceLabels = @($surfaceCompletion | ForEach-Object { $_.label })
Check ($surfaceLabels -contains 'int32') "completion offers the builtin type 'int32'"
$int32Item = $surfaceCompletion | Where-Object { $_.label -eq 'int32' } | Select-Object -First 1
Check ($int32Item.detail -like '*32-bit signed integer*') "the completion detail says what int32 is"
Check ($surfaceLabels -contains 'println') "completion offers the builtin function 'println'"
Check ($surfaceLabels -contains 'append') "completion offers the builtin function 'append'"
Check ($surfaceLabels -contains 'package') "completion offers the 'package' keyword"
$printlnItem = $surfaceCompletion | Where-Object { $_.label -eq 'println' } | Select-Object -First 1
Check ($printlnItem.kind -eq 3) "a builtin function is completed as a Function"
Check ($printlnItem.detail -like '*println(values...)*int64*' -or $printlnItem.detail -like '*println(values...)*void*') "the completion detail carries the signature"
$intItem = $surfaceCompletion | Where-Object { $_.label -eq 'int64' } | Select-Object -First 1
Check ($intItem.detail -like '*64-bit signed integer*') "a builtin type completes with what it is"

$isHover = $messages | Where-Object { $_.id -eq 64 } | Select-Object -First 1
Check ($isHover.result.contents.value -like '*keyword*') "hover on 'is' says it is a keyword"
Check ($isHover.result.contents.value -like '*run time*') "hover on 'is' explains the type test"
Check ($surfaceLabels -contains 'is') "completion offers the 'is' keyword"
# semantic tokens: the legend grew a 'keyword' entry at index 7
Check (@($initialize.result.capabilities.semanticTokensProvider.legend.tokenTypes)[7] -eq 'keyword') "the legend has 'keyword' as token type 7"
Write-Host ""
# ---- extern func: hover, definition and the outline
$externHover = $messages | Where-Object { $_.id -eq 70 } | Select-Object -First 1
Check ($null -ne $externHover -and $externHover.result.contents.value.Contains('sqrt : func(x float64) float64')) "extern: hover shows the signature"
Check ($externHover.result.contents.value -like '*extern: C provides it*') "extern: hover says C provides it"
$externDefinition = $messages | Where-Object { $_.id -eq 71 } | Select-Object -First 1
Check ($null -ne $externDefinition.result -and $externDefinition.result.range.start.line -eq 3) "extern: definition lands on the declaration"
$externAliasHover = $messages | Where-Object { $_.id -eq 72 } | Select-Object -First 1
Check ($externAliasHover.result.contents.value -like '*extern: C symbol*kn_abs64*') "extern: hover names the C symbol an 'as' gave it"
$externOutline = $messages | Where-Object { $_.id -eq 73 } | Select-Object -First 1
$externOutlineNames = @($externOutline.result | ForEach-Object { $_.name })
Check ($externOutlineNames -contains 'sqrt') "extern: the outline lists the extern function"
Check ($externOutlineNames -contains 'absolute') "extern: the outline lists it under its Knot name"

Write-Host ""
# ---- generic trait: a template still has a symbol, its type parameter is one, and every
# 'Iterator[int64]' points back at the declaration
$traitHover = $messages | Where-Object { $_.id -eq 80 } | Select-Object -First 1
Check ($null -ne $traitHover -and $traitHover.result.contents.value -like '*Iterator : Iterator*') "generic trait: hover on the template shows it is the trait"
Check ($traitHover.result.contents.value -like '*trait*') "generic trait: hover says what kind of declaration it is"
$typeParamHover = $messages | Where-Object { $_.id -eq 81 } | Select-Object -First 1
Check ($null -ne $typeParamHover -and $typeParamHover.result.contents.value -like '*T : type parameter*') "type parameter: hover names it as one"
Check ($typeParamHover.result.contents.value -like '*in Iterator*') "type parameter: hover says whose it is"
Check ($typeParamHover.result.contents.value -notlike '*<error>*') "type parameter: hover does not leak an unresolved type"
$implHover = $messages | Where-Object { $_.id -eq 82 } | Select-Object -First 1
Check ($null -ne $implHover -and $implHover.result.contents.value -like '*Iterator : Iterator*') "generic trait: hover in 'impl Iterator[int64]' finds the template"
$implDefinition = $messages | Where-Object { $_.id -eq 83 } | Select-Object -First 1
Check ($null -ne $implDefinition.result -and $implDefinition.result.range.start.line -eq 3) "generic trait: 'impl Iterator[int64]' jumps to the declaration"
$paramHover = $messages | Where-Object { $_.id -eq 84 } | Select-Object -First 1
Check ($null -ne $paramHover -and $paramHover.result.contents.value -like '*Iterator : Iterator*') "generic trait: hover on the instantiated type finds the template"
$paramDefinition = $messages | Where-Object { $_.id -eq 85 } | Select-Object -First 1
Check ($null -ne $paramDefinition.result -and $paramDefinition.result.range.start.line -eq 3) "generic trait: 'Iterator[int64]' as a type jumps to the declaration"
$traitOutline = $messages | Where-Object { $_.id -eq 86 } | Select-Object -First 1
$traitNode = @($traitOutline.result | Where-Object { $_.name -eq 'Iterator' }) | Select-Object -First 1
Check ($null -ne $traitNode) "generic trait: the outline lists the template"
$traitChildNames = @($traitNode.children | ForEach-Object { $_.name })
Check ($traitChildNames -contains 'T') "generic trait: the outline lists its type parameter"
Check ($traitChildNames -contains 'Next') "generic trait: the outline lists its method"
$paramNode = @($traitNode.children | Where-Object { $_.name -eq 'T' }) | Select-Object -First 1
Check ($paramNode.detail -eq 'type parameter') "generic trait: the outline calls 'T' a type parameter"
$traitCompletion = @(($messages | Where-Object { $_.id -eq 87 } | Select-Object -First 1).result.items)
$traitLabels = @($traitCompletion | ForEach-Object { $_.label })
Check ($traitLabels -contains 'Iterator') "completion offers the trait name"
Check ($traitLabels -contains 'T') "completion offers 'T' inside the declaration that declares it"
$paramItem = $traitCompletion | Where-Object { $_.label -eq 'T' } | Select-Object -First 1
Check ($paramItem.kind -eq 25) "a type parameter is completed as a type parameter"
Check ($paramItem.detail -like '*type parameter of Iterator*') "the completion detail says whose type parameter it is"
$traitTokens = @(($messages | Where-Object { $_.id -eq 88 } | Select-Object -First 1).result.data)
$traitTokenList = @()
$tokenLine = 0
$tokenChar = 0
for ($i = 0; $i -lt $traitTokens.Count; $i += 5) {
    # the wire format is relative: line and start are deltas from the previous token
    $tokenLine += $traitTokens[$i]
    if ($traitTokens[$i] -ne 0) { $tokenChar = $traitTokens[$i + 1] } else { $tokenChar += $traitTokens[$i + 1] }
    $traitTokenList += [pscustomobject]@{ Line = $tokenLine; Char = $tokenChar; Length = $traitTokens[$i + 2]; Type = $traitTokens[$i + 3] }
}
Check (@($traitTokenList | Where-Object { $_.Line -eq 4 -and $_.Char -eq 17 -and $_.Type -eq 6 }).Count -eq 1) "semanticTokens colours the use of 'T' as a type parameter"
Check (@($traitTokenList | Where-Object { $_.Line -eq 4 -and $_.Char -eq 9 -and $_.Type -eq 2 }).Count -eq 1) "semanticTokens colours 'Next' as a method of the trait"

# ------------------------------------------------------------ standard library
# The stdlib ships inside knot-lsp.exe. A server without those resources reports
# "no standard library package" on a file that knot.exe compiles, so these assertions are as
# much about the build as about the answers.
$stdDiagnostics = @($messages | Where-Object { $_.method -eq 'textDocument/publishDiagnostics' -and $_.params.uri -like '*stdlib/main.knot' })
Check (@($stdDiagnostics | Where-Object { @($_.params.diagnostics).Count -gt 0 }).Count -eq 0) "stdlib: importing std/strings produces no diagnostics"

$stdImport = @(($messages | Where-Object { $_.id -eq 90 } | Select-Object -First 1).result.items | ForEach-Object { $_.label })
Check ($stdImport -contains 'std/strings') "stdlib: completion inside an import path offers std/strings"
Check ($stdImport -contains 'std/list') "stdlib: completion inside an import path offers the whole standard library"
$stdImportItem = @(($messages | Where-Object { $_.id -eq 90 } | Select-Object -First 1).result.items | Where-Object { $_.label -eq 'std/strings' }) | Select-Object -First 1
Check ($stdImportItem.detail -eq 'standard library') "stdlib: the import completion says it is the standard library"

$stdMembers = @(($messages | Where-Object { $_.id -eq 91 } | Select-Object -First 1).result.items | ForEach-Object { $_.label })
Check ($stdMembers -contains 'ToUpper') "stdlib: completion after a string LITERAL offers the methods 'impl string' declares"
Check ($stdMembers -contains 'Split') "stdlib: completion after a string offers all of them"
Check ($stdMembers -notcontains 'Join') "stdlib: a List method is not offered on a string"

$stdHoverText = ($messages | Where-Object { $_.id -eq 92 } | Select-Object -First 1).result.contents.value
Check ($stdHoverText.Contains('ToUpper : func() string')) "stdlib: hover on a string method says what it is"
Check ($stdHoverText -like '*standard library (std/strings/strings.knot)*') "stdlib: hover names the package the method comes from"

$stdDefinition = ($messages | Where-Object { $_.id -eq 93 } | Select-Object -First 1).result
Check ($null -ne $stdDefinition.uri) "stdlib: definition on a standard library function answers a location"
$stdDefinitionPath = if ($stdDefinition.uri) { ([System.Uri]$stdDefinition.uri).LocalPath } else { '' }
Check (Test-Path -LiteralPath $stdDefinitionPath) "stdlib: the jump lands in a file that exists ($stdDefinitionPath)"
Check ($stdDefinitionPath -like '*std\strings\strings.knot') "stdlib: the jump lands in the package's own source"
Check ($stdDefinition.range.start.line -gt 0) "stdlib: the jump points at the function, not at the top of the file"

$stdPrepare = ($messages | Where-Object { $_.id -eq 94 } | Select-Object -First 1)
Check ($null -eq $stdPrepare.result) "stdlib: prepareRename refuses a standard library symbol"
$stdRename = ($messages | Where-Object { $_.id -eq 95 } | Select-Object -First 1)
Check ($null -ne $stdRename.error) "stdlib: rename of a standard library symbol is an error"
Check ($stdRename.error.message -like '*standard library*') "stdlib: the rename error says why"

$stdSliceHover = ($messages | Where-Object { $_.id -eq 96 } | Select-Object -First 1).result.contents.value
Check ($stdSliceHover -like '*s : string*') "stdlib: hover inside a substring expression answers with the receiver's type"
$stdOutline = @(($messages | Where-Object { $_.id -eq 97 } | Select-Object -First 1).result | ForEach-Object { $_.name })
Check ($stdOutline -contains 'main') "stdlib: the outline of a file that imports the standard library is intact"

# --------------------------------------------- methods of the builtin containers
# A method of List is a template, but the receiver says what the list holds: hover shows the
# signature the list makes of it - 'func(v int64) bool' - names the template underneath, and never
# an unresolved type.
$cmHover = ($messages | Where-Object { $_.id -eq 100 } | Select-Object -First 1).result.contents.value
Check ($cmHover.Contains('Contains : func(v int64) bool')) "container method: hover shows the signature the receiver makes"
Check ($cmHover.Contains('instantiated as `Contains[int64]` from `Contains : func[T](v T) bool`')) "container method: hover names the instance and the template"
Check ($cmHover -notlike '*<error>*') "container method: hover does not leak an unresolved type"
Check ($cmHover -like '*in the standard library (std/list/list.knot)*') "container method: hover says where it comes from"

$cmMembers = @(($messages | Where-Object { $_.id -eq 101 } | Select-Object -First 1).result.items)
$cmLabels = @($cmMembers | ForEach-Object { $_.label })
Check ($cmLabels -contains 'Contains') "container method: completion after a List offers its methods"
Check ($cmLabels -contains 'SortBy') "container method: completion after a List offers all of them"
Check ($cmLabels -contains 'Map') "container method: completion after a List offers the generic ones"
$cmMap = $cmMembers | Where-Object { $_.label -eq 'Map' } | Select-Object -First 1
Check ($cmMap.detail -eq 'func[U](f func(int64) U) List[U]') "container method: the completion detail fills in the element type"
Check (@($cmMembers | Where-Object { $_.detail -like '*<error>*' }).Count -eq 0) "container method: no member is offered with an unresolved type"

$cmMapHover = ($messages | Where-Object { $_.id -eq 102 } | Select-Object -First 1).result.contents.value
Check ($cmMapHover.Contains('Map : func(f func(int64) string) List[string]')) "container method: a method with its own type parameter shows both"

$cmPackage = @(($messages | Where-Object { $_.id -eq 103 } | Select-Object -First 1).result.items | ForEach-Object { $_.label })
Check ($cmPackage -contains 'Range') "container method: 'list.' still offers the package's own functions"
Check ($cmPackage -notcontains 'Contains') "container method: 'list.' does not offer List's methods as if they were functions"

$cmFunction = ($messages | Where-Object { $_.id -eq 104 } | Select-Object -First 1).result.contents.value
Check ($cmFunction.Contains('Range : func(from int64, to int64) List[int64]')) "a plain function: hover shows its parameters, not just what it returns"

# ------------------------------------------- inside the standard library's own source
# Jumping to a standard library function opens the copy knot-lsp.exe wrote out for the editor
# (an embedded source is not a file). That copy is not a program of its own: opening it has to keep
# answering from the program that imported the package. Otherwise the parameters inside the
# library's method bodies - the thing to hover while reading them - answer nothing at all, which
# is exactly what a jump from `xs.Contains(2)` into `impl List[T]` used to show.
$cmDefinition = ($messages | Where-Object { $_.id -eq 105 } | Select-Object -First 1).result
Check ($null -ne $cmDefinition.uri) "container method: definition answers a location"
$copyPath = if ($cmDefinition.uri) { ([System.Uri]$cmDefinition.uri).LocalPath } else { '' }
Check (Test-Path -LiteralPath $copyPath) "container method: the jump lands in a file that exists ($copyPath)"

# the hover target is found in the copy itself, so no assertion depends on a line number
$copyLines = @(Get-Content -LiteralPath $copyPath)
$containsLine = -1
$paramLine = -1
$paramChar = -1
$inContains = $false
for ($i = 0; $i -lt $copyLines.Count; $i++) {
    if ($copyLines[$i] -like '*public func Contains(*') { $containsLine = $i; $inContains = $true; continue }
    if ($inContains -and $copyLines[$i] -like '*x == v*') {
        $paramLine = $i
        $paramChar = $copyLines[$i].LastIndexOf('v')
        break
    }
}
Check ($containsLine -ge 0 -and $paramLine -gt $containsLine -and $paramChar -ge 0) "the standard library copy holds the body these assertions read"

$copyUri = $cmDefinition.uri
$copyText = ([System.IO.File]::ReadAllText($copyPath)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')

$inside = @()
$inside += Frame ('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"processId":null,"rootUri":"' + $fixtureRoot + '","capabilities":{}}}')
$inside += Frame '{"jsonrpc":"2.0","method":"initialized","params":{}}'
$inside += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $methodUri + '","languageId":"knot","version":1,"text":"' + $methodText + '"}}}')
# the editor opens the copy after the file that imported the package: that order must not matter
$inside += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $copyUri + '","languageId":"knot","version":1,"text":"' + $copyText + '"}}}')
# hover the 'v' of 'if x == v {' inside Contains
$inside += Frame ('{"jsonrpc":"2.0","id":2,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $copyUri + '"},"position":{"line":' + $paramLine + ',"character":' + $paramChar + '}}}')
# its declaration is the parameter of the method a few lines above
$inside += Frame ('{"jsonrpc":"2.0","id":3,"method":"textDocument/definition","params":{"textDocument":{"uri":"' + $copyUri + '"},"position":{"line":' + $paramLine + ',"character":' + $paramChar + '}}}')
# the outline of the library itself: impl List[T] and everything in it
$inside += Frame ('{"jsonrpc":"2.0","id":4,"method":"textDocument/documentSymbol","params":{"textDocument":{"uri":"' + $copyUri + '"}}}')
# and a request on the importing file must still be answered by the same program
$inside += Frame ('{"jsonrpc":"2.0","id":5,"method":"textDocument/hover","params":{"textDocument":{"uri":"' + $methodUri + '"},"position":{"line":6,"character":17}}}')
$inside += Frame '{"jsonrpc":"2.0","id":9,"method":"shutdown","params":null}'
$inside += Frame '{"jsonrpc":"2.0","method":"exit","params":null}'

$in2 = Join-Path $temp 'knot-lsp-in2.txt'
$out2 = Join-Path $temp 'knot-lsp-out2.txt'
$err2 = Join-Path $temp 'knot-lsp-err2.txt'
[System.IO.File]::WriteAllBytes($in2, [System.Text.Encoding]::UTF8.GetBytes(($inside -join '')))
$proc2 = Start-Process -FilePath $exe -WorkingDirectory $repo -NoNewWindow -PassThru `
    -RedirectStandardInput $in2 -RedirectStandardOutput $out2 -RedirectStandardError $err2
if (-not $proc2.WaitForExit(20000)) { $proc2.Kill(); Write-Host "FAIL the second session did not exit" -ForegroundColor Red; exit 1 }
$messages2 = @(Read-Messages ([System.IO.File]::ReadAllText($out2)))
$stderr2 = [System.IO.File]::ReadAllText($err2)

$paramHover = ($messages2 | Where-Object { $_.id -eq 2 } | Select-Object -First 1).result
Check ($null -ne $paramHover) "standard library source: hover inside a method body answers"
if ($paramHover) {
    $paramText = $paramHover.contents.value
    Check ($paramText.Contains('v : ')) "standard library source: hovering a parameter shows its type"
    Check ($paramText -like '*parameter in Contains*') "standard library source: the hover says which method the parameter belongs to"
    Check ($paramText -notlike '*<error>*') "standard library source: the parameter's type is resolved, not an error"
}
$paramDefinition = ($messages2 | Where-Object { $_.id -eq 3 } | Select-Object -First 1).result
Check ($null -ne $paramDefinition.uri) "standard library source: definition on a parameter answers a location"
Check ($paramDefinition.range.start.line -eq $containsLine) "standard library source: the jump lands on the parameter of the method"
$copySymbols = @(($messages2 | Where-Object { $_.id -eq 4 } | Select-Object -First 1).result)
$copyOutline = @($copySymbols | ForEach-Object { $_.name })
Check ($copyOutline -contains 'Contains') "standard library source: the outline of the library file lists its methods"
# the parameter of the method is a child of it, and its range stays inside the file
$containsSymbol = $copySymbols | Where-Object { $_.name -eq 'Contains' } | Select-Object -First 1
$vSymbol = @($containsSymbol.children) | Where-Object { $_.name -eq 'v' } | Select-Object -First 1
Check ($null -ne $vSymbol) "standard library source: the parameter is part of the method's outline entry"
Check ($vSymbol.range.start.line -le $vSymbol.range.end.line) "standard library source: the parameter's range is a real span, not one that ends before it starts"
$stillHover = ($messages2 | Where-Object { $_.id -eq 5 } | Select-Object -First 1).result.contents.value
Check ($stillHover.Contains('Contains : func[T](v T) bool')) "standard library source: the program that imported the package is still the one being answered"
Check ($stderr2 -like '*keeping the current program*') "standard library source: the server says why it did not switch programs"
# -------------------------------------- a folder that is not one program
# tests/cases is a folder of loose files - no knot.mod above it - so each file is its own program.
# Compiling the folder together reported every name the fixtures share as a duplicate, and the
# class that collided was then dropped, which is how an instantiation that breaks its constraint
# showed nothing at all in the editor.
$looseFile = Join-Path $repo 'tests\cases\where.knot'
$looseFull = (Resolve-Path $looseFile).Path
$looseUri = 'file:///' + $looseFull.Substring(0, 1).ToLower() + '%3A' + $looseFull.Substring(2).Replace('\', '/')
# the text the editor has: 'Box[int64]' replaced by 'Box[bool]', which 'numeric?' does not accept
$looseText = ([System.IO.File]::ReadAllText($looseFull)).Replace('Box[int64]{value: 42}.value', 'Box[bool]{value: false}.value')
$looseText = $looseText.Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')

$loose = @()
$loose += Frame ('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"processId":null,"rootUri":"' + (([System.Uri]$repo).AbsoluteUri) + '","capabilities":{}}}')
$loose += Frame '{"jsonrpc":"2.0","method":"initialized","params":{}}'
$loose += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $looseUri + '","languageId":"knot","version":1,"text":"' + $looseText + '"}}}')
$loose += Frame ('{"jsonrpc":"2.0","id":2,"method":"textDocument/documentSymbol","params":{"textDocument":{"uri":"' + $looseUri + '"}}}')
$loose += Frame '{"jsonrpc":"2.0","id":9,"method":"shutdown","params":null}'
$loose += Frame '{"jsonrpc":"2.0","method":"exit","params":null}'

$in3 = Join-Path $temp 'knot-lsp-in3.txt'
$out3 = Join-Path $temp 'knot-lsp-out3.txt'
$err3 = Join-Path $temp 'knot-lsp-err3.txt'
[System.IO.File]::WriteAllBytes($in3, [System.Text.Encoding]::UTF8.GetBytes(($loose -join '')))
$proc3 = Start-Process -FilePath $exe -WorkingDirectory $repo -NoNewWindow -PassThru `
    -RedirectStandardInput $in3 -RedirectStandardOutput $out3 -RedirectStandardError $err3
if (-not $proc3.WaitForExit(20000)) { $proc3.Kill(); Write-Host "FAIL the third session did not exit" -ForegroundColor Red; exit 1 }
$messages3 = @(Read-Messages ([System.IO.File]::ReadAllText($out3)))
$stderr3 = [System.IO.File]::ReadAllText($err3)

$loosePublished = @($messages3 | Where-Object { $_.method -eq 'textDocument/publishDiagnostics' })
Check ($loosePublished.Count -eq 1) "loose folder: only the document being edited is compiled ($($loosePublished.Count) file(s) published)"
$looseDiags = @($loosePublished[0].params.diagnostics)
Check ($looseDiags.Count -eq 1) "loose folder: the broken constraint is the one diagnostic ($($looseDiags.Count) reported)"
if ($looseDiags.Count -ge 1) {
    Check ($looseDiags[0].message.Contains("type argument 'bool' for 'T' does not satisfy 'T: numeric?' of 'Box'")) "loose folder: the constraint that bites is reported, not buried"
    Check ($looseDiags[0].range.start.line -eq 54) "loose folder: the error is on the line that was edited"
}
Check (@($messages3 | Where-Object { $_.method -eq 'textDocument/publishDiagnostics' -and ($_.params.diagnostics | Where-Object { $_.message -like '*already declared*' }) }).Count -eq 0) "loose folder: neighbours in the same folder are not reported as duplicates"
Check ($stderr3 -like '*compiled 1 file(s)*') "loose folder: the server says it compiled one file"
# ------------------------------------------- methods with type parameters of their own
# A generic method is not one function but a family of them, so it lives outside ClassInfo.Methods:
# hover shows the signature the call made of it and names the template underneath, completion
# offers it by name with the receiver's type arguments filled in, and the jump lands on the
# method's own declaration.
$gmHover = ($messages | Where-Object { $_.id -eq 110 } | Select-Object -First 1).result.contents.value
Check ($gmHover.Contains('Map : func(f func(int64) string) string')) "generic method: hover shows the signature the call made"
Check ($gmHover.Contains('instantiated as `Map[int64, string]` from `Map : func[T, U](f func(T) U) U`')) "generic method: hover names the instance and the template"
Check ($gmHover -like '*method in Box*') "generic method: hover says which class it belongs to"
Check ($gmHover -notlike '*<error>*') "generic method: the signature has no unresolved type"
$gmLitHover = ($messages | Where-Object { $_.id -eq 113 } | Select-Object -First 1).result.contents.value
Check ($gmLitHover.Contains('Box : class Box[int64]')) "generic class: hover on a literal shows the instance, not the template"
$gmDefinition = ($messages | Where-Object { $_.id -eq 111 } | Select-Object -First 1).result
Check ($null -ne $gmDefinition.range) "generic method: definition answers a location"
Check ($gmDefinition.range.start.line -eq 6) "generic method: the jump lands on 'func (b Box[T]) Map[U]'"
$gmMembers = @(($messages | Where-Object { $_.id -eq 112 } | Select-Object -First 1).result.items)
$gmLabels = @($gmMembers | ForEach-Object { $_.label })
Check ($gmLabels -contains 'Map') "generic method: completion after 'b.' offers it"
Check ($gmLabels -contains 'Get') "generic method: completion after 'b.' still offers the plain methods"
Check ($gmLabels -contains 'v') "generic method: completion after 'b.' still offers the properties"
$gmItem = $gmMembers | Where-Object { $_.label -eq 'Map' } | Select-Object -First 1
Check ($gmItem.detail -eq 'func[U](f func(int64) U) U') "generic method: the completion detail fills in the receiver's type argument"
# ------------------------------------------- a member access that is still being typed
# '"knot".' with the name missing does not compile, and the statement must still be checked far
# enough for the receiver to have a type - otherwise completion after the dot is empty in exactly
# the moment the user is typing it.
$incDir = Join-Path $fixtureDir 'incomplete'
$incFile = Join-Path $incDir 'main.knot'
$incUri = 'file:///' + ((Resolve-Path $incFile).Path.Substring(0, 1).ToLower()) + '%3A' + ((Resolve-Path $incFile).Path.Substring(2).Replace('\', '/'))
$incText = ([System.IO.File]::ReadAllText($incFile)).Replace('\', '\\').Replace('"', '\"').Replace("`r", '\r').Replace("`n", '\n')

$inc = @()
$inc += Frame ('{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"processId":null,"rootUri":"' + $fixtureRoot + '","capabilities":{}}}')
$inc += Frame '{"jsonrpc":"2.0","method":"initialized","params":{}}'
$inc += Frame ('{"jsonrpc":"2.0","method":"textDocument/didOpen","params":{"textDocument":{"uri":"' + $incUri + '","languageId":"knot","version":1,"text":"' + $incText + '"}}}')
# line 6 (0-based 5): println("knot".) - the cursor right after the dot
$inc += Frame ('{"jsonrpc":"2.0","id":2,"method":"textDocument/completion","params":{"textDocument":{"uri":"' + $incUri + '"},"position":{"line":5,"character":19}}}')
$inc += Frame '{"jsonrpc":"2.0","id":9,"method":"shutdown","params":null}'
$inc += Frame '{"jsonrpc":"2.0","method":"exit","params":null}'

$in4 = Join-Path $temp 'knot-lsp-in4.txt'
$out4 = Join-Path $temp 'knot-lsp-out4.txt'
$err4 = Join-Path $temp 'knot-lsp-err4.txt'
[System.IO.File]::WriteAllBytes($in4, [System.Text.Encoding]::UTF8.GetBytes(($inc -join '')))
$proc4 = Start-Process -FilePath $exe -WorkingDirectory $repo -NoNewWindow -PassThru `
    -RedirectStandardInput $in4 -RedirectStandardOutput $out4 -RedirectStandardError $err4
if (-not $proc4.WaitForExit(20000)) { $proc4.Kill(); Write-Host "FAIL the fourth session did not exit" -ForegroundColor Red; exit 1 }
$messages4 = @(Read-Messages ([System.IO.File]::ReadAllText($out4)))

$incItems = @(($messages4 | Where-Object { $_.id -eq 2 } | Select-Object -First 1).result.items | ForEach-Object { $_.label })
Check ($incItems -contains 'ToUpper') "incomplete expression: completion after the dot still offers the receiver's methods"
Check ($incItems -contains 'Split') "incomplete expression: the whole impl block is offered"
Check ($incItems -notcontains 'println') "incomplete expression: the fallback list of every name is not what it answers"
$incDiagnostics = @($messages4 | Where-Object { $_.method -eq 'textDocument/publishDiagnostics' -and $_.params.uri -like '*incomplete*' } | ForEach-Object { $_.params.diagnostics } | ForEach-Object { $_ })
Check (@($incDiagnostics | Where-Object { $_.message -like "*field or method name after '.'*" }).Count -eq 1) "incomplete expression: the missing name is still reported"

if ($failures.Count -gt 0) {
    Write-Host "LSP tests failed: $($failures.Count)" -ForegroundColor Red
    Write-Host "--- server stderr ---"
    Write-Host $stderr
    Write-Host "--- raw stdout ---"
    Write-Host $stdout
    exit 1
}
Check ($stderr -like '*reusing the cached compilation*') "returning to a program that did not change reuses its compile"
Check ($stderr -like '*reused*') "unchanged files keep their parse tree"

Write-Host "LSP tests passed" -ForegroundColor Green
