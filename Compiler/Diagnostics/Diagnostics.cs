namespace SmallGo.Diagnostics;

/// <summary>A position in a SmallGo source file. Line and Column are 1-based.</summary>
public readonly struct SourcePos {
    public readonly string File;
    public readonly int Line;
    public readonly int Column;
    public readonly int Offset;

    public SourcePos(string file, int line, int column, int offset) {
        File = file;
        Line = line;
        Column = column;
        Offset = offset;
    }

    public static SourcePos None => new SourcePos("<none>", 0, 0, 0);

    public override string ToString() => Line > 0 ? $"{File}:{Line}:{Column}" : File;
}

public enum Severity {
    Error,
    Warning,
}

public sealed class Diagnostic {
    public Severity Severity { get; }
    public SourcePos Pos { get; }
    public string Message { get; }

    public Diagnostic(Severity severity, SourcePos pos, string message) {
        Severity = severity;
        Pos = pos;
        Message = message;
    }

    public override string ToString() =>
        $"{Pos}: {(Severity == Severity.Error ? "error" : "warning")}: {Message}";
}

public sealed class DiagnosticBag {
    private readonly List<Diagnostic> _items = new();

    public IReadOnlyList<Diagnostic> Items => _items;

    public bool HasErrors {
        get {
            foreach (var d in _items) {
                if (d.Severity == Severity.Error) return true;
            }
            return false;
        }
    }

    public int ErrorCount {
        get {
            int n = 0;
            foreach (var d in _items) {
                if (d.Severity == Severity.Error) n++;
            }
            return n;
        }
    }

    public void Error(SourcePos pos, string message) =>
        _items.Add(new Diagnostic(Severity.Error, pos, message));

    public void Warning(SourcePos pos, string message) =>
        _items.Add(new Diagnostic(Severity.Warning, pos, message));

    public void ReportAll(TextWriter writer) {
        foreach (var d in _items) writer.WriteLine(d.ToString());
    }
}
