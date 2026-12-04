using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.TextFormatting;
using Avalonia.Platform;
using AvaloniaEdit;

// Component and real-AvaloniaEdit experiments. Instrumentation is scratch-only.
internal static class ShapingWrapExperiments
{
    private static readonly Typeface Typeface = new("Consolas");
    private static readonly GenericTextRunProperties DefaultRun = new(Typeface, 14, foregroundBrush: Brushes.Black);
    private static readonly GenericTextParagraphProperties DefaultParagraph = new(DefaultRun, textWrapping: TextWrapping.Wrap);

    internal static void Run()
    {
        var counter = new CountingShaper();
        Console.WriteLine($"shaping-instrumentation\tenabled={counter.Enabled}\tfont=Consolas\tsize=14\tdpi=96\tbackend=Skia-Headless");
            Verify(counter);
            VerifyIncremental(counter);
            if (Environment.GetEnvironmentVariable("RUSTTEXT_SHAPING_VERIFY_ONLY") == "1") return;
            var smoke = Environment.GetEnvironmentVariable("RUSTTEXT_SHAPING_SMOKE") == "1";
            foreach (var count in new[] { 2000, 6000 })
            {
                var text = "[" + string.Join(',', Enumerable.Repeat("\"match value\"", count)) + "]";
                Pair(counter, $"json-{count}", text);
                EditorBaseline(counter, $"json-{count}", text);
            }
            foreach (var size in smoke ? new[] { 1 } : new[] { 1, 8 })
            {
                const string row = "alpha beta gamma delta epsilon 1234567890 ";
                var text = string.Concat(Enumerable.Repeat(row, size * 1024 * 1024 / row.Length));
                Pair(counter, $"single-{size}MiB", text);
                EditorBaseline(counter, $"single-{size}MiB", text);
                if (size == 1)
                    EditorBaseline(counter, "multiline-1MiB", string.Join('\n', Enumerable.Repeat(row, size * 1024 * 1024 / row.Length)));
            }
    }

