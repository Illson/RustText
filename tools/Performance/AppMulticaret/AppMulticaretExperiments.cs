using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Rendering;
using RustText.Demo.Editor;

internal static class AppMulticaretExperiments
{
    private const string Row = "a\t🙂z\n";
    internal static void Run(int count, int repetitions)
    {
        var editor = new TextEditor { WordWrap = true };
        var window = new Window { Width = 640, Height = 400, Content = editor };
        var colorizer = new CountingColorizer();
        editor.TextArea.TextView.LineTransformers.Add(colorizer);
        using var multi = new MultiCaretEditing(editor.TextArea, _ => true, _ => { });
        using var bitmap = new RenderTargetBitmap(new PixelSize(640, 400));
        window.Show();
        try
        {
            editor.TextArea.Focus();
            Console.WriteLine($"environment\t.NET={Environment.Version}\tK={count}\tviewport=640x400\twrap=True\tinput=synthetic UTF16\tclock={Stopwatch.Frequency}");
            Console.WriteLine("command\tK\tname\trepetition\tcommand_ms\tmanaged_bytes\theadless_update_render_ms\tdocument_changed\ttext_changed\tupdate_started\tupdate_finished\tvisual_lines_changed\tcolorized_lines\tselection_changed\tcaret_changed");
            foreach (var command in new[] { "left", "shift-right", "insert", "delete", "backspace", "paste-lines", "undo", "redo" })
            {
                // Warm font, event routes, command handlers and undo code before accepted observations.
                Prepare();
                if (command is "undo" or "redo") { window.KeyTextInput("Ж"); if (command == "redo") editor.Undo(); }
                Execute(command); Verify(command);
                for (var repetition = 1; repetition <= repetitions; repetition++)
                {
                    Prepare();
                    if (command is "undo" or "redo")
                    {
                        window.KeyTextInput("Ж");
                        if (command == "redo") editor.Undo();
                    }
                    var document = editor.Document;
                    var changes = 0; var textChanges = 0; var starts = 0; var finishes = 0;
                    var visuals = 0; var selections = 0; var carets = 0;
                    EventHandler<DocumentChangeEventArgs> changed = (_, _) => changes++;
                    EventHandler textChanged = (_, _) => textChanges++;
                    EventHandler started = (_, _) => starts++;
                    EventHandler finished = (_, _) => finishes++;
                    EventHandler visualChanged = (_, _) => visuals++;
                    EventHandler selectionChanged = (_, _) => selections++;
                    EventHandler caretChanged = (_, _) => carets++;
                    document.Changed += changed; editor.TextChanged += textChanged;
                    document.UpdateStarted += started; document.UpdateFinished += finished;
                    editor.TextArea.TextView.VisualLinesChanged += visualChanged;
                    editor.TextArea.SelectionChanged += selectionChanged;
                    editor.TextArea.Caret.PositionChanged += caretChanged;
                    colorizer.Count = 0;
                    try
                    {
                        GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                        var allocated = GC.GetAllocatedBytesForCurrentThread();
                        var start = Stopwatch.GetTimestamp();
                        Execute(command);
                        var milliseconds = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
                        var renderStart = Stopwatch.GetTimestamp();
                        window.UpdateLayout(); editor.TextArea.TextView.EnsureVisualLines(); bitmap.Render(window);
                        var render = Stopwatch.GetElapsedTime(renderStart).TotalMilliseconds;
                        Verify(command);
                        var changesText = command is not ("left" or "shift-right");
                        Require(textChanges == (changesText ? 1 : 0), "logical TextChanged event count");
                        Require(changes == (changesText ? count : 0), "per-edit Document.Changed count");
                        Require(starts == (changesText ? 1 : 0) && finishes == starts, "RunUpdate event count");
                        Console.WriteLine(FormattableString.Invariant($"command\t{count}\t{command}\t{repetition}\t{milliseconds:F6}\t{bytes}\t{render:F6}\t{changes}\t{textChanges}\t{starts}\t{finishes}\t{visuals}\t{colorizer.Count}\t{selections}\t{carets}"));
                    }
                    finally
                    {
                        document.Changed -= changed; editor.TextChanged -= textChanged;
                        document.UpdateStarted -= started; document.UpdateFinished -= finished;
                        editor.TextArea.TextView.VisualLinesChanged -= visualChanged;
                        editor.TextArea.SelectionChanged -= selectionChanged;
                        editor.TextArea.Caret.PositionChanged -= caretChanged;
                    }
                }
            }
            Prepare();
            editor.IsReadOnly = true;
            window.KeyTextInput("blocked"); Press(Key.Delete); Press(Key.Back);
            if (count > 1) multi.Paste("blocked");
            Require(editor.Text == string.Concat(Enumerable.Repeat(Row, count)), "read-only text changed");
            Console.WriteLine($"verified\tK={count}\tcommands=8\trepetitions={repetitions}\tread-only=True\ttext/primary/segments/undo/redo/event-groups=True");

            void Prepare()
            {
                editor.IsReadOnly = false;
                editor.Document = new TextDocument(string.Concat(Enumerable.Repeat(Row, count)));
                editor.CaretOffset = count / 2 * Row.Length + 2;
                multi.SelectMatches(Enumerable.Range(0, count).Select(i => new CaretRange(i * Row.Length + 2, i * Row.Length + 2)).ToArray());
                editor.TextArea.Focus();
                window.UpdateLayout(); editor.TextArea.TextView.EnsureVisualLines(); bitmap.Render(window);
            }
            void Execute(string command)
            {
                switch (command)
                {
                    case "left": Press(Key.Left); break;
                    case "shift-right": Press(Key.Right, RawInputModifiers.Shift); break;
                    case "insert": window.KeyTextInput("Ж"); break;
                    case "delete": Press(Key.Delete); break;
                    case "backspace": Press(Key.Back); break;
                    case "paste-lines":
                        if (count == 1) editor.TextArea.Selection.ReplaceSelectionWithText("p0");
                        else multi.Paste(string.Join('\n', Enumerable.Range(0, count).Select(i => $"p{i}")));
                        break;
                    case "undo": editor.Undo(); break;
                    case "redo": editor.Redo(); break;
                }
            }
            void Verify(string command)
            {
                var expectedRows = Enumerable.Range(0, count).Select(i => command switch
                {
                    "insert" or "redo" => Row.Insert(2, "Ж"), "delete" => "a\tz\n", "backspace" => "a🙂z\n",
                    "paste-lines" => Row.Insert(2, $"p{i}"), _ => Row
                }).ToArray();
                Require(editor.Text == string.Concat(expectedRows), command + " text");
                var ranges = new CaretRange[count]; var offset = 0;
                for (var i = 0; i < count; i++)
                {
                    var position = command switch { "left" or "backspace" => 1, "shift-right" => 4,
                        "insert" or "redo" => 3, "paste-lines" => 2 + $"p{i}".Length, _ => 2 };
                    ranges[i] = command == "shift-right" ? new(offset + 2, offset + position) : new(offset + position, offset + position);
                    offset += expectedRows[i].Length;
                }
                Require(MultiCaretEditing.Primary(editor.TextArea) == ranges[count / 2], command + " primary");
                if (count == 1 && command != "shift-right") Require(editor.TextArea.Selection.IsEmpty, command + " empty selection");
                else Require(editor.TextArea.Selection.Segments.Select(s => (s.StartOffset, s.EndOffset))
                    .SequenceEqual(ranges.Select(r => (r.Start, r.End))), command + " segments");
                Require(MultiCaretEditing.Count(editor.TextArea) == count, command + " caret count");
            }
            void Press(Key key, RawInputModifiers modifiers = RawInputModifiers.None)
            {
                var physical = key switch { Key.Left => PhysicalKey.ArrowLeft, Key.Right => PhysicalKey.ArrowRight,
                    Key.Back => PhysicalKey.Backspace, _ => PhysicalKey.Delete };
                window.KeyPress(key, modifiers, physical, null); window.KeyRelease(key, modifiers, physical, null);
            }
        }
        finally { window.Close(); }
    }
    private sealed class CountingColorizer : DocumentColorizingTransformer
    {
        public int Count;
        protected override void ColorizeLine(DocumentLine line) => Count++;
    }
    private static void Require(bool condition, string label) { if (!condition) throw new InvalidOperationException(label); }
}
