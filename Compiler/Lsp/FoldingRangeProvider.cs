using System.Text.Json.Nodes;

namespace SmallGo.Lsp;

/// <summary>
/// Folding ranges for one document. Deliberately text-based, not AST-based: it works on the text
/// the editor has right now — so folding still works while the file does not parse — and a brace
/// pair is exactly what a reader thinks of as a foldable block in SmallGo.
/// Strings and comments are skipped, so a brace inside a literal is not a block.
/// </summary>
public static class FoldingRangeProvider {
    public static JsonArray Build(string source) {
        var ranges = new List<(int Start, int End, string? Kind)>();
        var open = new Stack<int>();          // line of each unseen '{'
        int line = 0;                         // 0-based, like the protocol
        int i = 0;

        while (i < source.Length) {
            char c = source[i];

            if (c == '\n') { line++; i++; continue; }

            // line comment: the rest of the line folds nothing
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '/') {
                while (i < source.Length && source[i] != '\n') i++;
                continue;
            }

            // block comment: its own fold when it spans lines
            if (c == '/' && i + 1 < source.Length && source[i + 1] == '*') {
                int startLine = line;
                i += 2;
                while (i < source.Length && !(source[i] == '*' && i + 1 < source.Length && source[i + 1] == '/')) {
                    if (source[i] == '\n') line++;
                    i++;
                }
                i = Math.Min(source.Length, i + 2);
                if (line > startLine) ranges.Add((startLine, line, "comment"));
                continue;
            }

            // string literal: "…" with escapes, `…` raw
            if (c == '"' || c == '`') {
                char quote = c;
                i++;
                while (i < source.Length && source[i] != quote) {
                    if (quote == '"' && source[i] == '\\' && i + 1 < source.Length) { i += 2; continue; }
                    if (source[i] == '\n') line++;
                    i++;
                }
                i++;                          // closing quote
                continue;
            }

            if (c == '{') {
                open.Push(line);
                i++;
                continue;
            }

            if (c == '}') {
                if (open.Count > 0) {
                    int startLine = open.Pop();
                    if (line > startLine) ranges.Add((startLine, line, "region"));
                }
                i++;
                continue;
            }

            i++;
        }

        // an unclosed '{' still gives a useful fold: to the end of the document
        while (open.Count > 0) {
            int startLine = open.Pop();
            if (line > startLine) ranges.Add((startLine, line, "region"));
        }

        ranges.Sort((a, b) => a.Start != b.Start ? a.Start.CompareTo(b.Start) : b.End.CompareTo(a.End));

        var result = new JsonArray();
        foreach (var (start, end, kind) in ranges) {
            var range = new JsonObject {
                ["startLine"] = start,
                ["endLine"] = end,
            };
            if (kind != null) range["kind"] = kind;
            result.Add(range);
        }
        return result;
    }
}