    private static void Verify(CountingShaper counter)
    {
        string[] inputs =
        [
            "office affinity ffi fi AV To WAVE " + new string('x', 250),
            "Кириллица\t汉字中文\t🙂🚀 e\u0301 a\u0308 👨‍👩‍👧‍👦 " + new string('a', 250),
            "abc مرحبا بالعالم שלום 123 def " + new string('x', 250),
            "abc\u202E0123456789 abcdefghijklmnopqrstuvwxyz\u202C end " + new string('x', 250),
            "line one\r\nline two\t🙂\nlast\r",
            "a\tb\tcccccc\td " + new string('x', 250)
        ];
        var checks = 0;
        foreach (var text in inputs)
        {
            var source = new Source(text, DefaultRun);
            using var cache = new TextRunCache();
            using (var initial = Format(source, 180, DefaultParagraph, cache)) { }
            foreach (var width in new[] { 180d, 240d, 110d, 180d })
            {
                using var expected = Format(source, width, DefaultParagraph);
                using var actual = Format(source, width, DefaultParagraph, cache);
                Require(Equivalent(expected, actual), "cache wrap/hit testing");
                Require(PaintHash(expected) == PaintHash(actual), "cache rendered pixels");
                checks++;
            }
            var changed = text.Insert(Math.Min(10, text.Length), "🙂Q");
            source.Text = changed;
            cache.InvalidateFrom(0);
            using (var expected = Format(source, 180, DefaultParagraph))
            using (var actual = Format(source, 180, DefaultParagraph, cache))
            {
                Require(Equivalent(expected, actual) && PaintHash(expected) == PaintHash(actual), "correct paragraph invalidation"); checks++;
            }
            var zoomedRun = new GenericTextRunProperties(Typeface, 18, foregroundBrush: Brushes.Blue);
            var zoomedParagraph = new GenericTextParagraphProperties(zoomedRun, textWrapping: TextWrapping.Wrap);
            source.Run = zoomedRun; cache.Invalidate();
            using (var expected = Format(source, 180, zoomedParagraph))
            using (var actual = Format(source, 180, zoomedParagraph, cache))
            {
                Require(Equivalent(expected, actual) && PaintHash(expected) == PaintHash(actual), "font/palette invalidation"); checks++;
            }
        }
        var negativeSource = new Source(new string('a', 400), DefaultRun);
        using (var cache = new TextRunCache())
        {
            using (var initial = Format(negativeSource, 180, DefaultParagraph, cache)) { }
            negativeSource.Text = negativeSource.Text.Insert(20, "W");
            cache.InvalidateFrom(20);
            using var expected = Format(negativeSource, 180, DefaultParagraph);
            counter.Reset();
            using var stale = Format(negativeSource, 180, DefaultParagraph, cache);
            var staleMismatch = !Equivalent(expected, stale) || PaintHash(expected) != PaintHash(stale);
            Require(staleMismatch, "offset-in-paragraph negative control did not reproduce");
            Console.WriteLine($"negative\tInvalidateFrom-edit-offset\tmismatch={staleMismatch}\tshaperCalls={counter.Calls}");
        }
        // A wrapping line break owns old shaped suffix data. Reusing it after editing is invalid.
        var oldSource = new Source(new string('a', 500), DefaultRun);
        using (var first = TextFormatter.Current.FormatLine(oldSource, 0, 180, DefaultParagraph)!)
        {
            var offset = first.Length;
            var changed = oldSource.Text.Insert(offset + 4, "Q");
            var newSource = new Source(changed, DefaultRun);
            using var expected = Format(newSource, 180, DefaultParagraph);
            using var naive = Format(newSource, 180, DefaultParagraph, start: offset, previous: first.TextLineBreak);
            var expectedSuffix = expected.Lines.Skip(1).ToArray();
            var same = Equivalent(expectedSuffix, naive.Lines) && PaintHash(expectedSuffix) == PaintHash(naive);
            Require(!same, "old TextLineBreak negative control did not reproduce");
            Console.WriteLine("negative\told-wrapping-break-after-edit\tmismatch=True");
        }
        var lifetime = MakeLifetimeProbe();
        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
        Require(!lifetime.Cache.IsAlive && !lifetime.Source.IsAlive, "cache/source owner retained after dispose");
        Console.WriteLine($"verified\tshaping-layout={checks}\tUnicode/bidi/tab/ligature/pixels/hit-testing/invalidation\towner-collected=True");
    }

    // Deliberately narrow prototype: offsets only, one ASCII paragraph, unchanged font/width.
    // It never feeds a stale TextLineBreak into the formatter. Fresh shaping can still scan
    // the whole suffix even if only a few wrap boundaries need recomputation.
    private static void VerifyIncremental(CountingShaper counter)
    {
        const string row = "alpha beta gamma delta epsilon 1234567890 ";
        var text = string.Concat(Enumerable.Repeat(row, 2000));
        using var oldLayout = Format(new Source(text, DefaultRun), 512, DefaultParagraph);
        var oldEnds = Ends(oldLayout);
        foreach (var fraction in new[] { 0.05, 0.5, 0.95 })
        {
            var edit = (int)(text.Length * fraction);
            var changed = text.Insert(edit, "Q");
            using var expected = Format(new Source(changed, DefaultRun), 512, DefaultParagraph);
            counter.Reset();
            var candidate = IncrementalEnds(changed, oldEnds, edit, 1, 512);
            Require(Ends(expected).SequenceEqual(candidate.Ends), "incremental ASCII boundaries");
            Console.WriteLine(FormattableString.Invariant($"incremental-prototype\tposition={fraction}\toldLines={oldEnds.Length}\treformatted={candidate.Formatted}\tcleanupLines={candidate.CleanupLines}\tshaperCalls={counter.Calls}\tshapedUtf16={counter.Characters}\tboundaryMatch=True"));
        }
        foreach (var changed in new[] { "abc\tdef", "abc שלום", "abc e\u0301", "abc🙂", "abc\nxyz" })
            Require(!EligibleIncremental(changed), "complex incremental input must fall back");
        Console.WriteLine("verified\tincremental-ascii-offsets=3\tcomplex-context-fallback=5\tfull-editor-integration=False");
    }

