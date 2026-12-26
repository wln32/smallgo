// Minimal VS Code client for the Knot language server (knot-lsp).
// No npm dependencies: JSON-RPC over stdio is hand rolled, so installing the extension is just
// "copy this folder into ~/.vscode/extensions/knot.knot-0.1.0".
const vscode = require('vscode');
const path = require('path');
const cp = require('child_process');
const { findServer, SERVER_EXE_NAME } = require('./findServer');

let outputChannel = null;
let diagnostics = null;
let server = null;
let registered = false;

function log(message) {
    if (outputChannel) outputChannel.appendLine(message);
}

/**
 * Finds the server: the "knot.path" setting wins, then knot-lsp.exe under lsp/bin/<config>/<tfm>/
 * in each root and its parents (Release - the native build - before Debug), so opening a
 * sub-folder of the compiler repo still works, then PATH.
 */
function resolveServerPath(roots) {
    const configured = vscode.workspace.getConfiguration('knot').get('path');
    const found = findServer(roots, configured, process.env.PATH);
    if (found) log(`using server: ${found}`);
    return found;
}

/** One running language server process with a tiny JSON-RPC client on top of stdio. */
class Server {
    constructor(serverPath, rootPath) {
        this.pending = new Map();
        this.handlers = new Map();
        this.nextId = 1;
        this.notifications = [];
        this.exited = false;

        // knot-lsp takes no arguments: it is the server itself, not "knot lsp"
        this.process = cp.spawn(serverPath, [], { cwd: rootPath || undefined });
        log(`started: ${serverPath}`);

        let buffer = Buffer.alloc(0);
        this.process.stdout.on('data', (chunk) => {
            buffer = Buffer.concat([buffer, chunk]);
            for (;;) {
                const headerEnd = buffer.indexOf('\r\n\r\n');
                if (headerEnd < 0) return;
                const header = buffer.slice(0, headerEnd).toString('ascii');
                const match = /Content-Length:\s*(\d+)/i.exec(header);
                if (!match) return;
                const length = parseInt(match[1], 10);
                const bodyStart = headerEnd + 4;
                if (buffer.length < bodyStart + length) return;
                const body = buffer.slice(bodyStart, bodyStart + length).toString('utf8');
                buffer = buffer.slice(bodyStart + length);
                try {
                    this.dispatch(JSON.parse(body));
                } catch (err) {
                    log(`bad message from server: ${err}`);
                }
            }
        });

        this.process.stderr.on('data', (chunk) => log(`[server] ${chunk}`.trimEnd()));
        this.process.on('error', (err) => log(`server error: ${err.message}`));
        this.process.on('exit', (code) => {
            this.exited = true;
            log(`server exited with code ${code}`);
        });
    }

    dispatch(message) {
        if (message.id !== undefined && this.pending.has(message.id)) {
            // the second argument carries a protocol error (e.g. "that name is reserved"), which
            // a request handler may want to report to the user
            this.pending.get(message.id)(message.result === undefined ? null : message.result, message.error || null);
            this.pending.delete(message.id);
            return;
        }
        const handler = this.handlers.get(message.method);
        if (handler) {
            try {
                handler(message.params);
            } catch (err) {
                log(`handler for ${message.method} failed: ${err}`);
            }
        }
    }

    on(method, handler) {
        this.handlers.set(method, handler);
    }

    notify(method, params) {
        if (this.exited) return;
        this.write({ jsonrpc: '2.0', method, params });
    }

    request(method, params) {
        if (this.exited) return Promise.resolve(null);
        const id = this.nextId++;
        return new Promise((resolve) => {
            this.pending.set(id, resolve);
            this.write({ jsonrpc: '2.0', id, method, params });
        });
    }

    write(message) {
        const body = Buffer.from(JSON.stringify(message), 'utf8');
        this.process.stdin.write(`Content-Length: ${body.length}\r\n\r\n`);
        this.process.stdin.write(body);
    }

    stop() {
        if (this.exited) return;
        this.notify('shutdown', null);
        this.notify('exit', null);
        try {
            this.process.stdin.end();
            this.process.kill();
        } catch (err) {
            log(`stop failed: ${err}`);
        }
    }
}

