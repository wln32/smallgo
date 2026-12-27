# Knot for VS Code

Zero-dependency client for the Knot language server `knot-lsp.exe` (hand-rolled JSON-RPC over
stdio, plus a small TextMate grammar for syntax highlighting). No npm install, no `vsce`
packaging needed.

## 1. Build the server first

The extension starts `knot-lsp.exe`, so the server must exist:

```powershell
cd C:\Users\Administrator\Desktop\cs_projects\smallgo-compiler
dotnet build                                   # -> lsp\bin\Debug\net10.0\knot-lsp.exe (JIT build)

# recommended: the native single file, an order of magnitude faster per compile
dotnet publish lsp\knot-lsp.csproj -c Release -r win-x64 -p:KnotNative=true
Test-Path .\lsp\bin\Release\net10.0\win-x64\publish\knot-lsp.exe   # must print True
```

The client runs the **newest** `knot-lsp.exe` it finds among the three build shapes - Release
native publish, Release build, Debug build (`lsp\bin\<config>\<tfm>\...`) - and only then `PATH`.
Newest rather than a fixed order: a published binary that predates your last `dotnet build` is a
server from before your last change, and it reports errors the compiler no longer has. Among
binaries of the same age the native one wins, because it answers in milliseconds. `knot.exe` is the
compiler CLI and is not a candidate: it has no language server in it.

After changing the compiler, refresh what the editor and the command line run with
`pwsh publish.ps1` (stops the running server, publishes both binaries, and reports whether they are
newer than every source file), then run `Knot: Restart Language Server`.

Measured on this machine: the first compile of the 6-file test package takes 135 ms with the
Debug build and **2 ms** with the native one; a whole client session 291 ms vs 60 ms.
`tests\bench-release-vs-debug.ps1` reproduces those numbers.

## 2. Install the extension

```powershell
# copy the folder into VS Code's extensions directory (unpacked extension)
powershell -File editors\vscode\install.ps1

# or, if you want to edit extension.js and see the change after "Developer: Reload Window":
powershell -File editors\vscode\install.ps1 -Link

# uninstall
powershell -File editors\vscode\install.ps1 -Remove
```

This copies the folder to `%USERPROFILE%\.vscode\extensions\knot.knot-0.1.0`.
VS Code scans that directory on startup, so **restart VS Code** (or run
`Developer: Reload Window`) afterwards.

<details>
<summary>Doing it by hand instead</summary>

```powershell
$dst = "$env:USERPROFILE\.vscode\extensions\knot.knot-0.1.0"
Copy-Item editors\vscode\* $dst -Recurse -Force
```
</details>

## 3. Open a workspace

```powershell
code C:\Users\Administrator\Desktop\cs_projects\smallgo-compiler   # or any folder with .knot files
# then open examples\hello.knot (or any .knot file)
```

The extension activates on the first `.knot` file. To see what the server is doing:
`View → Output → Knot`.

## 4. What you get

| Feature | How to try it |
|---|---|
| **Errors / squiggles** | open `tests/errors/err_type.knot` — red underline under the string on the `var x int64 = "hello"` line |
| **Hover** | hover a name, e.g. `p` in `examples/hello.knot` → `p : Point` + kind + declaration line |
| **Go to definition** | F12 on `Point` or on a method name → jumps to the declaration (works across files) |
| **Outline** | `Ctrl+Shift+O` / the Explorer's Outline view → class with fields/methods, functions with locals |
| **Completion** | type `p.` → only the members of `p`'s type (`x`, `y`, `Sum`); anywhere else → locals in scope, globals, functions, classes, builtin types, keywords |
| **Find references** | `Shift+F12` on a name → every place it is used, declaration included |
| **Rename** | `F2` on a name → renames the declaration and every use (even across files); reserved words like `class` are refused with a message |
| **Folding** | the `{ }` blocks of classes/functions/`if`/`for` fold (`Ctrl+Shift+[`), plus multi-line `/* */` comments |
| **Syntax highlighting** | `.knot` files get keywords/types/comments/strings — `package` / `import` are keywords, the package name after `package` and an import alias are highlighted as namespaces, the import path as a string |
| **Semantic highlighting** | the colours come from the compiler, not a regex: a package name, a class, a method, a field, a function, a local and a type parameter each look different, so `shapes.Point` reads as "namespace + class" |
| **Quick fixes** | `Ctrl+.` (or the light bulb) on a squiggle: private member used across packages → **Make 'X' public**; `undefined: colours` → **Import package "app/colours"**; an import nobody uses → **Remove unused import** |
| **Packages** | hover `shapes` (or the path on an `import` line) → `package shapes`, its import path, file count and where its `package` clause is; F12 on `shapes` → that clause; `shapes.` → what the package exports (`public` only); inside `import "` → the module's package paths |
| **Live updating** | fix an error → the squiggle disappears on save/typing |

