using System.Diagnostics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.VisualTree;
using AvaloniaEdit;
using AvaloniaEdit.Document;
using AvaloniaEdit.Folding;
using AvaloniaEdit.Rendering;
using RustText.Demo;
using RustText.Demo.Editor;

internal static class MinimapRendererExperiments
{
    private delegate double? SearchY(DocumentMinimap map, TextView view, TextDocument document, FoldingManager? folding,
        DocumentLine line, int offset, double height, bool cachePosition);
    private static readonly SearchY GetSearchY = typeof(DocumentMinimap).GetMethod("SearchMarkerDocumentY", BindingFlags.Instance | BindingFlags.NonPublic)!
        .CreateDelegate<SearchY>();

    internal static void Run()
    {
        Console.WriteLine($"renderer-meta\truntime={RuntimeInformation.FrameworkDescription}\tdynamicCode={RuntimeFeature.IsDynamicCodeSupported}\tbackend=headless-skia-offscreen\tdpi=96");
        var smoke = Environment.GetEnvironmentVariable("RUSTTEXT_RENDERER_SMOKE") == "1";
        if(Environment.GetEnvironmentVariable("RUSTTEXT_RENDERER_ONLY_READONLY")=="1"){Renderer(smoke);return;}
        var fixtures = new[]
        {
            ("json-2000", Json(2000), true), ("json-6000", Json(6000), true),
            ("multiline", string.Concat(Enumerable.Range(0, 2000).Select(i => $"row {i} match é 🙂 漢字\tvalue\n")), false),
            ("expanded", Json(20000), true)
        };
        foreach (var (name, text, wrap) in fixtures)
        {
            Console.WriteLine($"renderer-fixture\t{name}\tutf16={text.Length}\tsha256={Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)))}");
            using var fixture = new Fixture(text, wrap);
            Check("initial");
            fixture.Scroll(0.35); Check("scroll-middle");
            fixture.Scroll(1); Check("scroll-end");
            fixture.Window.Width = 760; fixture.Layout(); Check("resize");
            fixture.Editor.FontSize = 17; fixture.Layout(); Check("zoom");
            fixture.Editor.Document.Insert(0, "prefix\n"); fixture.RefreshMatches(); fixture.Layout(); Check("edit");
            fixture.Current = fixture.Offsets[^1]; Check("active-last");
            var folding = FoldingManager.Install(fixture.Editor.TextArea);
            try
            {
                var end = Math.Max(2, fixture.Editor.Document.TextLength / 2);
                folding.UpdateFoldings([new NewFolding(1, end)], -1);
                folding.AllFoldings.First().IsFolded = true;
                fixture.Layout(); Check("folding");
            }
            finally { FoldingManager.Uninstall(folding); fixture.Layout(); }
            FocusTheme.Apply(AppTheme.Neon); Check("theme-neon");
            var original = FocusTheme.MatchMarker.Color;
            try { FocusTheme.MatchMarker.Color = Color.FromArgb(96, original.R, original.G, original.B); fixture.Cache.Invalidate(); Check("alpha96"); }
            finally { FocusTheme.MatchMarker.Color = original; FocusTheme.Apply(AppTheme.Focus); fixture.Cache.Invalidate(); }
            if (!smoke && name is "json-2000" or "json-6000")
            {
                fixture.Editor.FontSize = 13; fixture.Window.Width = 900; fixture.Editor.Text = text;
                fixture.RefreshMatches(); fixture.Layout(); fixture.Scroll(0);
                Measure("minimap-warm-" + name, fixture, cold: false);
                Measure("minimap-search-invalidated-" + name, fixture, cold: true);
                fixture.Scroll(.35); Measure("minimap-scroll-" + name, fixture, cold: false);
                fixture.Cache.UsePositions=true;fixture.Cache.Invalidate();fixture.Scroll(0);
                Measure("minimap-positions-warm-"+name,fixture,cold:false);
                Measure("minimap-positions-invalidated-"+name,fixture,cold:true);
                fixture.Scroll(.35);Measure("minimap-positions-scroll-"+name,fixture,cold:false);
            }
            void Check(string operation)
            {
                var beforeFrame = Frame.Create(fixture.Map,fixture.Editor);
                fixture.Baseline(); var baseline = Pixels(fixture.Map);
                var betweenFrame = Frame.Create(fixture.Map,fixture.Editor);
                fixture.Candidate(); fixture.Cache.Prepare(); var candidate = Pixels(fixture.CachedControl);
                var afterFrame = Frame.Create(fixture.Map,fixture.Editor);
                var (different, max) = Difference(baseline, candidate);
                Console.WriteLine($"minimap-pixels\t{name}\t{operation}\tdifferent={different}\tmaxDelta={max}\tcacheBuilds={fixture.Cache.Builds}\tfallbacks={fixture.Cache.Fallbacks}");
                if(max>1)
                {
                    Console.WriteLine($"frame-debug\tbefore={beforeFrame.LayoutHeight}/{beforeFrame.TrackHeight}/{beforeFrame.Height}/{beforeFrame.Marker}\tbetween={betweenFrame.LayoutHeight}/{betweenFrame.TrackHeight}/{betweenFrame.Height}/{betweenFrame.Marker}\tafter={afterFrame.LayoutHeight}/{afterFrame.TrackHeight}/{afterFrame.Height}/{afterFrame.Marker}");
                    fixture.Baseline(); SaveImage(fixture.Map,$"target/validation/debug-{name}-{operation}-baseline.png");
                    fixture.Candidate(); SaveImage(fixture.CachedControl,$"target/validation/debug-{name}-{operation}-candidate.png");
                }
                Require(max <= 1, $"marker pixels {name}/{operation}: {different}, max {max}");
                fixture.Cache.UseGeometry=true; fixture.Cache.Invalidate(); fixture.Cache.Prepare();
                var aggregated=Pixels(fixture.CachedControl); var (aggregatedDifferent,aggregatedMax)=Difference(baseline,aggregated);
                Console.WriteLine($"minimap-geometry-pixels\t{name}\t{operation}\tdifferent={aggregatedDifferent}\tmaxDelta={aggregatedMax}\tlayers={fixture.Cache.Layers}\trectangles={fixture.Cache.Rectangles}");
                fixture.Cache.UseGeometry=false;fixture.Cache.UsePositions=true;fixture.Cache.Invalidate();fixture.Cache.Prepare();
                var replayed=Pixels(fixture.CachedControl);var (replayDifferent,replayMax)=Difference(baseline,replayed);
                Console.WriteLine($"minimap-position-pixels\t{name}\t{operation}\tdifferent={replayDifferent}\tmaxDelta={replayMax}");
                Require(replayMax==0,$"replayed marker pixels {name}/{operation}: {replayDifferent}/{replayMax}");
                fixture.Cache.UsePositions=false;fixture.Cache.Invalidate();
            }
        }
        Renderer(smoke);
        Console.WriteLine("renderer-verified\tposition-replay=exact\tbitmap-pixel-tolerance=1-with-translucent-fallback\tgeometry=experimental-deltas-recorded\tprojection/resize/zoom/edit/folding/theme/alpha/active");
    }

