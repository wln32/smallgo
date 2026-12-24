using SmallGo.Diagnostics;

namespace SmallGo.Lsp;

/// <summary>
/// Maps between LSP positions (0-based line and UTF-16 character) and our <see cref="SourcePos"/>
/// (1-based line and column). Both count columns in UTF-16 code units, so no re-encoding is
/// needed — only the 0/1 base difference.
/// </summary>
public sealed class LineIndex {
    private readonly int[] _lineStarts;
    private readonly int _length;

    public LineIndex(string text) {
        var starts = new List<int> { 0 };
        for (int i = 0; i < text.Length; i++) {
            if (text[i] == '\n') starts.Add(i + 1);
        }
        _lineStarts = starts.ToArray();
        _length = text.Length;
    }

    public int LineCount => _lineStarts.Length;

    /// <summary>Character offset of a 0-based (line, character) position, clamped to the text.</summary>
    public int OffsetOf(int line, int character) {
        if (line < 0) return 0;
        if (line >= _lineStarts.Length) return _length;
        int offset = _lineStarts[line] + Math.Max(character, 0);
        return Math.Min(offset, _length);
    }

    /// <summary>LSP position → our position (1-based line/column plus the absolute offset).</summary>
    public SourcePos ToSourcePos(string file, int line, int character) {
        int offset = OffsetOf(line, character);
        int clampedLine = Math.Max(0, Math.Min(line, _lineStarts.Length - 1));
        int clampedCharacter = Math.Max(0, offset - _lineStarts[clampedLine]);
        return new SourcePos(file, clampedLine + 1, clampedCharacter + 1, offset);
    }
}