## 5. If something does not work

| Symptom | Cause / fix |
|---|---|
| "Knot: knot-lsp.exe not found" | run `dotnet build` (or publish the native build), or set `knot.path` in settings to the full path of `knot-lsp.exe` |
| no squiggles, no hover | check the **Knot** output channel for `started: ...`; if it says `server exited with code 1`, run the same command in a terminal: `lsp\bin\Debug\net10.0\knot-lsp.exe` |
| extension not listed in `extensions` | VS Code caches the extension list — fully restart it (not just reload window); also confirm the folder name starts with `knot.knot-` |
| 诊断只在"问题"面板里，编辑器里没有波浪线 | URI 拼写不一致：服务器（.NET）给的是 `file:///C:/...`，VS Code 用的是 `file:///c%3A/...`。客户端已经把每个回来的 URI 用 `fsPath` 重新构造过（`toUri()`），旧版客户端会有这个现象 |
| after rebuilding the compiler | run the `Knot: Restart Language Server` command (`Ctrl+Shift+P`) |
| 明明没改文件却报 `'X' is already declared` | 目录里有另一个文件也声明了 `X`：一个目录就是一个包。把 `knot.scope` 设成 `file`，或者把样例外开目录 |
| `dotnet build` fails with "being used by another process" on `knot-lsp.exe` | the language server VS Code started is holding the exe. Reload the window (or kill the `knot-lsp` process) **before** building, then `Knot: Restart Language Server` afterwards |

## Two URI gotchas (both fixed, kept here for the record)

1. **VS Code → server**: VS Code writes `file:///c%3A/Users/...` (lower-case drive, percent-encoded
   colon). .NET's `Uri.LocalPath` turns that into `/c:/Users/...` — a path with a leading slash —
   so `LspJson.ToPath` drops the slash before `Path.GetFullPath`. Without that fix `didOpen` was
   silently ignored (no diagnostics) and hover/definition answered `null`.
2. **server → VS Code**: .NET prints `file:///C:/Users/...`. Diagnostics are keyed by the URI
   *string*, so they landed under a spelling the editor does not use: visible in the Problems
   panel, but no squiggles in the editor. The client now rebuilds every incoming URI from its
   `fsPath` (`toUri()`), which also makes cross-file go-to-definition open the right document.

Both directions are covered by `tests/test-lsp.ps1` (it drives the session with the VS Code
spelling). The `[server] didOpen <path>` line in the **Knot** output channel is the quickest
way to see which path the server ended up with.

## Notes

- The extension is an **unpacked** development extension: it is not signed and not from the
  marketplace, which is fine for local use.
- **一个目录 = 一个包**——除非它不在模块里。在模块里（上方有 `knot.mod`），服务器把"当前文件所在
  目录的 `*.knot` + 所有打开过的缓冲区"当作**入口包**，其余包由文件里的 `import` 声明自己拉进来
  （和命令行一套规则）。**没有 `knot.mod` 的目录是一堆松散文件**：每个文件各自编译，因为这种目录里
  谁也 import 不了谁——这也正是一堆互不相干的样例/测试需要的（以前它们会被并成一个包，把共用的
  `class`/`func` 名字判成重复声明，真正要看的那条错误反而被埋掉）。
- **`knot.scope`**（设置项，默认 `package`）决定"什么算一个程序"：
  `package` = 当前文件所在目录（上面那条规则照旧生效）；`folder` = 整个工作区当一个程序；
  `file` = 只看当前这一个文件。现在基本不用动它了；只有在模块里也想让样例互不相干时才需要设成 `file`。
- **跨包也能跳**：`shapes.Point` 上按 F12 会跳到 `shapes/` 目录里那个类的声明；`shapes.` 后面按
  补全会列出那个包 `public` 的东西（私有名不会出现）。模块边界由 `knot.mod` 决定，所以打开
  `examples/packages/` 下的文件时，编辑器知道 `demo/shapes` 指的是哪个目录。
- Open buffers win over files on disk, up to 1 MB of compile-time lisp steps etc. — see the
  "语言服务器（LSP）" section of the main README for the server-side details.
