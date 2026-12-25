// Locates the language server without any VS Code API, so it can be tested with plain node:
//   node -e "console.log(require('./findServer').findServer(['C:/x/tests/lsp'],'',process.env.PATH))"
//
// The server is its own executable, knot-lsp.exe. Two build shapes exist:
//   lsp/bin/<config>/<tfm>/<rid>/publish/knot-lsp.exe   NativeAOT single file (what "Release" means here)
//   lsp/bin/<config>/<tfm>/knot-lsp.exe                 framework-dependent build (Debug from `dotnet build`)
// Release comes first because the native build answers in milliseconds, where the Debug build pays
// for the .NET runtime and JIT warm-up on every start. Debug is the fallback for a checkout that
// was only `dotnet build`-ed. `knot.exe` is not a candidate any more: it is the compiler CLI and
// has no language server in it.
const path = require('path');
const fs = require('fs');

const SERVER_EXE_NAME = process.platform === 'win32' ? 'knot-lsp.exe' : 'knot-lsp';
const MAX_WALK_UP = 8;

/**
 * Preferred order for build configurations: Release first, then Debug, then anything else.
 */
function configRank(name) {
    const lower = name.toLowerCase();
    return lower === 'release' ? 0 : lower === 'debug' ? 1 : 2;
}

/**
 * Every <base>/<config>/<tfm>/[<rid>/publish/]<exe> under one folder: Release before Debug, and
 * inside a configuration the published (native) binary before the plain build output.
 * @param {string} base folder holding bin (repo/lsp)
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
                // <tfm>/<rid>/publish/knot-lsp.exe: the NativeAOT single file
                try {
                    for (const rid of fs.readdirSync(tfmDir)) {
                        found.push(path.join(tfmDir, rid, 'publish', exeName));
                    }
                } catch (err) {
                    // not a folder: only the plain candidate below applies
                }
                found.push(path.join(tfmDir, exeName));
            }
        } catch (err) {
            // unreadable folder: ignore it
        }
    }
    return found;
}

/**
 * Search order: the configured path, then lsp/bin/... in each root and its parents (so opening a
 * sub-folder of the compiler repo still works), then PATH.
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
            for (const candidate of buildOutputs(path.join(directory, 'lsp'), SERVER_EXE_NAME)) {
                candidates.push(candidate);
            }
            const parent = path.dirname(directory);
            if (parent === directory) break;
            directory = parent;
        }
    }

    for (const entry of (pathEnv || '').split(path.delimiter)) {
        if (entry) candidates.push(path.join(entry, SERVER_EXE_NAME));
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

module.exports = { findServer, buildOutputs, SERVER_EXE_NAME };
