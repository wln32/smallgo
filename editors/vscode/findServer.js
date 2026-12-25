// Locates the language server without any VS Code API, so it can be tested with plain node:
//   node -e "console.log(require('./findServer').findServer(['C:/x/tests/lsp'],'',process.env.PATH))"
//
// The server is its own executable (knot-lsp) since the CLI stopped linking the LSP:
//   lsp/bin/<config>/<tfm>/knot-lsp.exe              the normal build
//   lsp/bin/<config>/<tfm>/<rid>/publish/knot-lsp.exe the NativeAOT publish
// A single-binary tree (bin/<config>/<tfm>/knot.exe) still works: it is started with 'lsp'.
const path = require('path');
const fs = require('fs');

const EXE_NAME = process.platform === 'win32' ? 'knot-lsp.exe' : 'knot-lsp';
const SERVER_EXE_NAME = process.platform === 'win32' ? 'knot-lsp.exe' : 'knot-lsp';
const MAX_WALK_UP = 8;

/** Preferred order for build configurations: Debug first, then Release, then anything else. */
function configRank(name) {
    const lower = name.toLowerCase();
    return lower === 'debug' ? 0 : lower === 'release' ? 1 : 2;
}

/**
 * Every <base>/<config>/<tfm>/[<rid>/publish/]<exe> under one folder, Debug builds first.
 * @param {string} base folder holding bin (usually the repo root, or repo/lsp)
 * @param {string} exeName file to look for
 */
function buildOutputs(base, exeName) {
    const found = [];
    const bin = path.join(base, 'bin');
    if (!fs.existsSync(bin)) return found;
    let configs;
    try {
        configs = fs.readdirSync(bin);
    } catch (err) {
        return found;
    }
    configs.sort((a, b) => configRank(a) - configRank(b) || a.localeCompare(b));
    for (const config of configs) {
        const configDir = path.join(bin, config);
        try {
            if (!fs.statSync(configDir).isDirectory()) continue;
            for (const tfm of fs.readdirSync(configDir)) {
                const tfmDir = path.join(configDir, tfm);
                found.push(path.join(tfmDir, exeName));
                try {
                    for (const rid of fs.readdirSync(tfmDir)) {
                        found.push(path.join(tfmDir, rid, 'publish', exeName));
                    }
                } catch (err) {
                    // not a folder: only the plain candidate above applies
                }
            }
        } catch (err) {
            // unreadable folder: ignore it
        }
    }
    return found;
}

/** The command line arguments a given executable needs to become a language server. */
function argsFor(exePath) {
    const name = path.basename(exePath).toLowerCase();
    return name.startsWith('knot-lsp') ? [] : ['lsp'];
}

/**
 * Search order: the configured path, then build output in each root and its parents, then PATH.
 * @param {string[]} roots folders to start the walk from (workspace root, document folder)
 * @param {string} configured value of the "knot.path" setting
 * @param {string} pathEnv the PATH environment variable
 */
function findServer(roots, configured, pathEnv) {
    const candidates = [];
    if (configured) candidates.push(configured);

    for (const root of roots || []) {
        if (!root) continue;
        let directory = path.resolve(root);
        for (let depth = 0; depth < MAX_WALK_UP; depth++) {
            // the standalone server wins over the legacy single binary
            for (const candidate of buildOutputs(path.join(directory, 'lsp'), SERVER_EXE_NAME)) {
                candidates.push(candidate);
            }
            for (const candidate of buildOutputs(directory, EXE_NAME)) candidates.push(candidate);
            const parent = path.dirname(directory);
            if (parent === directory) break;
            directory = parent;
        }
    }

    for (const entry of (pathEnv || '').split(path.delimiter)) {
        if (!entry) continue;
        candidates.push(path.join(entry, SERVER_EXE_NAME));
        candidates.push(path.join(entry, EXE_NAME));
    }

    for (const candidate of candidates) {
        try {
            if (candidate && fs.existsSync(candidate) && fs.statSync(candidate).isFile()) return candidate;
        } catch (err) {
            // keep looking
        }
    }
    return null;
}

module.exports = { findServer, buildOutputs, argsFor, EXE_NAME, SERVER_EXE_NAME };
