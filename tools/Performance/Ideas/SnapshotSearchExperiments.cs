using System.Buffers;
using System.Diagnostics;
using AvaloniaEdit.Document;
using RustText.Demo.Editor;

internal static class SnapshotSearchExperiments
{
    internal static void Run()
    {
        var random = new Random(155); var checks = 0;
        foreach (var block in new[] { 8, 16, 31, 32768 })
        for (var trial = 0; trial < 250; trial++)
        {
            const string alphabet = "abaя🙂\r\n";
            var text = string.Concat(Enumerable.Range(0, random.Next(1, 250)).Select(_ => alphabet[random.Next(alphabet.Length)]));
            var start = random.Next(text.Length);
            var query = text.Substring(start, random.Next(1, Math.Min(40, text.Length - start) + 1));
            var options = new SearchOptions(query, false, true, false);
            var matcher = new TextMatcher(options);
            var session = new SearchSnapshot(new TextDocument(text).CreateSnapshot(), options, block, indexLimit: 16);
            Require(session.Checksum() == StringChecksum(text, matcher), "full snapshot search");
            foreach (var offset in new[] { -1, 0, start, text.Length / 2, text.Length, text.Length + 1 })
            foreach (var backward in new[] { false, true })
            {
                Require(session.Next(offset, backward) == TextOperations.FindNext(text, matcher, offset, backward), "F3/Shift+F3");
                Require(new SearchSnapshot(new TextDocument(text).CreateSnapshot(), options, block, 16).Next(offset, backward)
                    == TextOperations.FindNext(text, matcher, offset, backward), "cold F3/Shift+F3");
            }
            Require(session.Materializations == 0, "literal materialized source");
            checks++;
        }
        foreach (var length in new[] { 15, 16, 17, 31, 32, 33, 32767, 32768, 32769, 70000 })
        {
            var query = new string('x', length); var text = "🙂" + query + "a" + query + "я";
            var options = new SearchOptions(query, false, true, false);
            var session = new SearchSnapshot(new TextDocument(text).CreateSnapshot(), options, 16, 16);
            Require(session.Checksum() == StringChecksum(text, new(options)), "long pattern");
            foreach (var backward in new[] { false, true })
                Require(session.Next(text.Length / 2, backward) == TextOperations.FindNext(text, new(options), text.Length / 2, backward), "long pattern navigation");
            checks++;
        }
        foreach (var options in new[] { new SearchOptions("я", false, false, false), new("word", false, true, true),
            new("(?<=a)b", true, true, false), new("(a)\\1", true, true, false), new("^|$", true, true, false), new("a.*\\n.*b", true, true, false) })
        {
            const string text = "Я я word words aa ab\na\nb🙂";
            var session = new SearchSnapshot(new TextDocument(text).CreateSnapshot(), options, 8, 16);
            foreach (var offset in new[] { 0, 1, 5, 20, text.Length })
            foreach (var backward in new[] { false, true })
                Require(session.Next(offset, backward) == TextOperations.FindNext(text, new(options), offset, backward), "regex/word/case fallback");
            Require(session.Materializations == 1, "fallback string cache"); checks++;
        }
        var changed = new TextDocument("before needle");
        var immutable = new SearchSnapshot(changed.CreateSnapshot(), new("needle", false, true, false));
        changed.Text = "after";
        Require(immutable.Next(0, false) == new TextMatch(7, 6), "snapshot changed with document");
        using (var canceled = new CancellationTokenSource())
        {
            canceled.Cancel();
            try { immutable.Checksum(canceled.Token); throw new InvalidOperationException("cancel ignored"); }
            catch (OperationCanceledException) { }
        }
        using (var interrupted = new CancellationTokenSource())
        {
            var cancelOnce = true;
            const string text = "aba aba aba";
            var options = new SearchOptions("aba", false, true, false);
            var retry = new SearchSnapshot(new TextDocument(text).CreateSnapshot(), options, afterBlock: () =>
            {
                if (!cancelOnce) return; cancelOnce = false; interrupted.Cancel();
            });
            try { retry.Checksum(interrupted.Token); throw new InvalidOperationException("mid-read cancel ignored"); }
            catch (OperationCanceledException) { }
            Require(retry.Checksum() == StringChecksum(text, new(options)), "canceled cache leaked partial checksum");
        }
        Console.WriteLine($"verified\tsnapshot-search={checks + 3}\tlong-pattern/overlap/F3/backward/fallback/version/cancel-retry");
        foreach (var size in new[] { 1, 40 })
        {
            const string row = "a id=123 status=INFO abcdefghijklmnopqrstuvwxyz\n";
            var text = string.Concat(Enumerable.Repeat(row, size * 1024 * 1024 / row.Length)) + "KONETS";
            var document = new TextDocument(text);
            foreach (var query in new[] { "ABSENT_QUERY", "KONETS", "status=INFO" })
            {
                var options = new SearchOptions(query, false, true, false);
                var matcher = new TextMatcher(options);
                Measure($"snapshot-full-{size}-{query}", () => StringChecksum(document.Text, matcher),
                    () => new SearchSnapshot(document.CreateSnapshot(), options).Checksum(),
                    () => document.Replace(0, 1, document.GetCharAt(0) == 'a' ? "b" : "a"));
                Measure($"snapshot-first-{size}-{query}", () => TextOperations.FindNext(document.Text, matcher, 0, false)?.Index ?? -1,
                    () => new SearchSnapshot(document.CreateSnapshot(), options).Next(0, false)?.Index ?? -1,
                    () => document.Replace(0, 1, document.GetCharAt(0) == 'a' ? "b" : "a"));
                var stable = document.Text;
                var snapshot = new SearchSnapshot(document.CreateSnapshot(), options);
                snapshot.Checksum();
                foreach (var backward in new[] { false, true })
                    Measure($"snapshot-nav100-{size}-{query}-{backward}", () => Navigate((o, b) => TextOperations.FindNext(stable, matcher, o, b), backward),
                        () => Navigate(snapshot.Next, backward));
            }
        }
    }
    private static long Navigate(Func<int, bool, TextMatch?> next, bool backward)
    {
        var offset = 0; long checksum = 0;
        for (var i = 0; i < 100; i++)
        {
            var match = next(offset, backward);
            checksum += match?.Index ?? -1;
            if (match is { } found) offset = backward ? found.Index : found.Index + found.Length;
        }
        return checksum;
    }
    private static long StringChecksum(string text, TextMatcher matcher)
    { long checksum = 0; foreach (var match in matcher.Enumerate(text)) checksum += match.Index + 1; return checksum; }
    private static void Measure(string name, Func<long> baseline, Func<long> candidate, Action? prepare = null)
    {
        prepare?.Invoke(); var expected = baseline(); prepare?.Invoke(); Require(candidate() == expected, name);
        for (var pair = 1; pair <= 6; pair++)
        {
            if (pair % 2 == 1) { Sample(false, 1); Sample(true, 2); } else { Sample(true, 1); Sample(false, 2); }
            void Sample(bool useCandidate, int order)
            {
                prepare?.Invoke(); GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var allocated = GC.GetAllocatedBytesForCurrentThread(); var start = Stopwatch.GetTimestamp();
                var value = (useCandidate ? candidate : baseline)();
                var ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                Require(value == expected, name + " checksum");
                Console.WriteLine(FormattableString.Invariant($"search-result\t{name}\t{(useCandidate ? "candidate" : "baseline")}\t{pair}\t{order}\t{ms:F6}\t{bytes}\t{value}"));
            }
        }
    }
    private static void Require(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); }

    private sealed class SearchSnapshot(ITextSource source, SearchOptions options, int block = 32768, int indexLimit = 16384, Action? afterBlock = null)
    {
        private readonly TextMatcher _matcher = new(options);
        private string? _text;
        private int[]? _all, _nonoverlap, _checkpoints;
        private bool _built;
        private int _first = -1, _last = -1;
        private long _checksum;
        public int Materializations { get; private set; }
        private string Materialize() { if (_text is null) { _text = source.Text; Materializations++; } return _text; }
        public long Checksum(CancellationToken token = default)
        {
            token.ThrowIfCancellationRequested();
            if (_matcher.Literal is null) return StringChecksum(Materialize(), _matcher);
            Build(token); return _checksum;
        }
        public TextMatch? Next(int offset, bool backward)
        {
            if (_matcher.Literal is not { } literal) return TextOperations.FindNext(Materialize(), _matcher, offset, backward);
            if (!_built && !backward)
            {
                var start = Math.Clamp(offset, 0, source.TextLength);
                var found = Scan(start, true, default).FirstOrDefault(-1);
                if (found < 0 && start > 0) found = Scan(0, true, default).FirstOrDefault(-1);
                return found < 0 ? null : new(found, literal.Length);
            }
            if (_built && _first < 0) return null;
            if (backward && (!_built || _all is null) && !literal.AsSpan(1).Contains(literal[0]))
            {
                var start = Math.Clamp(offset, 0, source.TextLength);
                var found = Reverse(start, 0);
                if (found < 0) found = Reverse(source.TextLength, start);
                return found < 0 ? null : new(found, literal.Length);
            }
            Build(default);
            var offsets = backward ? _nonoverlap : _all;
            if (offsets is { Length: > 0 })
            {
                var target = backward ? offset : Math.Clamp(offset, 0, source.TextLength);
                var at = Array.BinarySearch(offsets, target);
                if (backward) { at = at >= 0 ? at - 1 : ~at - 1; if (at < 0) at = offsets.Length - 1; }
                else { at = at >= 0 ? at : ~at; if (at == offsets.Length) at = 0; }
                return new(offsets[at], literal.Length);
            }
            if (_first < 0) return null;
            if (!backward)
            {
                var hit = Scan(Math.Clamp(offset, 0, source.TextLength), true, default).FirstOrDefault(-1);
                return new(hit >= 0 ? hit : _first, literal.Length);
            }
            var checkpoint = Array.BinarySearch(_checkpoints!, offset);
            checkpoint = checkpoint >= 0 ? checkpoint - 1 : ~checkpoint - 1;
            var previous = -1;
            if (checkpoint >= 0)
                foreach (var hit in Scan(_checkpoints![checkpoint], false, default)) { if (hit >= offset) break; previous = hit; }
            return new(previous >= 0 ? previous : _last, literal.Length);
        }
        private void Build(CancellationToken token)
        {
            if (_built) return;
            _first = _last = -1; _checksum = 0;
            var all = new List<int>(); var nonoverlap = new List<int>(); var checkpoints = new List<int>();
            var next = 0; var lastCheckpoint = -65536; var keep = true;
            foreach (var at in Scan(0, true, token))
            {
                if (_first < 0) _first = at;
                if (keep) { all.Add(at); if (all.Count > indexLimit) { all.Clear(); nonoverlap.Clear(); keep = false; } }
                if (at < next) continue;
                if (keep) nonoverlap.Add(at);
                _last = at; _checksum += at + 1; next = at + _matcher.Literal!.Length;
                if (at - lastCheckpoint >= 65536) { checkpoints.Add(at); lastCheckpoint = at; }
            }
            _all = keep ? all.ToArray() : null; _nonoverlap = keep ? nonoverlap.ToArray() : null;
            _checkpoints = checkpoints.ToArray(); _built = true;
        }
        private int Reverse(int offset, int lower)
        {
            var literal = _matcher.Literal!;
            var end = (int)Math.Min(source.TextLength, (long)offset + literal.Length - 1);
            var capacity = Math.Max(block, checked(literal.Length * 2));
            var buffer = ArrayPool<char>.Shared.Rent(capacity);
            try
            {
                while (end - lower >= literal.Length)
                {
                    var start = Math.Max(lower, end - capacity);
                    using var reader = source.CreateReader(start, end - start);
                    var count = reader.ReadBlock(buffer, 0, end - start);
                    var found = buffer.AsSpan(0, count).LastIndexOf(literal, StringComparison.Ordinal);
                    if (found >= 0) return start + found;
                    if (start == lower) break;
                    end = start + literal.Length - 1;
                }
                return -1;
            }
            finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
        }
        private IEnumerable<int> Scan(int offset, bool overlap, CancellationToken token)
        {
            var literal = _matcher.Literal!;
            var buffer = ArrayPool<char>.Shared.Rent(Math.Max(block, checked(literal.Length * 2)));
            using var reader = source.CreateReader(offset, source.TextLength - offset);
            var carry = 0; var global = offset; var consumed = offset; var hits = 0;
            try
            {
                while (true)
                {
                    token.ThrowIfCancellationRequested();
                    var read = reader.Read(buffer, carry, buffer.Length - carry); var total = carry + read;
                    afterBlock?.Invoke(); token.ThrowIfCancellationRequested();
                    var start = Math.Max(0, consumed - global);
                    while (start <= total - literal.Length)
                    {
                        var at = buffer.AsSpan(start, total - start).IndexOf(literal, StringComparison.Ordinal);
                        if (at < 0) break;
                        at += start;
                        if ((hits++ & 255) == 0) token.ThrowIfCancellationRequested();
                        yield return global + at;
                        start = at + (overlap ? 1 : literal.Length); consumed = global + start;
                    }
                    if (read == 0) break;
                    carry = Math.Min(literal.Length - 1, total);
                    buffer.AsSpan(total - carry, carry).CopyTo(buffer);
                    global += total - carry;
                }
            }
            finally { ArrayPool<char>.Shared.Return(buffer, clearArray: true); }
        }
    }
}