    private static bool EligibleIncremental(string text) => text.All(c => c is >= ' ' and <= '~');
    private static int[] Ends(Layout layout)
    {
        var total = 0;
        return layout.Lines.Select(line => total += line.Length).ToArray();
    }
    private static (int[] Ends, int Formatted, int CleanupLines) IncrementalEnds(string text, int[] oldEnds, int edit, int delta, double width)
    {
        if (!EligibleIncremental(text)) throw new ArgumentException("ASCII single-paragraph prototype only");
        var changedLine = Array.FindIndex(oldEnds, end => end > edit);
        var restartLine = Math.Max(0, changedLine - 1);
        var offset = restartLine == 0 ? 0 : oldEnds[restartLine - 1];
        var result = oldEnds.Take(restartLine).ToList();
        var source = new Source(text, DefaultRun); TextLineBreak? previous = null;
        var formatted = 0; var previousMatch = -2; var stable = 0;
        var lines = new List<TextLine>();
        try
        {
            while (offset < text.Length)
            {
                var line = TextFormatter.Current.FormatLine(source, offset, width, DefaultParagraph, previous)!;
                lines.Add(line); formatted++; offset += line.Length; previous = line.TextLineBreak;
                result.Add(offset);
                var match = offset > edit + delta ? Array.BinarySearch(oldEnds, offset - delta) : -1;
                stable = match >= 0 ? (match == previousMatch + 1 ? stable + 1 : 1) : 0;
                previousMatch = match;
                if (stable < 2) continue;
                result.AddRange(oldEnds.Skip(match + 1).Select(end => end + delta));
                break;
            }
            // WrappingTextLineBreak owns its remaining shaped runs but has no public
            // Dispose/Acquire API. Consume and dispose the unused suffix in this probe.
            // Thus this demonstrates stable offsets, not an early-exit speedup.
            var cleanup = 0;
            while (offset < text.Length)
            {
                using var line = TextFormatter.Current.FormatLine(source, offset, width, DefaultParagraph, previous)!;
                offset += line.Length; previous = line.TextLineBreak; cleanup++;
            }
            return (result.ToArray(), formatted, cleanup);
        }
        finally { foreach (var line in lines) line.Dispose(); }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static (WeakReference Cache, WeakReference Source) MakeLifetimeProbe()
    {
        var text = new string('z', 8000);
        var source = new Source(text, DefaultRun);
        var cache = new TextRunCache();
        using (var result = Format(source, 180, DefaultParagraph, cache)) { }
        var references = (new WeakReference(cache), new WeakReference(text));
        cache.Dispose();
        return references;
    }

    private static void Pair(CountingShaper counter, string name, string text)
    {
        Console.WriteLine($"fixture\t{name}\tutf16={text.Length}\tsha256={Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))}");
        var source = new Source(text, DefaultRun);
        using var cache = new TextRunCache();
        using (var warm = Format(source, 512, DefaultParagraph, cache)) { }
        using (var warm = Format(source, 512, DefaultParagraph)) { }
        for (var pair = 1; pair <= 6; pair++)
        {
            var width = pair % 2 == 0 ? 544d : 512d;
            Layout? baseline = null, candidate = null;
            try
            {
                if (pair % 2 == 1) { baseline = Sample(false, 1); candidate = Sample(true, 2); }
                else { candidate = Sample(true, 1); baseline = Sample(false, 2); }
                Require(Equivalent(baseline, candidate), name + " timed layout equivalence");
            }
            finally { baseline?.Dispose(); candidate?.Dispose(); }
            Layout Sample(bool useCache, int order)
            {
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); counter.Reset(); source.Reads = 0;
                var allocated = GC.GetAllocatedBytesForCurrentThread(); var clock = Stopwatch.GetTimestamp();
                var layout = Format(source, width, DefaultParagraph, useCache ? cache : null);
                var ms = Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
                var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                Console.WriteLine(FormattableString.Invariant($"shaping-result\t{name}\t{(useCache ? "cache" : "baseline")}\t{pair}\t{order}\t{width}\t{ms:F6}\t{bytes}\t{counter.Calls}\t{counter.Characters}\t{source.Reads}\t{layout.Lines.Count}"));
                return layout;
            }
        }
    }