    private static string Json(int count) => "[" + string.Join(',', Enumerable.Repeat("\"match value\"", count)) + "]";
    private static void Measure(string scenario, Fixture fixture, bool cold)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(72, 600));
        fixture.Baseline(); bitmap.Render(fixture.Map); fixture.Candidate(); fixture.Cache.Prepare(); bitmap.Render(fixture.CachedControl);
        for (var pair = 1; pair <= 6; pair++)
        {
            if (pair % 2 == 1) { Sample(false, 1); Sample(true, 2); } else { Sample(true, 1); Sample(false, 2); }
            void Sample(bool candidate, int order)
            {
                if (candidate) fixture.Candidate(); else fixture.Baseline();
                if (cold) { fixture.Map.SetSearchOffsets(fixture.Offsets); fixture.Cache.Invalidate(); }
                GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect();
                var builds = fixture.Cache.Builds; var fallback = fixture.Cache.Fallbacks;
                var allocated = GC.GetAllocatedBytesForCurrentThread(); var started = Stopwatch.GetTimestamp();
                var iterations = cold ? 1 : 20;
                for (var i = 0; i < iterations; i++)
                {
                    if(candidate) fixture.Cache.Prepare();
                    bitmap.Render(candidate ? fixture.CachedControl : fixture.Map);
                }
                var ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds / iterations;
                var bytes = (GC.GetAllocatedBytesForCurrentThread() - allocated) / iterations;
                Console.WriteLine(FormattableString.Invariant($"renderer-sample\t{scenario}\t{(candidate ? "candidate" : "baseline")}\t{pair}\t{order}\t{iterations}\t{ms:F6}\t{bytes}\t{fixture.Cache.Builds - builds}\t{fixture.Cache.Fallbacks - fallback}"));
            }
        }
    }

    private sealed class Fixture : IDisposable
    {
        internal readonly TextEditor Editor;
        internal readonly DocumentMinimap Map;
        internal readonly Window Window;
        internal readonly MarkerCache Cache;
        internal readonly Control CachedControl;
        internal int[] Offsets = [];
        internal int Current;
        internal Fixture(string text, bool wrap)
        {
            Editor = new TextEditor { FontFamily = new FontFamily("Consolas"), FontSize = 13, WordWrap = wrap, Text = text };
            Map = new DocumentMinimap(Editor);
            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,72") };
            Grid.SetColumn(Map, 1); grid.Children.Add(Editor); grid.Children.Add(Map);
            Window = new Window { Width = 900, Height = 600, Content = grid };
            Window.Show(); Layout(); RefreshMatches();
            Cache = new MarkerCache(Map, Editor, Offsets);
            CachedControl = new DrawControl(context => { Map.Render(context); Cache.Draw(context, Current); });
            RenderOptions.SetBitmapInterpolationMode(CachedControl, BitmapInterpolationMode.None);
            CachedControl.Measure(new Size(72, 600)); CachedControl.Arrange(new Rect(0, 0, 72, 600));
        }
        internal void Layout()
        {
            Window.UpdateLayout(); Editor.TextArea.TextView.EnsureVisualLines();
            Window.UpdateLayout();
        }
        internal void RefreshMatches()
        {
            var text = Editor.Text; var offsets = new List<int>();
            for (var at = text.IndexOf("match", StringComparison.Ordinal); at >= 0; at = text.IndexOf("match", at + 5, StringComparison.Ordinal)) offsets.Add(at);
            Offsets = offsets.ToArray(); Current = Offsets.FirstOrDefault(); Map.SetSearchOffsets(Offsets);
            Cache?.SetOffsets(Offsets);
        }
        internal void Scroll(double fraction)
        {
            var scroll = Editor.GetVisualDescendants().OfType<ScrollViewer>().First();
            scroll.SetCurrentValue(ScrollViewer.OffsetProperty, new Vector(scroll.Offset.X, fraction * Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height)));
            Layout();
        }
        internal void Baseline() => Map.ShowSearch(true, false, (Current, 5));
        internal void Candidate() => Map.ShowSearch(true, true, null);
        public void Dispose() { Cache.Dispose(); Map.Dispose(); Window.Close(); Window.Content = null; }
    }

    private sealed class MarkerCache : IDisposable
    {
        private readonly DocumentMinimap _map; private readonly TextEditor _editor;
        private int[] _offsets; private RenderTargetBitmap? _layer; private VisualLine[] _lines = []; private double[] _tops = [];
        private long _revision, _preparedRevision = -1; private Frame _prepared;
        private Geometry[] _geometry=[];
        private double[] _fractions=[];
        internal bool UseGeometry,UsePositions;
        internal int Layers=>_geometry.Length;
        internal int Rectangles;
        internal long Builds, Fallbacks;
        internal MarkerCache(DocumentMinimap map, TextEditor editor, int[] offsets)
        { _map = map; _editor = editor; _offsets = offsets; editor.TextChanged += OnChanged; }
        private void OnChanged(object? sender, EventArgs args) => Invalidate();
        internal void SetOffsets(int[] offsets) { _offsets = offsets; Invalidate(); }
        internal void Invalidate() { _revision++; }
        internal void Prepare()
        {
            var frame = Frame.Create(_map, _editor);
            if (frame.Expanded || !UseGeometry && !UsePositions && (frame.MarkerColor.A<255 || frame.MarkerOpacity<1) || Valid(frame)) return;
            if(UsePositions) _fractions=_offsets.Select(offset=>Fraction(frame,offset,false)).Where(value=>value.HasValue).Select(value=>value!.Value).ToArray();
            else if(UseGeometry)
            {
                var coverage=new int[600];Rectangles=0;
                foreach(var offset in _offsets)
                {
                    var fraction=Fraction(frame,offset,false);if(fraction is null)continue;
                    var thickness=Math.Min(frame.Height,2);
                    var y=Math.Clamp(Math.Round(frame.Height*fraction.Value-thickness/2),0,frame.Height-thickness);
                    for(var row=(int)(3+y);row<3+y+thickness;row++)coverage[row]++;
                }
                var geometry=new List<Geometry>();
                for(var level=1;level<=coverage.Max();level++)
                {
                    var path=new StreamGeometry(); using(var c=path.Open())
                    {
                        for(var row=0;row<coverage.Length;row++)
                        {
                            if(coverage[row]<level)continue;var begin=row;while(row+1<coverage.Length&&coverage[row+1]>=level)row++;
                            var x=72-3-(72-6)*.6;var end=row+1;
                            c.BeginFigure(new Point(x,begin),true);c.LineTo(new Point(69,begin));c.LineTo(new Point(69,end));c.LineTo(new Point(x,end));c.EndFigure(true);Rectangles++;
                        }
                    }
                    geometry.Add(path);
                }
                _geometry=geometry.ToArray();
            }
            else
            {
            _layer?.Dispose(); _layer = new RenderTargetBitmap(new PixelSize(72, 600));
            var layerControl = new DrawControl(c => DrawAll(c, frame));
            layerControl.Measure(new Size(72,600)); layerControl.Arrange(new Rect(0,0,72,600));
            _layer.Render(layerControl);
            }
            Builds++;
            _prepared = frame; _preparedRevision = _revision;
            _lines = frame.View.VisualLines.ToArray(); _tops = _lines.Select(line => line.VisualTop).ToArray();
        }
        internal void Draw(DrawingContext context, int current)
        {
            var frame = Frame.Create(_map, _editor);
            if (frame.Expanded || !UseGeometry && !UsePositions && (frame.MarkerColor.A<255 || frame.MarkerOpacity<1) || !Valid(frame))
            {
                Fallbacks++;
                DrawAll(context, frame);
            }
            else
            {
                if(UsePositions)foreach(var fraction in _fractions)MinimapSearchMarkers.Draw(context,72,3,frame.Height,fraction,false);
                else if(UseGeometry)foreach(var geometry in _geometry)context.DrawGeometry(FocusTheme.MatchMarker,null,geometry);
                else context.DrawImage(_layer!, new Rect(0,0,72,600));
            }
            DrawOne(context, frame, current, true);
        }
        private bool Valid(Frame frame)
        {
            if ((!UseGeometry&&!UsePositions&&_layer is null) || _preparedRevision != _revision || !_prepared.Compatible(frame) || _lines.Length != frame.View.VisualLines.Count) return false;
            for (var i=0;i<_lines.Length;i++) if (!ReferenceEquals(_lines[i], frame.View.VisualLines[i]) || _tops[i] != frame.View.VisualLines[i].VisualTop) return false;
            return true;
        }
        private void DrawAll(DrawingContext context, Frame frame) { foreach(var offset in _offsets) DrawOne(context, frame, offset, false); }
        private void DrawOne(DrawingContext context, Frame frame, int offset, bool current)
        {
            if(Fraction(frame,offset,current) is {} fraction)MinimapSearchMarkers.Draw(context,72,3,frame.Height,fraction,current);
        }
        private double? Fraction(Frame frame,int offset,bool current)
        {
            var document = _editor.Document;
            if (offset >= document.TextLength) return null;
            offset = JsonFolding.FindCollapsed(frame.Folding, offset)?.StartOffset ?? offset;
            var line = document.GetLineByOffset(offset);
            var fraction = (line.LineNumber - .5) / frame.LineCount;
            if (frame.LayoutHeight > 0)
            {
                var y = GetSearchY(_map, frame.View, document, frame.Folding, line, offset, frame.LayoutHeight, !current);
                if(y is null) return null; fraction = y.Value / frame.TrackHeight;
            }
            if(frame.Expanded) fraction = Project(fraction,frame);
            return fraction;
        }
        internal void DrawDeduplicated(DrawingContext context)
        {
            var frame=Frame.Create(_map,_editor); var seen = new HashSet<double>();
            foreach(var offset in _offsets)
            {
                var line=_editor.Document.GetLineByOffset(offset);
                var fraction=(line.LineNumber-.5)/frame.LineCount;
                if(frame.LayoutHeight>0) fraction=GetSearchY(_map,frame.View,_editor.Document,frame.Folding,line,offset,frame.LayoutHeight,true)!.Value/frame.TrackHeight;
                if(frame.Expanded) fraction=Project(fraction,frame);
                var y=Math.Clamp(Math.Round(frame.Height*fraction-1),0,frame.Height-2);
                if(seen.Add(y)) MinimapSearchMarkers.Draw(context,72,3,frame.Height,fraction,false);
            }
        }
        private static double Project(double fraction, Frame frame)
        {
            fraction=Math.Clamp(fraction,0,1); var top=(frame.Marker.Top-3)/frame.Height; var bottom=(frame.Marker.Bottom-3)/frame.Height;
            if(fraction<frame.Start) return fraction/frame.Start*top;
            if(fraction>frame.End) return bottom+(fraction-frame.End)/(1-frame.End)*(1-bottom);
            return top+(fraction-frame.Start)/(frame.End-frame.Start)*(bottom-top);
        }
        public void Dispose() { _editor.TextChanged-=OnChanged; _layer?.Dispose();_layer=null;_offsets=[];_lines=[];_tops=[];_fractions=[];_geometry=[]; }
    }
    private readonly record struct Frame(TextView View, int LineCount, double LayoutHeight, double Height, double TrackHeight,
        Rect Marker,double Start,double End,bool Expanded,double Width,double LineHeight,long FoldingHash,Color MarkerColor,double MarkerOpacity)
    {
        internal static Frame Create(DocumentMinimap map,TextEditor editor)
        {
            var view=editor.TextArea.TextView; var layout=view.DocumentHeight;
            var count=layout>0 ? Math.Max(1,(int)Math.Round(layout/view.DefaultLineHeight)) : editor.Document.LineCount;
            var height=Math.Clamp(map.Bounds.Height-6,0,count*2d);
            var scrollEnd=view.ScrollOffset.Y>0?view.ScrollOffset.Y+view.Bounds.Height:0;var track=Math.Max(layout,scrollEnd);
            var minimum=Math.Min(8,Math.Max(0,map.Bounds.Height-6));var actualTrack=Math.Max(height,minimum);
            var start=track>0?Math.Clamp(view.ScrollOffset.Y*actualTrack/track,0,actualTrack):0;
            var end=track>0?Math.Clamp((view.ScrollOffset.Y+view.Bounds.Height)*actualTrack/track,start,actualTrack):0;
            var markerHeight=Math.Max(minimum,end-start); var y=Math.Clamp((start+end-markerHeight)/2,0,Math.Max(0,actualTrack-markerHeight));
            var marker=new Rect(0,3+y,map.Bounds.Width,markerHeight);
            var begin=actualTrack>0?start/actualTrack:0;var finish=actualTrack>0?end/actualTrack:0;
            var expanded=height>=marker.Height&&finish>begin&&marker.Height-(finish-begin)*height>.01;
            var folding=view.GetService(typeof(FoldingManager)) as FoldingManager;long foldingHash=17;
            if(folding is not null) foreach(var fold in folding.AllFoldings) foldingHash=unchecked(foldingHash*31+fold.StartOffset*7L+fold.EndOffset*3L+(fold.IsFolded?1:0));
            return new(view,count,layout,height,track,marker,begin,finish,expanded,view.Bounds.Width,view.DefaultLineHeight,foldingHash,FocusTheme.MatchMarker.Color,FocusTheme.MatchMarker.Opacity){Folding=folding};
        }
        internal FoldingManager? Folding { get; init; }
        internal bool Compatible(Frame other) => LineCount==other.LineCount&&LayoutHeight==other.LayoutHeight&&Height==other.Height&&TrackHeight==other.TrackHeight
            &&Width==other.Width&&LineHeight==other.LineHeight&&FoldingHash==other.FoldingHash&&MarkerColor==other.MarkerColor&&MarkerOpacity==other.MarkerOpacity;
    }
    private sealed class DrawControl(Action<DrawingContext> draw) : Control
    { public override void Render(DrawingContext context) { base.Render(context); draw(context); } }

    private static void Renderer(bool smoke)
    {
        foreach(var (name,text,wrap) in new[]{("ascii",string.Concat(Enumerable.Range(0,2000).Select(i=>$"row {i} value abcdefghijklmnopqrstuvwxyz\n")),false),
            ("unicode",string.Concat(Enumerable.Repeat("مرحبا é 🙂 漢字\tvalue\n",2000)),false), ("wrapped-json",Json(6000),true)})
        {
            using var fixture=new Fixture(text,wrap); var view=fixture.Editor.TextArea.TextView;
            var direct=new DrawControl(context=>DrawVisible(context,view));
            TextOptions.SetTextOptions(direct,TextOptions.GetTextOptions(view));
            direct.Measure(view.Bounds.Size);direct.Arrange(new Rect(view.Bounds.Size));
            var eligible=true;
            foreach(var fraction in new[]{0d,.5,1d})
            {
                fixture.Scroll(fraction);direct.Measure(view.Bounds.Size);direct.Arrange(new Rect(view.Bounds.Size));
                var reference=Pixels(view);var pixels=Pixels(direct);var (different,max)=Difference(reference,pixels);
                Console.WriteLine($"readonly-pixels\t{name}\tscroll={fraction}\tdifferent={different}\tmaxDelta={max}\tvisualLines={view.VisualLines.Count}");
                if(max>1){SaveImage(view,$"target/validation/debug-readonly-{name}-baseline.png");SaveImage(direct,$"target/validation/debug-readonly-{name}-candidate.png");}
                if(name=="wrapped-json")eligible&=max==0;
                else Require(max==0,$"readonly pixels {name}: {different}/{max}");
            }
            if(!eligible){Console.WriteLine($"renderer-skipped\treadonly-{name}\tpixel-differential-failed-no-performance-claim");continue;}
            if(smoke)continue;
            fixture.Scroll(.5);direct.Measure(view.Bounds.Size);direct.Arrange(new Rect(view.Bounds.Size));
            using var bitmap=new RenderTargetBitmap(new PixelSize((int)view.Bounds.Width,(int)view.Bounds.Height));
            bitmap.Render(view);bitmap.Render(direct);
            for(var pair=1;pair<=6;pair++)
            {
                if(pair%2==1){Sample(false,1);Sample(true,2);}else{Sample(true,1);Sample(false,2);}
                void Sample(bool candidate,int order)
                {
                    GC.Collect();GC.WaitForPendingFinalizers();GC.Collect();var bytes=GC.GetAllocatedBytesForCurrentThread();var start=Stopwatch.GetTimestamp();
                    for(var i=0;i<30;i++)bitmap.Render(candidate?direct:view);
                    var ms=Stopwatch.GetElapsedTime(start).TotalMilliseconds/30;var allocated=(GC.GetAllocatedBytesForCurrentThread()-bytes)/30;
                    Console.WriteLine(FormattableString.Invariant($"renderer-sample\treadonly-{name}\t{(candidate?"candidate":"baseline")}\t{pair}\t{order}\t30\t{ms:F6}\t{allocated}\t0\t0"));
                }
            }
        }
    }
    private static void DrawVisible(DrawingContext context,TextView view)
    {
        // Mirror VisualLineDrawingVisual in pinned AvaloniaEdit 86fdebec. Moving
        // the global Y into TextLine.Draw changes glyph raster rounding; keep it
        // in the transform exactly as the existing text layer does.
        foreach(var visual in view.VisualLines)
        {
            using var transform=context.PushTransform(Matrix.CreateTranslation(-view.ScrollOffset.X,visual.VisualTop-view.ScrollOffset.Y));
            double pos=0;
            foreach(var line in visual.TextLines)
            {
                var height=Math.Max(line.Height,view.DefaultLineHeight);
                line.Draw(context,new Point(0,pos+(height-line.Height)/2));pos+=height;
            }
        }
    }
    private static byte[] Pixels(Control control)
    {
        var width=(int)Math.Ceiling(control.Bounds.Width);var height=(int)Math.Ceiling(control.Bounds.Height);
        using var bitmap=new RenderTargetBitmap(new PixelSize(width,height));bitmap.Render(control);
        using var pixels=new WriteableBitmap(new PixelSize(width,height),new Vector(96,96),PixelFormat.Bgra8888,AlphaFormat.Premul);
        using var frame=pixels.Lock();bitmap.CopyPixels(frame);var data=new byte[frame.RowBytes*height];Marshal.Copy(frame.Address,data,0,data.Length);return data;
    }
    private static void SaveImage(Control control,string path)
    {
        using var bitmap=new RenderTargetBitmap(new PixelSize((int)control.Bounds.Width,(int)control.Bounds.Height));bitmap.Render(control);using var stream=File.Create(path);bitmap.Save(stream,new PngBitmapEncoderOptions());
    }
    private static (int Different,int Max) Difference(byte[] left,byte[] right)
    {
        Require(left.Length==right.Length,"pixel sizes");var different=0;var max=0;
        for(var i=0;i<left.Length;i++){var delta=Math.Abs(left[i]-right[i]);if(delta>0)different++;max=Math.Max(max,delta);}return(different,max);
    }
    private static void Require(bool condition,string message){if(!condition)throw new InvalidOperationException(message);}
}