function syncOpenDocuments(current) {
    for (const document of vscode.workspace.textDocuments) {
        if (document.languageId !== 'knot') continue;
        current.notify('textDocument/didOpen', {
            textDocument: {
                uri: document.uri.toString(),
                languageId: 'knot',
                version: document.version,
                text: document.getText(),
            },
        });
    }
}

function startServer(context, documentHint) {
    const workspaceRoot = vscode.workspace.workspaceFolders && vscode.workspace.workspaceFolders.length > 0
        ? vscode.workspace.workspaceFolders[0].uri.fsPath
        : documentHint ? path.dirname(documentHint.uri.fsPath) : null;

    const serverPath = resolveServerPath([workspaceRoot, documentHint ? path.dirname(documentHint.uri.fsPath) : null]);
    if (!serverPath) {
        log(`not found. Looked from: ${workspaceRoot || '(no workspace) ' + (documentHint ? documentHint.uri.fsPath : '')}`);
        vscode.window.showErrorMessage(
            'Knot: knot-lsp.exe not found. Run "dotnet build" in the compiler repo, ' +
            'or locate the executable.', 'Locate…', 'Open Output').then((choice) => {
            if (choice === 'Open Output') {
                outputChannel.show(true);
                return;
            }
            if (choice !== 'Locate…') return;
            vscode.window.showOpenDialog({
                canSelectMany: false,
                openLabel: 'Use this knot-lsp.exe',
                filters: process.platform === 'win32' ? { Knot: ['exe'] } : undefined,
            }).then((files) => {
                if (!files || files.length === 0) return;
                const chosen = files[0].fsPath;
                log(`user located: ${chosen}`);
                vscode.workspace.getConfiguration('knot')
                    .update('path', chosen, vscode.ConfigurationTarget.Global)
                    .then(() => {
                        vscode.window.showInformationMessage(`Knot: using ${chosen}`);
                        startServer(context, documentHint);
                    });
            });
        });
        return null;
    }

    const current = new Server(serverPath, workspaceRoot);
    server = current;

    current.on('textDocument/publishDiagnostics', (params) => {
        const uri = toUri(params.uri);
        const items = (params.diagnostics || []).map((d) => {
            const diagnostic = new vscode.Diagnostic(
                new vscode.Range(d.range.start.line, d.range.start.character, d.range.end.line, d.range.end.character),
                d.message,
                d.severity === 1 ? vscode.DiagnosticSeverity.Error : vscode.DiagnosticSeverity.Warning);
            diagnostic.source = d.source || 'knot';
            return diagnostic;
        });
        diagnostics.set(uri, items);
    });

    current.request('initialize', {
        processId: process.pid,
        rootUri: workspaceRoot ? vscode.Uri.file(workspaceRoot).toString() : null,
        // what counts as one program: the document's folder (default), the whole workspace, or
        // only the document itself (for a folder of unrelated snippets)
        initializationOptions: {
            scope: vscode.workspace.getConfiguration('knot').get('scope') || 'package',
        },
        capabilities: {
            textDocument: {
                hover: { contentFormat: ['markdown'] },
                documentSymbol: { hierarchicalDocumentSymbolSupport: true },
                completion: { completionItem: { snippetSupport: false } },
                references: {},
                rename: { prepareSupport: true },
                foldingRange: { lineFoldingOnly: true },
            },
        },
    }).then(() => {
        current.notify('initialized', {});
        syncOpenDocuments(current);
    });

    return current;
}

function toRange(range) {
    return new vscode.Range(range.start.line, range.start.character, range.end.line, range.end.character);
}

/**
 * The server is a .NET process, so it reports URIs as `file:///C:/x/y.knot`, while VS Code keys
 * documents and diagnostics by `file:///c%3A/x/y.knot`. Diagnostics stored under the other spelling
 * still show up in the Problems panel but never as squiggles in the editor, so every incoming URI
 * is rebuilt through the local path first.
 */
function toUri(uriString) {
    const parsed = vscode.Uri.parse(uriString);
    return parsed.scheme === 'file' ? vscode.Uri.file(parsed.fsPath) : parsed;
}

