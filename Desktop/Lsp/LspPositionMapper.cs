using System;
using System.Collections.Generic;

namespace HIDE.Lsp
{
    /// <summary>
    /// Converts between the editor's flat character offsets and LSP line/character
    /// positions.
    ///
    /// Both sides already agree on the unit — the native editor indexes text in
    /// UTF-16 code units (wchar_t) and LSP counts characters the same way — so no
    /// encoding conversion is needed, only line arithmetic.
    ///
    /// The native editor exposes GetLineStartOffset, GetLineIndexFromOffset and
    /// GetLineLength, which is enough on its own. Those are P/Invoke calls per use
    /// though, and applying a multi-edit format or rename needs thousands of
    /// conversions, so this type can also work from a text snapshot.
    /// </summary>
    public sealed class LspPositionMapper
    {
        // Offset of the first character of each line, ascending.
        private readonly List<int> _lineStarts;
        private readonly string    _text;

        public LspPositionMapper(string text)
        {
            _text       = text ?? "";
            _lineStarts = BuildLineStarts(_text);
        }

        public int LineCount => _lineStarts.Count;

        /// Line starts for text using any mix of CRLF, LF and CR endings, which is
        /// what a file opened from disk can legitimately contain.
        private static List<int> BuildLineStarts(string text)
        {
            var starts = new List<int> { 0 };
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r')
                {
                    // Treat CRLF as one break, not two.
                    if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                    starts.Add(i + 1);
                }
                else if (c == '\n')
                {
                    starts.Add(i + 1);
                }
            }
            return starts;
        }

        /// <summary>Flat offset to an LSP position, clamped into the document.</summary>
        public LspPosition ToPosition(int offset)
        {
            if (offset <= 0) return new LspPosition(0, 0);
            if (offset > _text.Length) offset = _text.Length;

            // Largest line start that is <= offset.
            int low = 0, high = _lineStarts.Count - 1, line = 0;
            while (low <= high)
            {
                int mid = (low + high) / 2;
                if (_lineStarts[mid] <= offset) { line = mid; low = mid + 1; }
                else high = mid - 1;
            }
            return new LspPosition(line, offset - _lineStarts[line]);
        }

        /// <summary>
        /// LSP position to a flat offset, clamped into the document.  A character
        /// index past the end of its line clamps to the line end rather than running
        /// into the next line, which is what servers mean by an end-of-line position.
        /// </summary>
        public int ToOffset(LspPosition position)
        {
            if (position.Line <= 0 && position.Character <= 0) return 0;
            if (position.Line >= _lineStarts.Count) return _text.Length;

            int start = _lineStarts[position.Line];
            int end   = position.Line + 1 < _lineStarts.Count
                ? LineEndBefore(_lineStarts[position.Line + 1])
                : _text.Length;

            int offset = start + Math.Max(0, position.Character);
            return Math.Min(offset, end);
        }

        /// Walk back over the line break that precedes the next line's start.
        private int LineEndBefore(int nextLineStart)
        {
            int end = nextLineStart;
            if (end > 0 && end <= _text.Length && _text[end - 1] == '\n') end--;
            if (end > 0 && _text[end - 1] == '\r') end--;
            return end;
        }

        /// <summary>Start and length of an LSP range as a flat span.</summary>
        public (int Start, int Length) ToSpan(LspRange range)
        {
            int start = ToOffset(range.Start);
            int end   = ToOffset(range.End);
            if (end < start) (start, end) = (end, start);
            return (start, end - start);
        }

        /// <summary>
        /// Apply LSP text edits to <paramref name="text"/> and return the result.
        ///
        /// Edits arrive in no guaranteed order and their ranges are all expressed
        /// against the original document, so they are applied back to front: editing
        /// from the end means no earlier range shifts underneath a later one.
        /// </summary>
        public static string ApplyEdits(string text, IEnumerable<LspTextEdit> edits)
        {
            if (string.IsNullOrEmpty(text) || edits == null) return text ?? "";

            var mapper = new LspPositionMapper(text);

            // Resolve to flat spans first: once the text starts changing, line
            // arithmetic against the original mapper would be wrong.
            var spans = new List<(int Start, int Length, string NewText)>();
            foreach (var edit in edits)
            {
                if (edit == null) continue;

                // A range that merely *ends* past the document is normal — that is
                // how a formatter says "to the end". A range that *starts* past it is
                // a protocol violation, and clamping such an edit would silently
                // append the server's text instead of rejecting it.
                if (edit.Range.Start.Line >= mapper.LineCount) continue;

                var (start, length) = mapper.ToSpan(edit.Range);
                spans.Add((start, length, edit.NewText ?? ""));
            }
            if (spans.Count == 0) return text;

            // Descending by start, and for equal starts the later-ending edit first,
            // so overlapping edits stay in a consistent order.
            spans.Sort((a, b) =>
            {
                int byStart = b.Start.CompareTo(a.Start);
                return byStart != 0 ? byStart : b.Length.CompareTo(a.Length);
            });

            var builder = new System.Text.StringBuilder(text);
            int lastStart = int.MaxValue;
            foreach (var (start, length, newText) in spans)
            {
                // Skip an edit overlapping one already applied; servers should not
                // send those, and applying both would corrupt the buffer.
                if (start + length > lastStart) continue;
                if (start < 0 || start + length > builder.Length) continue;

                builder.Remove(start, length);
                builder.Insert(start, newText);
                lastStart = start;
            }
            return builder.ToString();
        }
    }
}
