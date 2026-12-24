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

    /// <summary>Extra context shown under the message, e.g. the instantiation being checked.</summary>
    public string? Context { get; }

    public Diagnostic(Severity severity, SourcePos pos, string message, string? context = null) {
        Severity = severity;
        Pos = pos;
        Message = message;
        Context = context;
    }

    public override string ToString() =>
        Context == null
            ? $"{Pos}: {(Severity == Severity.Error ? "error" : "warning")}: {Message}"
            : $"{Pos}: {(Severity == Severity.Error ? "error" : "warning")}: {Message}{Environment.NewLine}  in {Context}";
}

public sealed class DiagnosticBag {
    private readonly List<Diagnostic> _items = new();
    private readonly List<string> _contexts = new();

    public IReadOnlyList<Diagnostic> Items => _items;

    /// <summary>Context attached to diagnostics reported while it is on the stack.</summary>
    public void PushContext(string context) => _contexts.Add(context);

    public void PopContext() {
        if (_contexts.Count > 0) _contexts.RemoveAt(_contexts.Count - 1);
    }

    private string? CurrentContext => _contexts.Count == 0 ? null : string.Join(" / ", _contexts);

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
        _items.Add(new Diagnostic(Severity.Error, pos, message, CurrentContext));

    public void Warning(SourcePos pos, string message) =>
        _items.Add(new Diagnostic(Severity.Warning, pos, message, CurrentContext));

    /// <summary>Diagnostics ordered by position (file, line, column), then insertion order.</summary>
    public List<Diagnostic> Sorted() {
        var sorted = new List<Diagnostic>(_items);
        sorted.Sort((a, b) => {
            int byFile = string.CompareOrdinal(a.Pos.File, b.Pos.File);
            if (byFile != 0) return byFile;
            if (a.Pos.Line != b.Pos.Line) return a.Pos.Line.CompareTo(b.Pos.Line);
            return a.Pos.Column.CompareTo(b.Pos.Column);
        });
        return sorted;
    }

    public void ReportAll(TextWriter writer) {
        foreach (var d in Sorted()) writer.WriteLine(d.ToString());
    }
}