/** A `{ changes: { uri: [edit] } }` workspace edit as a VS Code WorkspaceEdit. */
function toWorkspaceEdit(edit) {
    const workspaceEdit = new vscode.WorkspaceEdit();
    const changes = edit && edit.changes ? edit.changes : {};
    for (const [uri, edits] of Object.entries(changes)) {
        for (const one of edits) workspaceEdit.replace(toUri(uri), toRange(one.range), one.newText);
    }
    return workspaceEdit;
}

function activate(context) {
    outputChannel = vscode.window.createOutputChannel('Knot');
    diagnostics = vscode.languages.createDiagnosticCollection('knot');
    context.subscriptions.push(outputChannel, diagnostics);

    // Start as soon as a Knot document shows up (that is also the activation event, so a
    // workspace folder is usually there; the delay is what makes "just opened one file" work).
    startServer(context, null);

    context.subscriptions.push(vscode.workspace.onDidOpenTextDocument((document) => {
        if (document.languageId !== 'knot') return;
        if (!server || server.exited) {
            startServer(context, document);
            return;
        }
        server.notify('textDocument/didOpen', {
            textDocument: {
                uri: document.uri.toString(),
                languageId: 'knot',
                version: document.version,
                text: document.getText(),
            },
        });
    }));

    context.subscriptions.push(vscode.workspace.onDidChangeTextDocument((change) => {
        if (change.document.languageId !== 'knot' || !server) return;
        server.notify('textDocument/didChange', {
            textDocument: { uri: change.document.uri.toString(), version: change.document.version },
            contentChanges: [{ text: change.document.getText() }],
        });
    }));

    context.subscriptions.push(vscode.workspace.onDidCloseTextDocument((document) => {
        if (document.languageId !== 'knot') return;
        diagnostics.delete(document.uri);
        if (server) server.notify('textDocument/didClose', { textDocument: { uri: document.uri.toString() } });
    }));

    context.subscriptions.push(vscode.workspace.onDidSaveTextDocument((document) => {
        if (document.languageId !== 'knot' || !server) return;
        server.notify('textDocument/didSave', { textDocument: { uri: document.uri.toString() } });
    }));

    if (!registered) {
        registered = true;

        context.subscriptions.push(vscode.languages.registerHoverProvider('knot', {
            async provideHover(document, position) {
                if (!server) return null;
                const result = await server.request('textDocument/hover', {
                    textDocument: { uri: document.uri.toString() },
                    position: { line: position.line, character: position.character },
                });
                if (!result || !result.contents) return null;
                return new vscode.Hover(new vscode.MarkdownString(result.contents.value), toRange(result.range));
            },
        }));

        context.subscriptions.push(vscode.languages.registerDefinitionProvider('knot', {
            async provideDefinition(document, position) {
                if (!server) return null;
                const result = await server.request('textDocument/definition', {
                    textDocument: { uri: document.uri.toString() },
                    position: { line: position.line, character: position.character },
                });
                if (!result || !result.uri) return null;
                return new vscode.Location(toUri(result.uri), toRange(result.range));
            },
        }));

        context.subscriptions.push(vscode.languages.registerDocumentSymbolProvider('knot', {
            async provideDocumentSymbols(document) {
                if (!server) return [];
                const result = await server.request('textDocument/documentSymbol', {
                    textDocument: { uri: document.uri.toString() },
                });
                if (!result) return [];
                const convert = (node) => new vscode.DocumentSymbol(
                    node.name,
                    node.detail || '',
                    node.kind,
                    toRange(node.range),
                    toRange(node.selectionRange),
                    (node.children || []).map(convert));
                return result.map(convert);
            },
        }));

        context.subscriptions.push(vscode.languages.registerCompletionItemProvider('knot', {
            async provideCompletionItems(document, position) {
                if (!server) return [];
                const result = await server.request('textDocument/completion', {
                    textDocument: { uri: document.uri.toString() },
                    position: { line: position.line, character: position.character },
                });
                if (!result || !result.items) return [];
                // the server sends complete items (label, kind, detail): nothing to resolve later
                return result.items.map((item) => {
                    const completion = new vscode.CompletionItem(item.label, item.kind);
                    if (item.detail) completion.detail = item.detail;
                    return completion;
                });
            },
        }, '.', '?'));

        context.subscriptions.push(vscode.languages.registerReferenceProvider('knot', {
            async provideReferences(document, position, context) {
                if (!server) return [];
                const result = await server.request('textDocument/references', {
                    textDocument: { uri: document.uri.toString() },
                    position: { line: position.line, character: position.character },
                    context: { includeDeclaration: context.includeDeclaration },
                });
                if (!Array.isArray(result)) return [];
                return result.map((location) => new vscode.Location(toUri(location.uri), toRange(location.range)));
            },
        }));

        context.subscriptions.push(vscode.languages.registerRenameProvider('knot', {
            async prepareRename(document, position) {
                if (!server) return null;
                const result = await server.request('textDocument/prepareRename', {
                    textDocument: { uri: document.uri.toString() },
                    position: { line: position.line, character: position.character },
                });
                if (!result || !result.range) return null;
                return { range: toRange(result.range), placeholder: result.placeholder || '' };
            },
            async provideRenameEdits(document, position, newName) {
                if (!server) return null;
                const [result, error] = await server.request('textDocument/rename', {
                    textDocument: { uri: document.uri.toString() },
                    position: { line: position.line, character: position.character },
                    newName,
                });
                if (!result || !result.changes) {
                    if (error && error.message) vscode.window.showErrorMessage(`Knot: ${error.message}`);
                    return null;
                }
                return toWorkspaceEdit(result);
            },
        }));

        context.subscriptions.push(vscode.languages.registerFoldingRangeProvider('knot', {
            async provideFoldingRanges(document) {
                if (!server) return [];
                const result = await server.request('textDocument/foldingRange', {
                    textDocument: { uri: document.uri.toString() },
                });
                if (!Array.isArray(result)) return [];
                return result.map((range) => new vscode.FoldingRange(
                    range.startLine,
                    range.endLine,
                    range.kind === 'comment' ? vscode.FoldingRangeKind.Comment : vscode.FoldingRangeKind.Region));
            },
        }));

        // semantic highlighting: the server sends the token stream from its symbol table, the
        // legend below is the same table in the same order (see SemanticTokensProvider)
        const tokenTypes = ['namespace', 'class', 'method', 'property', 'function', 'variable', 'typeParameter', 'keyword'];
        const tokenModifiers = ['declaration', 'definition', 'readonly'];
        const legend = new vscode.SemanticTokensLegend(tokenTypes, tokenModifiers);

        context.subscriptions.push(vscode.languages.registerDocumentSemanticTokensProvider('knot', {
            async provideDocumentSemanticTokens(document) {
                if (!server) return new vscode.SemanticTokens(new Uint32Array());
                const result = await server.request('textDocument/semanticTokens/full', {
                    textDocument: { uri: document.uri.toString() },
                });
                const data = result && Array.isArray(result.data) ? result.data : [];
                return new vscode.SemanticTokens(new Uint32Array(data));
            },
        }, legend));

        context.subscriptions.push(vscode.languages.registerCodeActionsProvider('knot', {
            async provideCodeActions(document, range) {
                if (!server) return [];
                const result = await server.request('textDocument/codeAction', {
                    textDocument: { uri: document.uri.toString() },
                    range: {
                        start: { line: range.start.line, character: range.start.character },
                        end: { line: range.end.line, character: range.end.character },
                    },
                    context: { diagnostics: [] },
                });
                if (!Array.isArray(result)) return [];
                return result.map((action) => {
                    const fix = new vscode.CodeAction(action.title, vscode.CodeActionKind.QuickFix);
                    fix.edit = toWorkspaceEdit(action.edit);
                    return fix;
                });
            },
        }, { providedCodeActionKinds: [vscode.CodeActionKind.QuickFix] }));

        context.subscriptions.push(vscode.commands.registerCommand('knot.restart', () => {
            if (server) server.stop();
            server = null;
            diagnostics.clear();
            startServer(context, vscode.window.activeTextEditor ? vscode.window.activeTextEditor.document : null);
            vscode.window.showInformationMessage('Knot: language server restarted.');
        }));
    }

    context.subscriptions.push({ dispose: () => { if (server) server.stop(); } });
}

function deactivate() {
    if (server) server.stop();
    server = null;
}

module.exports = { activate, deactivate };
