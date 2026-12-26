using System.Text;

namespace Knot.Semantics;

/// <summary>
/// Renders the symbol table and the name occurrences. Used by <c>knot symbols</c> and by the
/// test suite: it is the editor-facing view of the program without any LSP machinery.
/// </summary>
public static class SymbolPrinter {
    public static string Print(CheckResult result, bool includeOccurrences = true) {
        var sb = new StringBuilder();

        sb.AppendLine("symbols:");
        foreach (var symbol in result.Symbols) {
            string owner = symbol.Owner != null ? $" in {symbol.Owner.Name}" : "";
            string visibility = symbol.IsPublic ? " public" : "";
            // a type parameter has no type of its own - it *is* one
            string type = symbol.Kind == SymbolKind.TypeParameter ? "type parameter" : symbol.Type.Display;
            sb.AppendLine($"  {symbol.Kind} {symbol.Name} : {type}{owner}{visibility} @ {symbol.Declaration} ({symbol.References.Count} refs)");
        }

        if (!includeOccurrences) return sb.ToString();

        sb.AppendLine("names:");
        foreach (var occurrence in result.Names) {
            string kind = occurrence.IsDeclaration ? "decl" : "use ";
            string target = occurrence.Symbol == null ? "-" : $"{occurrence.Symbol.Kind} {occurrence.Symbol.Name}";
            sb.AppendLine($"  {occurrence.Position} {kind} {occurrence.Name} -> {target}");
        }
        return sb.ToString();
    }
}
