// Minimal VS Code client for `smallgo lsp`: starts the server over stdio and connects the
// standard LSP features. Adjust SMALLGO_EXE if the compiler lives somewhere else.
const vscode = require('vscode');
const path = require('path');
const cp = require('child_process');

let client = null;
let outputChannel = null;

class SmallGoClient {
    constructor(serverPath, workspaceRoot) {
        this.serverPath = serverPath;
        this.workspaceRoot = workspaceRoot;
    }
}

/** Connects to `smallgo lsp`. A hand-rolled client keeps this extension dependency free. */
function startClient(serverPath, workspaceRoot) {
    const proc = cp.spawn(serverPath, ['lsp'], { cwd: workspaceRoot });
    let buffer = Buffer.alloc(0);
    const pending = new Map();
    const handlers = new Map();
    let nextId = 1;

    proc.stdout.on('data', (chunk) => {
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
                handleMessage(JSON.parse(body));
            } catch (err) {
                outputChannel.appendLine(`bad message: ${err}`);
            }
        }
    });

    proc.stderr.on('data', (chunk) => outputChannel.appendLine(`[server] ${chunk}`));

    function send(message) {
        const body = Buffer.from(JSON.stringify(message), 'utf8');
        proc.stdin.write(`Content-Length: ${body.length}\r\n\r\n`);
        proc.stdin.write(body);
    }

    function notify(method, params) {
        send({ jsonrpc: '2.0', method, params });
    }

    function request(method, params) {
        const id = nextId++;
        return new Promise((resolve) => {
            pending.set(id, resolve);
            send({ jsonrpc: '2.0', id, method, params });
        });
    }

    function handleMessage(message) {
        if (message.id !== undefined && pending.has(message.id)) {
            pending.get(message.id)(message.result === undefined ? null : message.result);
            pending.delete(message.id);
            return;
        }
        const handler = handlers.get(message.method);
        if (handler) handler(message.params);
    }

    function onNotification(method, handler) {
        handlers.set(method, handler);
    }

    return { proc, request, notify, onNotification };
}

function positionOf(document, position) {
    return { line: position.line, character: position.character };
}

function rangeOf(range) {
    return new vscode.Range(range.start.line, range.start.character, range.end.line, range.end.character);
}

function activate(context) {
    if (!vscode.workspace.workspaceFolders || vscode.workspace.workspaceFolders.length === 0) return;
    const workspaceRoot = vscode.workspace.workspaceFolders[0].uri.fsPath;
    const configured = vscode.workspace.getConfiguration('smallgo').get('path');
    const serverPath = configured || path.join(workspaceRoot, 'bin', 'Debug', 'net10.0', 'smallgo.exe');

    outputChannel = vscode.window.createOutputChannel('SmallGo');
    const server = startClient(serverPath, workspaceRoot);

    const diagnostics = vscode.languages.createDiagnosticCollection('smallgo');
    context.subscriptions.push(diagnostics);

    server.onNotification('textDocument/publishDiagnostics', (params) => {
        const uri = vscode.Uri.parse(params.uri);
        const items = params.diagnostics.map((d) => {
            const diagnostic = new vscode.Diagnostic(
                rangeOf(d.range),
                d.message,
                d.severity === 1 ? vscode.DiagnosticSeverity.Error : vscode.DiagnosticSeverity.Warning);
            diagnostic.source = d.source;
            return diagnostic;
        });
        diagnostics.set(uri, items);
    });

    server.request('initialize', {
        processId: process.pid,
        rootUri: vscode.Uri.file(workspaceRoot).toString(),
        capabilities: {},
    }).then(() => server.notify('initialized', {}));

    function syncDocument(document) {
        server.notify('textDocument/didOpen', {
            textDocument: {
                uri: document.uri.toString(),
                languageId: 'smallgo',
                version: document.version,
                text: document.getText(),
            },
        });
    }

    for (const document of vscode.workspace.textDocuments) {
        if (document.languageId === 'smallgo') syncDocument(document);
    }

    context.subscriptions.push(vscode.workspace.onDidOpenTextDocument((d) => {
        if (d.languageId === 'smallgo') syncDocument(d);
    }));

    context.subscriptions.push(vscode.workspace.onDidChangeTextDocument((e) => {
        if (e.document.languageId !== 'smallgo') return;
        server.notify('textDocument/didChange', {
            textDocument: { uri: e.document.uri.toString(), version: e.document.version },
            contentChanges: [{ text: e.document.getText() }],
        });
    }));

    context.subscriptions.push(vscode.workspace.onDidCloseTextDocument((d) => {
        if (d.languageId !== 'smallgo') return;
        diagnostics.delete(d.uri);
        server.notify('textDocument/didClose', { textDocument: { uri: d.uri.toString() } });
    }));

    context.subscriptions.push(vscode.languages.registerHoverProvider('smallgo', {
        async provideHover(document, position) {
            const result = await server.request('textDocument/hover', {
                textDocument: { uri: document.uri.toString() },
                position: positionOf(document, position),
            });
            if (!result || !result.contents) return null;
            return new vscode.Hover(new vscode.MarkdownString(result.contents.value), rangeOf(result.range));
        },
    }));

    context.subscriptions.push(vscode.languages.registerDefinitionProvider('smallgo', {
        async provideDefinition(document, position) {
            const result = await server.request('textDocument/definition', {
                textDocument: { uri: document.uri.toString() },
                position: positionOf(document, position),
            });
            if (!result || !result.uri) return null;
            return new vscode.Location(vscode.Uri.parse(result.uri), rangeOf(result.range));
        },
    }));

    context.subscriptions.push(vscode.languages.registerDocumentSymbolProvider('smallgo', {
        async provideDocumentSymbols(document) {
            const result = await server.request('textDocument/documentSymbol', {
                textDocument: { uri: document.uri.toString() },
            });
            if (!result) return [];
            const convert = (node) => new vscode.DocumentSymbol(
                node.name,
                node.detail || '',
                node.kind,
                rangeOf(node.range),
                rangeOf(node.selectionRange),
                (node.children || []).map(convert));
            return result.map(convert);
        },
    }));

    context.subscriptions.push(vscode.commands.registerCommand('smallgo.restart', () => {
        vscode.window.showInformationMessage('Restart the window to restart the SmallGo server.');
    }));

    context.subscriptions.push({ dispose: () => server.proc.kill() });
}

function deactivate() { }

module.exports = { activate, deactivate };
