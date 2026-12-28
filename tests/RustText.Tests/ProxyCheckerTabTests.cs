using System.Collections.Concurrent;
using System.Collections.Specialized;
using System.Reflection;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using AvaloniaEdit;
using RustText.Demo;
using RustText.Demo.Platform;
using Xunit;
using Xunit.Abstractions;

namespace RustText.Tests;

[Collection(HeadlessCollection.Name)]
public sealed class ProxyCheckerTabTests(ITestOutputHelper output)
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    [Theory]
    [InlineData(1080, 420, false)]
    [InlineData(650, 360, false)]
    [InlineData(650, 360, true)]
    [InlineData(870, 390, false)]
    public Task SplitBelowKeepsCommandsAndOneLineOfInputAndResultsReachable(int width, int height, bool keepAbove) =>
        HeadlessTests.RunAsync(async profile =>
        {
            Ui.Initialize("ru");
            var path = Path.Combine(profile, "sample.txt");
            await File.WriteAllTextAsync(path, "sample");
            var window = new MainWindow([path]) { Width = width, Height = height };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => ReadFlag(window, "_restoreFinished"));
                var view = OpenSplitChecker(window, "Разделить сверху и снизу", keepAbove);
                Assert.Equal(new Size(width, height), window.Bounds.Size);
                Assert.Equal(keepAbove, view.TranslatePoint(default, window)!.Value.Y < height / 2);
                var visuals = view.GetVisualDescendants().ToArray();
                var input = Assert.Single(visuals.OfType<TextEditor>());
                var list = Assert.Single(visuals.OfType<ListBox>());
                var listScroll = Assert.Single(list.GetVisualDescendants().OfType<ScrollViewer>());
                var start = Assert.Single(visuals.OfType<Button>(), b => Equals(b.Content, "Проверить"));
                var copy = Assert.Single(visuals.OfType<Button>(), b => Equals(b.Content, "Копировать рабочие"));
                var toolbar = Assert.IsType<ScrollViewer>(start.FindAncestorOfType<ScrollViewer>());
                var footer = Assert.IsType<ScrollViewer>(copy.FindAncestorOfType<ScrollViewer>());
                var delay = Assert.Single(visuals.OfType<Button>(), b => Equals(b.Content, "Задержка ↕"));
                var header = Assert.IsAssignableFrom<ScrollViewer>(delay.FindAncestorOfType<ScrollViewer>());
                var scrollBarSize = Assert.IsType<double>(window.FindResource("ScrollBarSize"));
                input.Text = new string('x', 80); // Long enough to require the editor's horizontal scrollbar, no port.
                const string synthetic = "http://192.0.2.1:80";
                var pending = (ConcurrentQueue<ProxyCheckResult>)typeof(ProxyCheckerView).GetField("_pending", Private)!.GetValue(view)!;
                pending.Enqueue(new(1, "192.0.2.1:80", ProxyProtocol.Http, ProxyCheckStatus.Working, 5, "", synthetic, "DE"));
                typeof(ProxyCheckerView).GetMethod("ReceiveResults", Private)!.Invoke(view, null);

                window.UpdateLayout();
                Assert.True(toolbar.Viewport.Height > 0 && footer.Viewport.Height > 0);
                if (toolbar.ScrollBarMaximum.Y > 0) await ScrollDownAsync(window, toolbar);
                if (footer.ScrollBarMaximum.Y > 0) await ScrollDownAsync(window, footer);
                var textView = input.TextArea.TextView;
                foreach (var language in Ui.Languages)
                {
                    typeof(MainWindow).GetMethod("ApplyLanguage", Private)!.Invoke(window, [language.Code]);
                    window.UpdateLayout();
                    output.WriteLine($"{language.Code} {window.Bounds.Size}: tab {view.Bounds.Size}, toolbar {toolbar.Viewport}, "
                        + $"footer {footer.Viewport}, input {textView.Bounds.Height}, results {listScroll.Viewport.Height} DIP");
                    await RevealAsync(start, toolbar);
                    await RevealAsync(copy, footer);
                    await RevealAsync(delay, header);
                    Assert.True(textView.Bounds.Height >= textView.DefaultLineHeight + scrollBarSize);
                    var row = Assert.IsType<ListBoxItem>(list.ContainerFromIndex(0));
                    Assert.True(row.Bounds.Height > 0 && listScroll.Viewport.Height >= row.Bounds.Height);
                    await HitPointAsync(window, textView);
                    await HitPointAsync(window, row);
                }

                await ClickAsync(copy, footer);
                Assert.Equal(synthetic, await window.Clipboard!.TryGetTextAsync());
                await ClickAsync(start, toolbar);
                await HeadlessTests.WaitForAsync(() => start.IsEnabled && !copy.IsEnabled);
                Assert.Equal(ProxyCheckStatus.Invalid, Assert.IsType<ProxyCheckResult>(Assert.Single(list.Items)).Status);

                async Task<Point> RevealAsync(Button button, ScrollViewer scroll)
                {
                    button.BringIntoView();
                    window.UpdateLayout();
                    AssertInViewport(button, scroll);
                    return await HitPointAsync(window, button);
                }

                async Task ClickAsync(Button button, ScrollViewer scroll)
                {
                    var point = await RevealAsync(button, scroll);
                    window.MouseDown(point, MouseButton.Left);
                    window.MouseUp(point, MouseButton.Left);
                }
            }
            finally
            {
                window.Close();
                await HeadlessTests.WaitForAsync(() => ReadFlag(window, "_closed"));
                Ui.Initialize("ru");
            }
        });

    [Fact]
    public Task SplitWindowKeepsInputResultsStatusAndCopyControlsReachable() =>
        HeadlessTests.RunAsync(async profile =>
        {
            Ui.Initialize("ru");
            var path = Path.Combine(profile, "sample.txt");
            await File.WriteAllTextAsync(path, "sample");
            var window = new MainWindow([path]) { Width = 650, Height = 390 };
            window.Show();
            try
            {
                await HeadlessTests.WaitForAsync(() => ReadFlag(window, "_restoreFinished"));
                var view = OpenSplitChecker(window, "Разделить слева и справа");

                var visuals = view.GetVisualDescendants().ToArray();
                var input = Assert.Single(visuals.OfType<TextEditor>());
                var textView = input.TextArea.TextView;
                var start = Assert.Single(visuals.OfType<Button>(), b => Equals(b.Content, "Проверить"));
                var toolbar = Assert.IsType<ScrollViewer>(start.FindAncestorOfType<ScrollViewer>());
                var commands = visuals.OfType<Control>()
                    .Where(c => toolbar.IsVisualAncestorOf(c) && (c == start
                        || c is CheckBox or ComboBox or NumericUpDown or Button { Content: "Остановить" }))
                    .ToArray();
                var list = Assert.Single(visuals.OfType<ListBox>());
                var listScroll = Assert.Single(list.GetVisualDescendants().OfType<ScrollViewer>());
                var progress = Assert.Single(visuals.OfType<TextBlock>(),
                    label => label.Text == "Проверка через connectivitycheck.gstatic.com");
                var footer = Assert.IsType<ScrollViewer>(progress.FindAncestorOfType<ScrollViewer>());
                var filter = Assert.Single(visuals.OfType<ComboBox>(), c => c.Name == "ProxyCheckerCopyFilter");
                var include = Assert.Single(visuals.OfType<CheckBox>(), c => c.Name == "ProxyCheckerIncludeRegion");
                var copy = Assert.Single(visuals.OfType<Button>(), b => Equals(b.Content, "Копировать рабочие"));

                foreach (var width in new[] { 926, 960 })
                {
                    await ResizeAsync(width, 700);
                    input.Text = "  ";
                    start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Assert.Equal("Добавьте хотя бы один адрес", progress.Text);
                    AssertStatus();
                    var hintSize = progress.Bounds.Size;
                    input.Text = "invalid";
                    start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await HeadlessTests.WaitForAsync(() => start.IsEnabled);
                    Assert.Equal("Проверено 1 из 1", progress.Text);
                    AssertStatus();
                    Assert.Equal(0, footer.ScrollBarMaximum.Y);
                    Assert.Equal(0, toolbar.ScrollBarMaximum.Y);
                    output.WriteLine($"ru {width}×700: hint {hintSize}, count {progress.Bounds.Size} DIP");
                }

                await ResizeAsync(650, 390);
                input.Text = "invalid";
                start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                await HeadlessTests.WaitForAsync(() => start.IsEnabled);
                Assert.Single(list.Items);
                window.UpdateLayout();
                AssertStatus();

                var pending = (ConcurrentQueue<ProxyCheckResult>)typeof(ProxyCheckerView).GetField("_pending", Private)!.GetValue(view)!;
                var receiveResults = typeof(ProxyCheckerView).GetMethod("ReceiveResults", Private)!;
                const string synthetic = "http://192.0.2.1:80";
                var working = new ProxyCheckResult(2, "192.0.2.1:80", ProxyProtocol.Http, ProxyCheckStatus.Working, 5, "", synthetic, "DE");
                pending.Enqueue(working);
                receiveResults.Invoke(view, null);
                progress.Text = Ui.Text("Не удалось записать в буфер обмена");

                foreach (var (width, height) in new[] { (650, 390), (650, 400), (660, 380), (650, 410), (650, 390) })
                {
                    await ResizeAsync(width, height);
                    foreach (var language in Ui.Languages)
                    {
                        typeof(MainWindow).GetMethod("ApplyLanguage", Private)!.Invoke(window, [language.Code]);
                        footer.Offset = default;
                        toolbar.Offset = default;
                        window.UpdateLayout();
                        var row = list.ContainerFromIndex(0);
                        var measurement = $"{language.Code} {width}×{height}: input {textView.Bounds.Height}, "
                            + $"results {listScroll.Viewport.Height}, footer {footer.Viewport.Height}/{footer.Extent.Height} DIP";
                        output.WriteLine(measurement);
                        Assert.True(textView.Bounds.Height >= textView.DefaultLineHeight, measurement);
                        Assert.True(row is { Bounds.Height: > 0 } && listScroll.Viewport.Height >= row.Bounds.Height, measurement);
                        await HitPointAsync(window, textView);
                        AssertStatus();
                        await CheckCommandsAsync(toolbar, commands);
                        await CheckCommandsAsync(footer, [filter, include, copy]);
                    }
                }

                var copyPoint = await HitPointAsync(window, copy);
                window.MouseDown(copyPoint, MouseButton.Left);
                window.MouseUp(copyPoint, MouseButton.Left);
                Assert.Equal(synthetic, await window.Clipboard!.TryGetTextAsync());

                await ResizeAsync(650, 360);
                typeof(MainWindow).GetMethod("ApplyLanguage", Private)!.Invoke(window, ["de"]);
                toolbar.Offset = default;
                footer.Offset = default;
                window.UpdateLayout();
                await ScrollDownAsync(window, footer);
                input.Text = "invalid\nanother-invalid";
                var resultChanges = (INotifyCollectionChanged)list.ItemsSource!;
                var offsetAtFirstResult = -1d;
                var offsetDuringRun = 0d;
                resultChanges.CollectionChanged += ScrollAfterFirstResult;
                var startPoint = await HitPointAsync(window, start);
                window.MouseDown(startPoint, MouseButton.Left);
                window.MouseUp(startPoint, MouseButton.Left);
                await HeadlessTests.WaitForAsync(() => start.IsEnabled && progress.Text == "Geprüft 2 / 2");
                Assert.Equal(0, offsetAtFirstResult);
                Assert.True(offsetDuringRun > 0);
                AssertStatus();
                output.WriteLine($"de 650×360: {progress.Text}, returned from {offsetDuringRun} to {footer.Offset.Y} DIP");

                void ScrollAfterFirstResult(object? sender, NotifyCollectionChangedEventArgs args)
                {
                    if (args.Action != NotifyCollectionChangedAction.Add) return;
                    resultChanges.CollectionChanged -= ScrollAfterFirstResult;
                    offsetAtFirstResult = footer.Offset.Y;
                    footer.ScrollToEnd();
                    offsetDuringRun = footer.Offset.Y;
                }

                window.SetRenderScaling(1.5);
                pending.Enqueue(working with { LineNumber = 3 });
                receiveResults.Invoke(view, null);
                window.UpdateLayout();
                await ScrollDownAsync(window, footer);
                var userOffset = footer.Offset;
                pending.Enqueue(working with { LineNumber = 4 });
                receiveResults.Invoke(view, null);
                window.UpdateLayout();
                Assert.Equal(userOffset, footer.Offset);

                copy.BringIntoView();
                window.UpdateLayout();
                await HitPointAsync(window, copy);
                Assert.True(copy.Focus());
                Assert.True(footer.Offset.Y > 0);
                Func<string, Task> failClipboardWrite = _ => Task.FromException(new IOException("Clipboard unavailable"));
                await (Task)typeof(ProxyCheckerView).GetMethod("CopyWorkingAsync", Private)!
                    .Invoke(view, [failClipboardWrite])!;
                Assert.Equal(Ui.Text("Не удалось записать в буфер обмена"), progress.Text);
                AssertStatus();
                Assert.True(progress.TextLayout.TextLines.Count > 1);
                Assert.True(copy.IsFocused);
                output.WriteLine($"de 650×360 at {window.RenderScaling:P0}: copy error {progress.Bounds.Height} DIP in {footer.Viewport.Height} DIP");
                await CheckCommandsAsync(toolbar, commands);
                await CheckCommandsAsync(footer, [filter, include, copy]);

                await ResizeAsync(960, 700);
                typeof(MainWindow).GetMethod("ApplyLanguage", Private)!.Invoke(window, ["ru"]);
                AssertStatus();
                Assert.Equal(default, footer.Offset);
                Assert.Equal(0, footer.ScrollBarMaximum.Y);

                Assert.Equal(180, filter.Bounds.Width);
                var split = Assert.Single(window.GetVisualDescendants().OfType<GridSplitter>(),
                    splitter => !view.IsVisualAncestorOf(splitter));
                var columns = Assert.IsType<Grid>(split.Parent).ColumnDefinitions;
                columns[2].Width = new GridLength(154);
                foreach (var language in Ui.Languages)
                {
                    typeof(MainWindow).GetMethod("ApplyLanguage", Private)!.Invoke(window, [language.Code]);
                    window.UpdateLayout();
                    filter.BringIntoView();
                    window.UpdateLayout();
                    Assert.Equal(154, view.Bounds.Width);
                    AssertInViewport(filter, footer);
                    Assert.Equal(134, filter.Bounds.Width);
                    var arrow = filter.TranslatePoint(new Point(filter.Bounds.Width - 12, filter.Bounds.Height / 2), window)!.Value;
                    await HeadlessTests.WaitForAsync(() => window.InputHitTest(arrow) is Visual hit
                        && (hit == filter || filter.IsVisualAncestorOf(hit)));
                    window.MouseDown(arrow, MouseButton.Left);
                    window.MouseUp(arrow, MouseButton.Left);
                    Assert.True(filter.IsDropDownOpen);
                    filter.IsDropDownOpen = false;
                    output.WriteLine($"{language.Code}: region filter {filter.Bounds.Width} DIP in {footer.Viewport.Width} DIP");
                }

                async Task ResizeAsync(int width, int height)
                {
                    window.Width = width;
                    window.Height = height;
                    await HeadlessTests.WaitForAsync(() => window.Bounds.Size == new Size(width, height));
                    window.UpdateLayout();
                }

                void AssertStatus()
                {
                    window.UpdateLayout();
                    AssertInViewport(progress, footer);
                    Assert.True(progress.TextLayout.Width <= progress.Bounds.Width + 1);
                    Assert.True(progress.TextLayout.Height <= progress.Bounds.Height + 1);
                    Assert.DoesNotContain(progress.TextLayout.TextLines, line => line.HasCollapsed);
                }

                async Task CheckCommandsAsync(ScrollViewer scroll, Control[] controls)
                {
                    if (scroll.ScrollBarMaximum.Y > 0) await ScrollDownAsync(window, scroll);
                    foreach (var control in controls)
                    {
                        control.BringIntoView();
                        window.UpdateLayout();
                        AssertInViewport(control, scroll);
                        if (control.IsEffectivelyEnabled) await HitPointAsync(window, control);
                    }
                }
            }
            finally
            {
                window.Close();
                await HeadlessTests.WaitForAsync(() => ReadFlag(window, "_closed"));
                Ui.Initialize("ru");
            }
        });

    [Theory]
    [InlineData(650, false)]
    [InlineData(616, false)]
    [InlineData(650, true)]
    [InlineData(616, true)]
    public Task SpanishNumbersCanBeEditedInSideCommands(int width, bool parallelism) => HeadlessTests.RunAsync(async _ =>
    {
        Ui.Initialize("es");
        using var view = new ProxyCheckerView { Width = width, Height = 90 };
        var window = new Window { Content = view, Width = 700, Height = 360 };
        window.Show();
        try
        {
            window.Activate();
            window.UpdateLayout();
            var number = Assert.Single(view.GetVisualDescendants().OfType<NumericUpDown>(),
                n => parallelism ? n.Name == "ProxyCheckerParallelism" : AutomationProperties.GetName(n) == "Tiempo de espera en segundos");
            var input = Assert.Single(number.GetVisualDescendants().OfType<TextBox>());
            var scroller = number.FindAncestorOfType<ScrollViewer>()!;
            Assert.InRange(scroller.Bounds.Width, width / 4.0, width / 4.0 + 1);
            number.BringIntoView();
            window.UpdateLayout();
            AssertInViewport(input, scroller);
            var point = await HitPointAsync(window, input);
            window.MouseDown(point, MouseButton.Left);
            window.MouseUp(point, MouseButton.Left);
            Assert.True(input.IsFocused);
            input.SelectAll();
            window.KeyTextInput("17");
            Assert.Equal("17", input.Text);
        }
        finally
        {
            window.Close();
            Ui.Initialize("ru");
        }
    });

    [Theory]
    [InlineData("ru")]
    [InlineData("de")]
    [InlineData("es")]
    public Task FooterKeepsStatusReadableAndCopyControlsReachable(string language) => HeadlessTests.RunAsync(async _ =>
    {
        Ui.Initialize(language);
        using var view = new ProxyCheckerView();
        var host = new Grid { ColumnDefinitions = new ColumnDefinitions("461,*"), Children = { view } };
        var window = new Window { Content = host, Width = 1080, Height = 700 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var visuals = view.GetVisualDescendants().ToArray();
            var progress = Assert.Single(visuals.OfType<TextBlock>(),
                label => label.Text == Ui.Text("Проверка через connectivitycheck.gstatic.com"));
            var input = Assert.Single(visuals.OfType<TextEditor>());
            var start = Assert.Single(visuals.OfType<Button>(), b => Equals(b.Content, Ui.Text("Проверить")));
            var filter = Assert.Single(visuals.OfType<ComboBox>(), c => c.Name == "ProxyCheckerCopyFilter");
            var include = Assert.Single(visuals.OfType<CheckBox>(), c => c.Name == "ProxyCheckerIncludeRegion");
            var copy = Assert.Single(visuals.OfType<Button>(), b => Equals(b.Content, Ui.Text("Копировать рабочие")));

            input.Text = "  ";
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(Ui.Text("Добавьте хотя бы один адрес"), progress.Text);
            AssertReadableStatus();

            input.Text = "invalid";
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => start.IsEnabled);
            Assert.Equal(Ui.Format($"Проверено {1} из {1}"), progress.Text);
            AssertReadableStatus();

            var pending = (ConcurrentQueue<ProxyCheckResult>)typeof(ProxyCheckerView).GetField("_pending", Private)!.GetValue(view)!;
            pending.Enqueue(new(1, "192.0.2.1:80", ProxyProtocol.Http, ProxyCheckStatus.Working, 5, "", "http://192.0.2.1:80", "DE"));
            typeof(ProxyCheckerView).GetMethod("ReceiveResults", Private)!.Invoke(view, null);
            // Exercise the error text's layout without replacing the headless clipboard.
            progress.Text = Ui.Text("Не удалось записать в буфер обмена");

            foreach (var width in new[] { 461, 478, 650, 1080, 461 })
            {
                host.ColumnDefinitions[0].Width = new GridLength(width);
                AssertReadableStatus();
                Assert.Equal(width, view.Bounds.Width);

                var statusY = progress.TranslatePoint(default, view)!.Value.Y;
                foreach (var control in new Control[] { filter, include, copy })
                {
                    Assert.True(control.IsEffectivelyVisible && control.IsEffectivelyEnabled);
                    var bounds = control.Bounds;
                    var origin = control.TranslatePoint(default, view)!.Value;
                    Assert.True(bounds.Width > 0 && bounds.Height > 0);
                    Assert.True(origin.X >= 0 && origin.X + bounds.Width <= width
                        && origin.Y >= 0 && origin.Y + bounds.Height <= view.Bounds.Height);
                    var center = control.TranslatePoint(new Point(bounds.Width / 2, bounds.Height / 2), window)!.Value;
                    await HeadlessTests.WaitForAsync(() => window.InputHitTest(center) is Visual hit
                        && (hit == control || control.IsVisualAncestorOf(hit)));
                    if (width == 1080)
                        Assert.True(origin.Y < statusY + progress.Bounds.Height && statusY < origin.Y + bounds.Height);
                }
            }

            void AssertReadableStatus()
            {
                window.UpdateLayout();
                Assert.True(progress.IsEffectivelyVisible && progress.Bounds.Width > 0,
                    $"Status has bounds {progress.Bounds} at width {view.Bounds.Width}: {progress.Text}");
                Assert.True(progress.TextLayout.Width > 0 && progress.TextLayout.Width <= progress.Bounds.Width + 1);
                Assert.True(progress.TextLayout.Height <= progress.Bounds.Height + 1);
                Assert.False(progress.TextLayout.TextLines.Any(line => line.HasCollapsed),
                    $"Status is truncated in {progress.Bounds.Width} DIPs at width {view.Bounds.Width}: {progress.Text}");
            }
        }
        finally
        {
            window.Close();
            Ui.Initialize("ru");
        }
    });

    [Fact]
    public Task CopiesWorkingProxiesInInputOrderWithOptionalRegionAndCopyFilter() => HeadlessTests.RunAsync(async _ =>
    {
        using var view = new ProxyCheckerView();
        var window = new Window { Content = view, Width = 650, Height = 400 };
        window.Show();
        try
        {
            window.UpdateLayout();
            var filter = Assert.Single(view.GetVisualDescendants().OfType<ComboBox>(), c => c.Name == "ProxyCheckerCopyFilter");
            var include = Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(), c => c.Name == "ProxyCheckerIncludeRegion");
            var copy = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Копировать рабочие"));
            Assert.False(filter.IsEnabled);
            Assert.False(include.IsChecked);
            Assert.False(copy.IsEnabled);

            var pending = (ConcurrentQueue<ProxyCheckResult>)typeof(ProxyCheckerView).GetField("_pending", Private)!.GetValue(view)!;
            var receive = typeof(ProxyCheckerView).GetMethod("ReceiveResults", Private)!;
            const string first = "socks5://user:p%40ss@192.0.2.1:1080";
            const string second = "http://192.0.2.2:80";
            const string third = "https://192.0.2.3:443";
            pending.Enqueue(new(4, "192.0.2.3:443", ProxyProtocol.Https, ProxyCheckStatus.Working, 5, "", third, "DE · Berlin"));
            pending.Enqueue(new(2, "192.0.2.2:80", ProxyProtocol.Http, ProxyCheckStatus.Working, 20, "", second, ProxyChecker.RegionUnavailable));
            pending.Enqueue(new(3, "invalid", null, ProxyCheckStatus.Invalid, null, "", null));
            pending.Enqueue(new(1, "192.0.2.1:1080", ProxyProtocol.Socks5, ProxyCheckStatus.Working, 30, "", first, "DE · Berlin"));
            while (!pending.IsEmpty) receive.Invoke(view, null);

            Assert.True(filter.IsEnabled);
            Assert.True(include.IsEnabled);
            Assert.Equal(3, filter.Items.Count);
            var nl = Environment.NewLine;
            Assert.Equal($"{first}{nl}{second}{nl}{third}", await CopyAsync());

            include.IsChecked = true;
            Assert.Equal($"{first}\tDE · Berlin{nl}{second}\tРегион не определён{nl}{third}\tDE · Berlin", await CopyAsync());
            filter.SelectedItem = Assert.Single(filter.Items.OfType<ComboBoxItem>(), i => Equals(i.Content, "DE · Berlin"));
            Assert.Equal($"{first}\tDE · Berlin{nl}{third}\tDE · Berlin", await CopyAsync());
            Assert.Equal(4, Assert.Single(view.GetVisualDescendants().OfType<ListBox>()).Items.Count);

            pending.Enqueue(new(5, "192.0.2.4:80", ProxyProtocol.Http, ProxyCheckStatus.Working, 10, "", "http://192.0.2.4:80", "AT"));
            receive.Invoke(view, null);
            include.IsChecked = false;
            Assert.Equal($"{first}{nl}{third}", await CopyAsync());

            filter.SelectedItem = Assert.Single(filter.Items.OfType<ComboBoxItem>(), i => Equals(i.Content, ProxyChecker.RegionUnavailable));
            include.IsChecked = true;
            Ui.Initialize("en");
            ((App)Avalonia.Application.Current!).RefreshLabels();
            Assert.Equal($"{second}\tUnknown region", await CopyAsync());
            Assert.Single(view.GetVisualDescendants().OfType<TextEditor>()).Text = "invalid";
            var start = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Check"));
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => start.IsEnabled);
            Assert.Single(filter.Items);
            Assert.Equal(0, filter.SelectedIndex);
            Assert.False(include.IsEnabled);
            Assert.False(include.IsChecked);
            Assert.False(copy.IsEnabled);

            Task<string?> CopyAsync()
            {
                copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                return window.Clipboard!.TryGetTextAsync();
            }
        }
        finally
        {
            Ui.Initialize("ru");
            window.Close();
        }
    });

    [Fact]
    public Task LargeResultBacklogYieldsToInputBeforeEnablingAnotherRun() => HeadlessTests.RunAsync(async _ =>
    {
        using var view = new ProxyCheckerView();
        var window = new Window { Content = view };
        window.Show();
        try
        {
            window.UpdateLayout();
            var input = Assert.Single(view.GetVisualDescendants().OfType<TextEditor>());
            var list = Assert.Single(view.GetVisualDescendants().OfType<ListBox>());
            var start = Assert.Single(view.GetVisualDescendants().OfType<Button>(), b => Equals(b.Content, "Проверить"));
            const int count = 10_000;
            input.Text = string.Join('\n', Enumerable.Repeat("invalid", count));
            var processedAtInput = -1;
            var canRestartAtInput = false;
            ((INotifyCollectionChanged)list.ItemsSource!).CollectionChanged += OnFirstResult;
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => start.IsEnabled && processedAtInput != -1);
            Assert.InRange(processedAtInput, 1, count - 1);
            Assert.False(canRestartAtInput);
            Assert.Equal(count, list.Items.Count);
            input.Text = "invalid";
            start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await HeadlessTests.WaitForAsync(() => start.IsEnabled);
            Assert.Single(list.Items);

            void OnFirstResult(object? sender, NotifyCollectionChangedEventArgs e)
            {
                if (e.Action != NotifyCollectionChangedAction.Add) return;
                ((INotifyCollectionChanged)sender!).CollectionChanged -= OnFirstResult;
                Dispatcher.UIThread.Post(() =>
                {
                    processedAtInput = list.Items.Count;
                    canRestartAtInput = start.IsEnabled;
                }, DispatcherPriority.Input);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public Task MenuSelectsOneTransientTabAndClosingReturnsToTheDocument() => HeadlessTests.RunAsync(async profile =>
    {
        var path = Path.Combine(profile, "sample.txt");
        const string originalText = "Текст открытого файла";
        await File.WriteAllTextAsync(path, originalText);
        var window = new MainWindow([path]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => ReadFlag(window, "_restoreFinished"));
            var tabs = Assert.Single(window.GetVisualDescendants().OfType<WorkspaceTabs>());
            var document = Assert.IsType<TabItem>(tabs.SelectedItem);
            var editor = Assert.Single(window.GetVisualDescendants().OfType<TextEditor>());
            Assert.Equal(originalText, editor.Text);

            var topMenu = window.FindControl<Menu>("TopMenu")!;
            var tools = FindMenuItem(topMenu, "_Инструменты");
            var file = FindMenuItem(topMenu, "_Файл");
            var openChecker = FindMenuItem(tools, "Прокси-чекер…");
            Click(openChecker);

            var checker = Assert.IsType<TabItem>(tabs.SelectedItem);
            var view = Assert.IsType<ProxyCheckerView>(checker.Content);
            Assert.Equal(2, tabs.Items.Count);
            await HeadlessTests.WaitForAsync(() => view.GetVisualDescendants().OfType<TextEditor>().Any());
            var input = Assert.Single(view.GetVisualDescendants().OfType<TextEditor>());
            var protocol = Assert.Single(view.GetVisualDescendants().OfType<ComboBox>(), c => c.Name == "ProxyCheckerDefaultProtocol");
            var region = Assert.Single(view.GetVisualDescendants().OfType<CheckBox>(), c => c.Name == "ProxyCheckerLookupRegion");
            var parallelism = Assert.Single(view.GetVisualDescendants().OfType<NumericUpDown>(), c => c.Name == "ProxyCheckerParallelism");
            Assert.Equal((decimal?)8, parallelism.Value);
            parallelism.Value = 128;
            Assert.Equal((decimal?)128, parallelism.Value);
            Assert.False(region.IsChecked);
            Assert.Equal(new[] { "HTTP", "HTTPS", "SOCKS5" }, protocol.Items.Cast<string>().ToArray());
            Assert.Equal("HTTP", protocol.SelectedItem);
            const string proxyList = "192.0.2.10:1080\nhttp://192.0.2.20:3128";
            input.Text = proxyList;
            protocol.SelectedIndex = 2;

            tabs.SelectedItem = document;
            Click(openChecker);
            Assert.Same(checker, tabs.SelectedItem);
            Assert.Same(view, checker.Content);
            Assert.Equal(2, tabs.Items.Count);
            Assert.Equal(proxyList, input.Text);
            Assert.Equal("SOCKS5", protocol.SelectedItem);

            await SaveSessionAsync(window);
            var storage = StorageService.OpenForTesting(profile);
            var saved = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
            var savedDocument = Assert.Single(saved.Tabs);
            Assert.Equal(path, savedDocument.Path);
            Assert.Equal(new[] { savedDocument.Id }, saved.Layout?.Tabs);

            Click(FindMenuItem(file, "Закрыть вкладку   Ctrl+W"));
            await HeadlessTests.WaitForAsync(() => tabs.Items.Count == 1);
            Assert.Same(document, tabs.SelectedItem);
            Assert.Equal(originalText, editor.Text);

            await SaveSessionAsync(window);
            saved = Assert.IsType<SessionState>(await storage.LoadSessionAsync());
            Assert.Empty(saved.ClosedTabs ?? []);
        }
        finally
        {
            window.Close();
            await HeadlessTests.WaitForAsync(() => ReadFlag(window, "_closed"));
        }
    });

    [Fact]
    public Task SwitchingFiltersAfterRowsAreRenderedRecyclesTheResultList() => HeadlessTests.RunAsync(async _ =>
    {
        var window = new MainWindow([]);
        window.Show();
        try
        {
            await HeadlessTests.WaitForAsync(() => ReadFlag(window, "_restoreFinished"));
            var tools = FindMenuItem(window.FindControl<Menu>("TopMenu")!, "_Инструменты");
            Click(FindMenuItem(tools, "Прокси-чекер…"));
            window.UpdateLayout();
            var view = Assert.Single(window.GetVisualDescendants().OfType<ProxyCheckerView>());
            var input = Assert.Single(view.GetVisualDescendants().OfType<TextEditor>());
            var results = Assert.Single(view.GetVisualDescendants().OfType<ListBox>());
            input.Text = "192.0.2.18\nftp://198.51.100.42:8080";
            ClickButton("Проверить");
            await HeadlessTests.WaitForAsync(() => results.Items.Count == 2);
            window.UpdateLayout();
            Assert.Contains(results.GetVisualDescendants().OfType<TextBlock>(), label => label.Text == "Строка 1");

            ClickButton("Работают 0");
            Assert.Empty(results.Items);
            ClickButton("Ошибки 2");
            Assert.Equal(2, results.Items.Count);
            window.UpdateLayout();
            ClickButton("Задержка ↕");
            Assert.Equal(2, results.Items.Count);

            typeof(MainWindow).GetMethod("ApplyLanguage", Private)!.Invoke(window, ["en"]);
            ClickButton("Working 0");
            Assert.Empty(results.Items);
            ClickButton("All 2");
            window.UpdateLayout();
            var labels = results.GetVisualDescendants().OfType<TextBlock>().Select(label => label.Text).ToArray();
            Assert.Contains("Line 2", labels);
            Assert.Contains("HTTP, HTTPS and SOCKS5 are supported", labels);
            Assert.Equal("192.0.2.18\nftp://198.51.100.42:8080", input.Text);

            void ClickButton(string text) => Assert.Single(view.GetVisualDescendants().OfType<Button>(),
                button => Equals(button.Content, text)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        finally
        {
            Ui.Initialize("ru");
            window.Close();
            await HeadlessTests.WaitForAsync(() => ReadFlag(window, "_closed"));
        }
    });

    private static ProxyCheckerView OpenSplitChecker(MainWindow window, string splitLabel, bool keepAbove = false)
    {
        var tools = FindMenuItem(window.FindControl<Menu>("TopMenu")!, "_Инструменты");
        Click(FindMenuItem(tools, "Прокси-чекер…"));
        window.UpdateLayout();
        // The selected tab moves to the new group. Move the sample instead to leave the checker on top.
        if (keepAbove) Assert.Single(window.GetVisualDescendants().OfType<WorkspaceTabs>()).SelectedIndex = 0;
        var split = Assert.Single(window.GetVisualDescendants().OfType<Button>(),
            b => Equals(ToolTip.GetTip(b), splitLabel));
        split.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        window.UpdateLayout();
        Assert.Equal(2, window.GetVisualDescendants().OfType<WorkspaceTabs>().Count());
        return Assert.Single(window.GetVisualDescendants().OfType<ProxyCheckerView>());
    }

    private static async Task ScrollDownAsync(Window window, ScrollViewer scroll)
    {
        var point = scroll.TranslatePoint(new Point(scroll.Viewport.Width / 2, scroll.Viewport.Height / 2), window)!.Value;
        window.MouseWheel(point, new Vector(0, -1));
        await HeadlessTests.WaitForAsync(() => scroll.Offset.Y > 0);
    }

    private static void AssertInViewport(Control control, ScrollViewer scroll)
    {
        var origin = control.TranslatePoint(default, scroll)!.Value;
        var size = control.Bounds.Size;
        Assert.True(size.Width > 0 && size.Height > 0 && origin.X >= -1 && origin.Y >= -1
            && origin.X + size.Width <= scroll.Viewport.Width + 1 && origin.Y + size.Height <= scroll.Viewport.Height + 1,
            $"{control}: {origin}, {size} in viewport {scroll.Viewport} (offset {scroll.Offset})");
    }

    private static async Task<Point> HitPointAsync(Window window, Control control)
    {
        Point Center() => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        await HeadlessTests.WaitForAsync(() => window.InputHitTest(Center()) is Visual hit
            && (hit == control || control.IsVisualAncestorOf(hit)));
        return Center();
    }

    private static bool ReadFlag(MainWindow window, string name) =>
        (bool)typeof(MainWindow).GetField(name, Private)!.GetValue(window)!;

    private static Task SaveSessionAsync(MainWindow window) =>
        (Task)typeof(MainWindow).GetMethod("SaveSessionAsync", Private)!.Invoke(window, null)!;

    private static MenuItem FindMenuItem(ItemsControl menu, string header) =>
        Assert.Single(menu.Items.OfType<MenuItem>(), item => Equals(item.Header, header));

    private static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
}