    private static void EditorBaseline(CountingShaper counter, string name, string text)
    {
        var editor = new TextEditor { FontFamily = new FontFamily("Consolas"), FontSize = 14, WordWrap = true, Text = text };
        var window = new Window { Width = 600, Height = 400, Content = editor };
        var view = editor.TextArea.TextView; var changes = 0;
        view.VisualLinesChanged += (_, _) => changes++;
        try
        {
            Sample("first-layout", () => window.Show());
            var first = view.VisualLines.FirstOrDefault();
            // TextEditor.ScrollToVerticalOffset is a no-op in AvaloniaEdit 12.0.
            Sample("scroll-within", () => ((IScrollable)view).Offset = new Vector(0, 120));
            Require(Math.Abs(view.ScrollOffset.Y - 120) < 0.001, "actual scroll offset");
            var reused = first is not null && ReferenceEquals(first, view.VisualLines.FirstOrDefault());
            Sample("return", () => ((IScrollable)view).Offset = new Vector(0, 0));
            Require(view.ScrollOffset.Y == 0, "actual return offset");
            Sample("resize", () => window.Width = 640);
            var changedText = text.Insert(Math.Min(20, text.Length), "Q");
            Sample("local-edit", () => editor.Document.Insert(Math.Min(20, editor.Document.TextLength), "Q"));
            Require(editor.Text == changedText, "editor local edit contents");
            Sample("undo", () => editor.Undo()); Require(editor.Text == text, "editor undo contents");
            Sample("redo", () => editor.Redo()); Require(editor.Text == changedText, "editor redo contents");
            Sample("font-size", () => editor.FontSize = 16);
            Console.WriteLine($"editor-reuse\t{name}\twithin-scroll={reused}\ttextLength={editor.Document.TextLength}\tscroll120-then0=True");
        }
        finally { window.Close(); }
        void Sample(string operation, Action action)
        {
            GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); counter.Reset(); changes = 0;
            var allocated = GC.GetAllocatedBytesForCurrentThread(); var clock = Stopwatch.GetTimestamp();
            action(); window.UpdateLayout(); view.EnsureVisualLines();
            var ms = Stopwatch.GetElapsedTime(clock).TotalMilliseconds;
            var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
            using var process = Process.GetCurrentProcess(); process.Refresh();
            Console.WriteLine(FormattableString.Invariant($"editor-baseline\t{name}\t{operation}\t{ms:F6}\t{bytes}\t{counter.Calls}\t{counter.Characters}\t{changes}\t{view.VisualLines.Count}\t{process.PrivateMemorySize64}\t{process.PeakWorkingSet64}"));
        }
    }

    private static Layout Format(Source source, double width, TextParagraphProperties properties, TextRunCache? cache = null,
        int start = 0, TextLineBreak? previous = null)
    {
        var lines = new List<TextLine>(); var offset = start; var clock = Stopwatch.GetTimestamp();
        try
        {
            while (offset < source.Text.Length)
            {
                if ((lines.Count & 127) == 0 && Stopwatch.GetElapsedTime(clock) > TimeSpan.FromSeconds(45))
                    throw new InvalidOperationException("layout exceeded 45-second component budget");
                var line = TextFormatter.Current.FormatLine(source, offset, width, properties, previous, cache);
                if (line is null || line.Length <= 0) throw new InvalidOperationException("formatter made no progress");
                lines.Add(line); offset += line.Length; previous = line.TextLineBreak;
            }
            return new Layout(lines);
        }
        catch { foreach (var line in lines) line.Dispose(); throw; }
    }
    private static bool Equivalent(Layout expected, Layout actual) => Equivalent(expected.Lines, actual.Lines);
    private static bool Equivalent(IReadOnlyList<TextLine> expected, IReadOnlyList<TextLine> actual)
    {
        if (expected.Count != actual.Count) return false;
        for (var i = 0; i < expected.Count; i++)
        {
            var left = expected[i]; var right = actual[i];
            if (left.Length != right.Length || Math.Abs(left.Width - right.Width) > 0.000001 || Math.Abs(left.Height - right.Height) > 0.000001) return false;
            foreach (var x in new[] { 0d, left.Width / 3, left.Width * 2 / 3, left.Width })
            {
                var a = left.GetCharacterHitFromDistance(x); var b = right.GetCharacterHitFromDistance(x);
                if (a != b || Math.Abs(left.GetDistanceFromCharacterHit(a) - right.GetDistanceFromCharacterHit(b)) > 0.000001) return false;
            }
        }
        return true;
    }
    private static string PaintHash(Layout layout) => PaintHash(layout.Lines);
    private static string PaintHash(IReadOnlyList<TextLine> lines)
    {
        var control = new LinesControl(lines) { Width = 260, Height = 240 };
        control.Measure(new Size(260, 240)); control.Arrange(new Rect(0, 0, 260, 240));
        using var bitmap = new RenderTargetBitmap(new PixelSize(260, 240), new Vector(96, 96));
        using var pixels = new WriteableBitmap(new PixelSize(260, 240), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        bitmap.Render(control);
        using var frame = pixels.Lock(); bitmap.CopyPixels(frame);
        var bytes = new byte[frame.RowBytes * frame.Size.Height]; Marshal.Copy(frame.Address, bytes, 0, bytes.Length);
        return Convert.ToHexString(SHA256.HashData(bytes));
    }
    private sealed class LinesControl(IReadOnlyList<TextLine> lines) : Control
    {
        public override void Render(DrawingContext context)
        {
            context.FillRectangle(Brushes.White, new Rect(Bounds.Size));
            var y = 0d;
            foreach (var line in lines) { if (y >= Bounds.Height) break; line.Draw(context, new Point(0, y)); y += line.Height; }
        }
    }
    private sealed class Source(string text, TextRunProperties run) : Avalonia.Media.TextFormatting.ITextSource
    {
        public string Text = text;
        public TextRunProperties Run = run;
        public int Reads;
        public TextRun GetTextRun(int index)
        {
            Reads++;
            if (index >= Text.Length) return new TextEndOfParagraph(1);
            if (Text[index] is '\r' or '\n') return new TextEndOfLine(Text[index] == '\r' && index + 1 < Text.Length && Text[index + 1] == '\n' ? 2 : 1);
            var end = index; while (end < Text.Length && Text[end] is not ('\r' or '\n')) end++;
            return new TextCharacters(Text.AsMemory(index, end - index), Run);
        }
    }
    private sealed class Layout(List<TextLine> lines) : IDisposable
    {
        internal List<TextLine> Lines { get; } = lines;
        public void Dispose() { foreach (var line in Lines) line.Dispose(); Lines.Clear(); }
    }
    private sealed class CountingShaper
    {
#if SHAPING_WRAP_INSTRUMENTED
        internal bool Enabled => true;
        internal long Calls => Avalonia.Diagnostics.RustTextLabShapingCounter.Calls;
        internal long Characters => Avalonia.Diagnostics.RustTextLabShapingCounter.Characters;
        internal void Reset() { Avalonia.Diagnostics.RustTextLabShapingCounter.Calls = 0; Avalonia.Diagnostics.RustTextLabShapingCounter.Characters = 0; }
#else
        internal bool Enabled => false;
        internal long Calls => -1;
        internal long Characters => -1;
        internal void Reset() { }
#endif
    }
    private static void Require(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); }
}
