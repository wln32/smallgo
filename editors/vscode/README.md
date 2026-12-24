# SmallGo for VS Code

Zero-dependency client for `smallgo lsp` (hand-rolled JSON-RPC over stdio, plus a small
TextMate grammar for syntax highlighting). No npm install, no `vsce` packaging needed.

## 1. Build the compiler first

The extension starts `smallgo.exe lsp`, so the server must exist:

```powershell
cd C:\Users\Administrator\Desktop\cs_projects\smallgo-compiler
dotnet build
Test-Path .\bin\Debug\net10.0\smallgo.exe    # must print True
```

## 2. Install the extension

```powershell
# copy the folder into VS Code's extensions directory (unpacked extension)
powershell -File editors\vscode\install.ps1

# or, if you want to edit extension.js and see the change after "Developer: Reload Window":
powershell -File editors\vscode\install.ps1 -Link

# uninstall
powershell -File editors\vscode\install.ps1 -Remove
```

This copies the folder to `%USERPROFILE%\.vscode\extensions\smallgo.smallgo-0.1.0`.
VS Code scans that directory on startup, so **restart VS Code** (or run
`Developer: Reload Window`) afterwards.

<details>
<summary>Doing it by hand instead</summary>

```powershell
$dst = "$env:USERPROFILE\.vscode\extensions\smallgo.smallgo-0.1.0"
Copy-Item editors\vscode\* $dst -Recurse -Force
```
</details>

## 3. Open a workspace

```powershell
code C:\Users\Administrator\Desktop\cs_projects\smallgo-compiler   # or any folder with .sg files
# then open examples\hello.sg (or any .sg file)
```

The extension activates on the first `.sg` file. To see what the server is doing:
`View → Output → SmallGo`.

## 4. What you get

| Feature | How to try it |
|---|---|
| **Errors / squiggles** | open `tests/errors/err_type.sg` — red underline under the string on the `var x int64 = "hello"` line |
| **Hover** | hover a name, e.g. `p` in `examples/hello.sg` → `p : Point` + kind + declaration line |
| **Go to definition** | F12 on `Point` or on a method name → jumps to the declaration (works across files) |
| **Outline** | `Ctrl+Shift+O` / the Explorer's Outline view → class with fields/methods, functions with locals |
| **Completion** | type `p.` → only the members of `p`'s type (`x`, `y`, `Sum`); anywhere else → locals in scope, globals, functions, classes, builtin types, keywords |
| **Find references** | `Shift+F12` on a name → every place it is used, declaration included |
| **Rename** | `F2` on a name → renames the declaration and every use (even across files); reserved words like `class` are refused with a message |
| **Folding** | the `{ }` blocks of classes/functions/`if`/`for` fold (`Ctrl+Shift+[`), plus multi-line `/* */` comments |
| **Syntax highlighting** | `.sg` files get keywords/types/comments/strings |
| **Live updating** | fix an error → the squiggle disappears on save/typing |

## 5. If something does not work

| Symptom | Cause / fix |
|---|---|
| "SmallGo: smallgo.exe not found" | run `dotnet build`, or set `smallgo.path` in settings to the full path of `smallgo.exe` |
| no squiggles, no hover | check the **SmallGo** output channel for `started: ...`; if it says `server exited with code 1`, run the same command in a terminal: `bin\Debug\net10.0\smallgo.exe lsp` |
| extension not listed in `extensions` | VS Code caches the extension list — fully restart it (not just reload window); also confirm the folder name starts with `smallgo.smallgo-` |
| 诊断只在"问题"面板里，编辑器里没有波浪线 | URI 拼写不一致：服务器（.NET）给的是 `file:///C:/...`，VS Code 用的是 `file:///c%3A/...`。客户端已经把每个回来的 URI 用 `fsPath` 重新构造过（`toUri()`），旧版客户端会有这个现象 |
| after rebuilding the compiler | run the `SmallGo: Restart Language Server` command (`Ctrl+Shift+P`) |
| `dotnet build` fails with "being used by another process" on `smallgo.exe` | the language server VS Code started is holding the exe. Reload the window (or kill the `smallgo.exe lsp` process) **before** building, then `SmallGo: Restart Language Server` afterwards |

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
spelling). The `[server] didOpen <path>` line in the **SmallGo** output channel is the quickest
way to see which path the server ended up with.

## Notes

- The extension is an **unpacked** development extension: it is not signed and not from the
  marketplace, which is fine for local use.
- **一个目录 = 一个程序**：SmallGo 没有包/import，交给编译器的文件就是一个程序。所以服务器默认把
  "当前文件所在目录的 `*.sg` + 所有打开过的缓冲区"当作一个程序 —— 这样仓库里放很多互不相关的
  例子/测试也不会互相干扰（打开本仓库试的时候，只有同一个目录里的 `.sg` 会一起编译）。
  想让整个工作区当一个程序，给 `initialize` 传 `initializationOptions: { "scope": "folder" }`。
- Open buffers win over files on disk, up to 1 MB of compile-time lisp steps etc. — see the
  "语言服务器（LSP）" section of the main README for the server-side details.
