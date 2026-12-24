// Locates smallgo.exe without any VS Code API, so it can be tested with plain node:
//   node -e "console.log(require('./findServer').findServer(['C:/x/tests/lsp'],'',process.env.PATH))"
const path = require('path');
const fs = require('fs');

const EXE_NAME = process.platform === 'win32' ? 'smallgo.exe' : 'smallgo';
const MAX_WALK_UP = 8;

/** bin/<config>/<tfm>/smallgo.exe under one folder. */
function buildOutputs(root) {
    const found = [];
    const bin = path.join(root, 'bin');
    if (!fs.existsSync(bin)) return found;
    let configs;
    try {
        configs = fs.readdirSync(bin);
    } catch (err) {
        return found;
    }
    // preferred order: Debug first, then Release, then whatever else is there
    configs.sort((a, b) => {
        const rank = (n) => (n.toLowerCase() === 'debug' ? 0 : n.toLowerCase() === 'release' ? 1 : 2);
        return rank(a) - rank(b) || a.localeCompare(b);
    });
    for (const config of configs) {
        const configDir = path.join(bin, config);
        try {
            if (!fs.statSync(configDir).isDirectory()) continue;
            for (const tfm of fs.readdirSync(configDir)) {
                found.push(path.join(configDir, tfm, EXE_NAME));
            }
        } catch (err) {
            // unreadable folder: ignore it
        }
    }
    return found;
}

/**
 * Search order: the configured path, then build output in each root and its parents, then PATH.
 * @param {string[]} roots folders to start the walk from (workspace root, document folder)
 * @param {string} configured value of the "smallgo.path" setting
 * @param {string} pathEnv the PATH environment variable
 */
function findServer(roots, configured, pathEnv) {
    const candidates = [];
    if (configured) candidates.push(configured);

    for (const root of roots || []) {
        if (!root) continue;
        let directory = path.resolve(root);
        for (let depth = 0; depth < MAX_WALK_UP; depth++) {
            for (const candidate of buildOutputs(directory)) candidates.push(candidate);
            const parent = path.dirname(directory);
            if (parent === directory) break;
            directory = parent;
        }
    }

    for (const entry of (pathEnv || '').split(path.delimiter)) {
        if (entry) candidates.push(path.join(entry, EXE_NAME));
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

module.exports = { findServer, buildOutputs, EXE_NAME };
