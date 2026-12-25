using System.Security.Cryptography;
using System.Text;
using Knot.Diagnostics;
using Knot.Syntax;

namespace Knot.Modules;

/// <summary>
/// Keeps the parse tree of files whose text did not change. A language server recompiles the whole
/// program on every keystroke, but only one file actually changed — lexing and parsing the other
/// ones again is pure waste.
///
/// Reusing a <see cref="ParsedFile"/> is safe because nothing ever mutates it: comptime expansion
/// runs on a clone (<see cref="AstCloner.File"/>), so what is cached here stays pristine.
/// </summary>
public sealed class ParseCache {
    private sealed class Entry {
        public string Hash = "";
        public ParsedFile? Parsed;
        public long LastUsed;
    }

    private const int MaxEntries = 512;

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private long _clock;

    /// <summary>Parse results actually produced (cache misses), for tests and diagnostics.</summary>
    public int ParseCount { get; private set; }

    /// <summary>Parse results served from the cache.</summary>
    public int HitCount { get; private set; }

    /// <summary>
    /// Parses a file, or returns the tree of a previous parse when the text is unchanged. The text
    /// hash is computed either way — it is far cheaper than lexing, let alone parsing.
    /// </summary>
    public ParsedFile? Parse(string path, string text, DiagnosticBag diagnostics) {
        string key = Normalize(path);
        string hash = Hash(text);

        if (_entries.TryGetValue(key, out var entry) && entry.Hash == hash) {
            entry.LastUsed = ++_clock;
            HitCount++;
            return entry.Parsed;
        }

        var parsed = Parser.Parse(path, text, diagnostics);
        ParseCount++;
        Store(key, hash, parsed);
        return parsed;
    }

    private void Store(string key, string hash, ParsedFile? parsed) {
        _entries[key] = new Entry { Hash = hash, Parsed = parsed, LastUsed = ++_clock };
        if (_entries.Count <= MaxEntries) return;

        // evict the least recently used quarter: simple, and a build never needs them again
        var stale = _entries.OrderBy(kv => kv.Value.LastUsed).Take(_entries.Count / 4).Select(kv => kv.Key).ToList();
        foreach (var old in stale) _entries.Remove(old);
    }

    /// <summary>Drops buffered entries of files that are no longer part of any program.</summary>
    public void KeepOnly(IEnumerable<string> paths) {
        var keep = new HashSet<string>(paths.Select(Normalize), StringComparer.OrdinalIgnoreCase);
        foreach (var key in _entries.Keys.Where(key => !keep.Contains(key)).ToList()) _entries.Remove(key);
    }

    public void Clear() => _entries.Clear();

    private static string Normalize(string path) {
        try {
            return Path.GetFullPath(path);
        } catch (Exception) {
            return path;
        }
    }

    private static string Hash(string text) {
        byte[] bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return Convert.ToHexString(bytes);
    }
}
