using Cxnet.Sampling;
using Cxnet.State;
using SharpConsoleUI;
using SharpConsoleUI.Builders;
using SharpConsoleUI.Controls;
using SharpConsoleUI.Helpers;
using SharpConsoleUI.Layout;

namespace Cxnet.Ui;

/// <summary>
/// The hero-mode monitor window: a large, rounded-border window showing live
/// download/upload throughput as a single dual-series Braille <see cref="LineGraphControl"/>
/// waveform, a block <see cref="SparklineControl"/> history row, and a markup stat panel.
/// The active border color tracks the current speed via <see cref="Format.SpeedColor"/>.
/// </summary>
/// <remarks>
/// Charts are created once and fed on the window's own async thread; nothing is rebuilt
/// per frame. Feeds go through <see cref="Window.FindControl{T}(string)"/> because
/// <c>AddDataPoint</c> and <c>SetContent</c> are self-invalidating.
/// </remarks>
internal sealed class MonitorWindow
{
    private const int MinIntervalMs = 50;
    private const int MaxIntervalMs = 2000;
    private const int IntervalStepMs = 50;

    // Waveform vertical scale (bytes/sec). Auto-fit would flatten quiet periods, so we
    // pick a fixed, generous ceiling; bursts above it simply clip at the top.
    private const double GraphMaxBytesPerSec = 12 * 1024 * 1024; // ~12 MB/s full-scale

    // The bidirectional waveform's height in rows (large — the graph is the centrepiece).
    // Split evenly: ~half above the baseline (download), ~half below (upload).
    private const int GraphHeight = 20;

    private readonly ConsoleWindowSystem _ws;
    private readonly NetworkSampler _sampler;
    private readonly MonitorState _state;

    private int _intervalMs;
    private Window? _window;

    // Current responsive layout mode. Auto-switches on resize; the 'm' key cycles it manually
    // (that override holds until the next resize, which re-resolves from the desktop size).
    private DisplayMode _mode;
    private bool _rebuilding; // re-entrancy guard: a resize firing mid-rebuild must not recurse.

    public MonitorWindow(ConsoleWindowSystem ws, NetworkSampler sampler, MonitorState state, int intervalMs, bool bits, DisplayMode? initialMode = null)
    {
        _ws = ws ?? throw new ArgumentNullException(nameof(ws));
        _sampler = sampler ?? throw new ArgumentNullException(nameof(sampler));
        _state = state ?? throw new ArgumentNullException(nameof(state));
        _intervalMs = Math.Clamp(intervalMs > 0 ? intervalMs : 100, MinIntervalMs, MaxIntervalMs);
        _state.Units = bits ? Units.Bits : Units.Bytes;
        _state.InterfaceName = _sampler.InterfaceName;

        // A CLI flag (--tiny/--mini/--compact) pins the initial mode; otherwise resolve from
        // the current desktop size. A subsequent resize re-resolves either way.
        var d = _ws.DesktopDimensions;
        _mode = initialMode ?? DisplayModeResolver.Resolve(d.Width, d.Height);
    }

    /// <summary>The built window.</summary>
    public Window? Window => _window;

    /// <summary>Builds the window and adds it to the system, making it active.</summary>
    public void Show()
    {
        _window ??= Build();
        _ws.AddWindow(_window);
        _ws.SetActiveWindow(_window);

        // Auto-switch layout modes when the terminal is resized. WindowResized fires on the UI
        // thread after the framework has repositioned windows, so mutating controls here is safe.
        _ws.WindowResized += OnWindowResized;

        // Re-theme the whole monitor when the active theme changes (graph hues, stat numbers,
        // window background, idle border all resolve from the Palette).
        _ws.ThemeStateService.ThemeChanged += OnThemeChanged;

        RegisterShortcuts();
    }

    /// <summary>
    /// Registers cxnet's keys with the framework's GLOBAL key processor so they fire regardless of
    /// which window is active — and, with the framework's portal-key fall-through, still work while a
    /// desktop portal is open (a key the portal's list/table doesn't consume reaches these). The
    /// bottom-bar hint clicks call the same public action methods, so keys and clicks share one path.
    /// </summary>
    private void RegisterShortcuts()
    {
        void Global(ConsoleKey key, Action action) =>
            _ws.RegisterGlobalShortcut(ConsoleModifiers.None, key, () => { action(); return true; });

        Global(ConsoleKey.Q, Quit);
        _ws.RegisterGlobalShortcut(ConsoleModifiers.Control, ConsoleKey.C, () => { Quit(); return true; });
        Global(ConsoleKey.M, CycleMode);
        Global(ConsoleKey.T, OpenThemePicker);
        Global(ConsoleKey.N, OpenConnections);
        Global(ConsoleKey.R, ResetPeaks);
        Global(ConsoleKey.I, OpenInterfacePicker);
        Global(ConsoleKey.G, OpenBackgroundPicker);
        Global(ConsoleKey.B, ToggleUnits);
        // Interval +/- : register the ConsoleKey variants terminals report for these glyphs.
        Global(ConsoleKey.OemPlus, IncreaseInterval);
        Global(ConsoleKey.Add, IncreaseInterval);
        Global(ConsoleKey.OemMinus, DecreaseInterval);
        Global(ConsoleKey.Subtract, DecreaseInterval);
    }

    private void OnThemeChanged(object? sender, SharpConsoleUI.Core.ThemeChangedEventArgs e)
    {
        // ThemeStateService fires ThemeChanged on a ThreadPool thread, but recolouring rebuilds the
        // control tree (ClearControls/AddControl) — structural mutation that must run on the UI thread
        // to avoid racing the render loop. Marshal the whole rebuild onto the UI queue, which also
        // serialises rapid live-preview switches (holding an arrow key) so two rebuilds never overlap.
        _ws.EnqueueOnUIThread(() =>
        {
            if (_window is null || _rebuilding)
                return;

            _rebuilding = true;
            try
            {
                _window.BackgroundColor = Palette.Current(_ws).Surface;
                _window.ClearControls();
                _window.AddControl(BuildContentFor(_mode));
            }
            finally
            {
                _rebuilding = false;
            }
        });
    }

    private Window Build()
    {
        var window = new WindowBuilder(_ws)
            .WithTitle($"cxnet · {_sampler.InterfaceName}")
            .WithName("cxnet")
            // Rounded border, but no title bar or buttons — the waveforms carry the identity.
            .WithBorderStyle(BorderStyle.Rounded)
            .HideTitle()
            .HideTitleButtons()
            // Declarative placement sized for the current mode, resolved by the framework's
            // WindowPlacementService (and re-resolved automatically on desktop resize).
            .WithPlacement(PlacementFor(_mode))
            .Resizable(false)
            // Semi-transparent (a < 255) so the desktop background shows through and the
            // waveforms read as glowing over a faded surface rather than a flat fill.
            .WithBackgroundColor(Palette.Current(_ws).Surface)
            .AddControl(BuildContentFor(_mode))
            .WithAsyncWindowThread(UpdateLoopAsync)
            .Build();

        return window;
    }

    // ── Reusable control factories ──────────────────────────────────────────────────
    // Each mode composes a subset of these. Control NAMES are kept stable ("net"/"spark"/
    // "stats") so the async feed's FindControl<T>(name)?. calls no-op gracefully when a
    // control is absent in the current mode.

    // A single graph carries BOTH series overlaid on one shared Y-scale: cool-blue download,
    // warm-orange upload. A fully-transparent background lets the window's translucent fill
    // and the desktop gradient show through the waveform area.
    // A split Braille area chart: download grows UP, upload grows DOWN from a shared
    // centre line (the natural shape for a network monitor). Each half scales to its
    // own rolling peak, so a small upload stays readable beside a large download.
    // Fed from the full history each frame and resampled to the plot width.
    private ChartControl NetGraph()
    {
        var p = Palette.Current(_ws);

        var c = new ChartControl
        {
            Name = "net",
            PlotType = ChartPlotType.Area,
            RenderMode = ChartRenderMode.Braille,
            SplitView = true,                        // download up, upload down
            ShowCentreAxis = true,                   // the zero line the two grow from
            CentreAxisCaption = " B/s ",             // what the line measures
            ShowCentreAxisValue = true,              // and the value at its far end
            ResampleToWidth = true,                  // 512 samples into the width
            PlotBackground = new Color(0, 0, 0, 0),  // window/desktop shows through
            PlotHeight = GraphHeight,
            XAxis = { ShowLabels = false },
            YAxis = { ShowLabels = false, Min = 0, Max = GraphMaxBytesPerSec },
            LowerAxis = { Min = 0, Max = GraphMaxBytesPerSec },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Margin(1, 0, 1, 0),
        };

        // Per-height gradient: dim near the centre, bright at the peaks, hues
        // from the active theme - exactly what the sparkline did.
        var down = c.AddSeries("down", p.Download);
        down.Gradient = SharpConsoleUI.Helpers.ColorGradient.FromColors(
            p.Download.Shade(0.5), p.Download);
        down.GradientAxis = ChartGradientAxis.Y;

        var up = c.AddSeries("up", p.Upload);
        up.Gradient = SharpConsoleUI.Helpers.ColorGradient.FromColors(
            p.Upload.Shade(0.5), p.Upload);
        up.GradientAxis = ChartGradientAxis.Y;

        return c;
    }

    private static SparklineControl Spark() => Controls.Sparkline()
        .WithMode(SparklineMode.Block)
        .WithHeight(3)
        .WithMaxValue(GraphMaxBytesPerSec)
        .WithBackgroundColor(new Color(0, 0, 0, 0)) // transparent — window/desktop shows through
        .WithName("spark")
        .WithMargin(1, 0, 1, 0)
        .Build();

    private MarkupControl Stats(IEnumerable<string> lines)
    {
        var stats = Controls.Markup(string.Empty)
            .WithName("stats")
            .WithMargin(1, 0, 1, 0)
            .Build();
        stats.SetContent(lines.ToList());
        return stats;
    }

    /// <summary>
    /// Builds the interior root control (a <see cref="GridControl"/>) laid out for the given mode.
    /// Called at construction and on every mode switch; the window shell is reused across switches.
    /// </summary>
    private IWindowControl BuildContentFor(DisplayMode mode)
    {
        switch (mode)
        {
            case DisplayMode.Tiny:
                // Single status line: ↓ <down>  ↑ <up>. No graphs.
                return Stats(TinyStatLines());

            case DisplayMode.Mini:
                // Graph only — the single dual-series waveform, no header/stats/footer.
                return Controls.Grid()
                    .Columns(GridLength.Star(1))
                    .Rows(GridLength.Star(1))
                    .RowGap(1)
                    .WithPadding(1, 0, 1, 0)
                    .WithVerticalAlignment(VerticalAlignment.Fill)
                    .WithAlignment(HorizontalAlignment.Stretch)
                    .Place(NetGraph(), 0, 0)
                    .Build();

            case DisplayMode.Compact:
                // Dual-series waveform + a condensed stat line. No sparkline/footer.
                return Controls.Grid()
                    .Columns(GridLength.Star(1))
                    .Rows(GridLength.Star(1), GridLength.Auto())
                    .RowGap(1)
                    .WithPadding(1, 0, 1, 0)
                    .WithVerticalAlignment(VerticalAlignment.Fill)
                    .WithAlignment(HorizontalAlignment.Stretch)
                    .Place(NetGraph(), 0, 0)
                    .Place(Stats(CompactStatLines()), 1, 0)
                    .Build();

            case DisplayMode.Hero:
            default:
                // Full layout: the dual-flow waveform floats CENTRED (a flexible spacer above and
                // below), with the stat panel pinned at the bottom. Keybinding hints live on the
                // desktop's bottom status bar, not in-window.
                return Controls.Grid()
                    .Columns(GridLength.Star(1))
                    .Rows(GridLength.Star(1), GridLength.Auto(), GridLength.Star(1), GridLength.Auto())
                    .RowGap(1)
                    .WithPadding(1, 0, 1, 0)
                    .WithVerticalAlignment(VerticalAlignment.Fill)
                    .WithAlignment(HorizontalAlignment.Stretch)
                    // row 0: flexible top spacer (empty)
                    .Place(NetGraph(), 1, 0)                 // row 1: the graph (Auto = its own height)
                                                             // row 2: flexible bottom spacer (empty)
                    .Place(Stats(BuildStatLines()), 3, 0)    // row 3: stats pinned at bottom
                    .Build();
        }
    }

    /// <summary>
    /// Reflows the window content in place to <paramref name="mode"/> by clearing the window's
    /// controls and re-adding a freshly-built root. The window shell (and its async feed thread)
    /// is preserved; the feed re-finds controls by name after the swap. Re-entrant-safe.
    /// </summary>
    /// <summary>
    /// Switches the display mode and rebuilds the content for it. When <paramref name="applyPlacement"/>
    /// is true (a manual `m` cycle) the window is also resized to the mode's placement; when false (the
    /// mode was derived from a resize that already sized the window) the content is just rebuilt to fit.
    /// </summary>
    private void SwitchMode(DisplayMode mode, bool applyPlacement)
    {
        if (_window is null || mode == _mode || _rebuilding)
            return;

        _rebuilding = true;
        try
        {
            _mode = mode;
            _window.ClearControls();
            _window.AddControl(BuildContentFor(_mode));
            if (applyPlacement)
                _window.Placement = PlacementFor(_mode);
        }
        finally
        {
            _rebuilding = false;
        }
    }

    // Each display mode gets a placement sized to its content: the full monitor is large and centred;
    // the smaller modes shrink and anchor so they read like a compact widget / status strip.
    private static SharpConsoleUI.Layout.Placement PlacementFor(DisplayMode mode) => mode switch
    {
        DisplayMode.Tiny => SharpConsoleUI.Layout.Placement.Center(48, 3),  // slim strip, centred
        DisplayMode.Mini => SharpConsoleUI.Layout.Placement.Center(
            SharpConsoleUI.Layout.SizePreset.Small),                        // compact graphs
        DisplayMode.Compact => SharpConsoleUI.Layout.Placement.Center(
            SharpConsoleUI.Layout.SizePreset.Medium),
        _ => SharpConsoleUI.Layout.Placement.Center(
            SharpConsoleUI.Layout.SizePreset.Large),                        // hero: the centrepiece
    };

    private static DisplayMode NextMode(DisplayMode mode) => mode switch
    {
        DisplayMode.Hero => DisplayMode.Compact,
        DisplayMode.Compact => DisplayMode.Mini,
        DisplayMode.Mini => DisplayMode.Tiny,
        _ => DisplayMode.Hero,
    };

    private void OnWindowResized(object? sender, SharpConsoleUI.Helpers.Size size)
    {
        if (_window is null)
            return;

        // The framework has already re-resolved the window's placement against the new desktop, so
        // _window.Width/Height are current. Pick the mode from the WINDOW's actual size (not the
        // desktop) — the content adapts to the window it's really in — and rebuild content only (the
        // window is already sized; don't re-place it and fight the framework's resize).
        var newMode = DisplayModeResolver.Resolve(_window.Width, _window.Height);
        if (newMode != _mode)
            SwitchMode(newMode, applyPlacement: false);
    }

    /// <summary>
    /// Async feed: every <see cref="_intervalMs"/> ms takes a sample, records it in state,
    /// pushes both series into the dual-series graph + sparkline, refreshes the stat markup,
    /// and drives the active border color from the faster of the two rates.
    /// </summary>
    private async Task UpdateLoopAsync(Window window, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(_intervalMs, ct);
            }
            catch (OperationCanceledException)
            {
                break;
            }

            var s = _sampler.Sample();
            _state.Add(s);
            _state.InterfaceName = _sampler.InterfaceName;

            // Bidirectional sparkline: download upward (primary), upload downward (secondary), from the
            // full recent history. Rescale each side to its own rolling peak so both stay readable.
            var g = window.FindControl<ChartControl>("net");
            if (g != null)
            {
                double[] down = _state.DownHistory();
                double[] up = _state.UpHistory();
                g.Series[0].SetValues(down);
                g.Series[1].SetValues(up);
                g.YAxis.Max = Math.Max(down.DefaultIfEmpty(0).Max(), 1024);         // >= 1 KB/s floor
                g.LowerAxis.Max = Math.Max(up.DefaultIfEmpty(0).Max(), 1024);
                g.Invalidate(SharpConsoleUI.Invalidation.Repaint);
            }
            window.FindControl<SparklineControl>("spark")?.AddDataPoint(s.DownBytesPerSec);
            window.FindControl<MarkupControl>("stats")?.SetContent(CurrentStatLines());

            // ActiveBorderForegroundColor is a self-invalidating Window property setter;
            // per the MetricsWindow feed pattern it is safe to set from this thread.
            window.ActiveBorderForegroundColor =
                Format.SpeedColor(Math.Max(s.DownBytesPerSec, s.UpBytesPerSec), Palette.Current(_ws).Accent);
        }
    }

    private List<string> BuildStatLines()
    {
        var cur = _state.Current;
        Units u = _state.Units;
        var p = Palette.Current(_ws);
        string downHex = Palette.ToHex(p.Download);
        string upHex = Palette.ToHex(p.Upload);

        string down = Format.Scale(cur.DownBytesPerSec, u);
        string up = Format.Scale(cur.UpBytesPerSec, u);
        string peakDown = Format.Scale(_state.PeakDown, u);
        string peakUp = Format.Scale(_state.PeakUp, u);
        string totalDown = FormatTotalBytes(_state.TotalDownBytes);
        string totalUp = FormatTotalBytes(_state.TotalUpBytes);

        string downArrow = TrendArrow(cur.DownBytesPerSec, _state.PeakDown);
        string upArrow = TrendArrow(cur.UpBytesPerSec, _state.PeakUp);

        return new List<string>
        {
            $"[bold]↓[/] [{downHex}]{down,-12}[/] {downArrow}   " +
            $"[bold]↑[/] [{upHex}]{up,-12}[/] {upArrow}",
            $"[dim]peak[/]  ↓ {peakDown,-12} ↑ {peakUp,-12}",
            $"[dim]total[/] ↓ {totalDown,-12} ↑ {totalUp,-12}",
            $"[dim]iface[/] [cyan]{_state.InterfaceName}[/]   " +
            $"[dim]latency[/] [grey]— ms[/]   " +
            $"[dim]units[/] {(u == Units.Bits ? "bits" : "bytes")}   " +
            $"[dim]interval[/] {_intervalMs} ms",
        };
    }

    /// <summary>Condensed stat block for Compact mode: current ↓/↑ + peaks + totals (no footer).</summary>
    private List<string> CompactStatLines()
    {
        var cur = _state.Current;
        Units u = _state.Units;
        var p = Palette.Current(_ws);
        string downHex = Palette.ToHex(p.Download);
        string upHex = Palette.ToHex(p.Upload);

        string down = Format.Scale(cur.DownBytesPerSec, u);
        string up = Format.Scale(cur.UpBytesPerSec, u);
        string peakDown = Format.Scale(_state.PeakDown, u);
        string peakUp = Format.Scale(_state.PeakUp, u);
        string totalDown = FormatTotalBytes(_state.TotalDownBytes);
        string totalUp = FormatTotalBytes(_state.TotalUpBytes);

        return new List<string>
        {
            $"[bold]↓[/] [{downHex}]{down,-12}[/] [bold]↑[/] [{upHex}]{up,-12}[/] " +
            $"[dim]peak[/] ↓ {peakDown,-10} ↑ {peakUp,-10} " +
            $"[dim]total[/] ↓ {totalDown,-9} ↑ {totalUp,-9}",
        };
    }

    /// <summary>Single-line stat for Tiny mode: ↓ &lt;down&gt;  ↑ &lt;up&gt;.</summary>
    private List<string> TinyStatLines()
    {
        var cur = _state.Current;
        Units u = _state.Units;
        var p = Palette.Current(_ws);
        string downHex = Palette.ToHex(p.Download);
        string upHex = Palette.ToHex(p.Upload);

        string down = Format.Scale(cur.DownBytesPerSec, u);
        string up = Format.Scale(cur.UpBytesPerSec, u);

        return new List<string>
        {
            $"[bold]↓[/] [{downHex}]{down}[/]  [bold]↑[/] [{upHex}]{up}[/]",
        };
    }

    /// <summary>Formats a color as a "#RRGGBB" markup-color string.</summary>

    private static string TrendArrow(double value, double peak)
    {
        if (value <= 0)
            return "[grey]·[/]";
        if (peak > 0 && value >= peak * 0.9)
            return "[red]▲[/]";
        if (value >= peak * 0.5)
            return "[yellow]▴[/]";
        return "[green]▾[/]";
    }

    private static string FormatTotalBytes(double bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes < 0 ? 0 : bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return $"{v:0.0} {units[i]}";
    }

    // ── Hint actions ────────────────────────────────────────────────────────────────
    // Each maps to a bottom-bar hint AND a global keyboard shortcut (RegisterShortcuts); the
    // clickable Program.cs hints and the global keys both route through these, so key + click
    // share ONE path.

    /// <summary>Shuts the window system down (q / Ctrl+C).</summary>
    public void Quit() => _ws.Shutdown(0);

    /// <summary>Resets the peak/total counters and refreshes the stat panel (r).</summary>
    public void ResetPeaks()
    {
        _state.ResetPeaks();
        RefreshStats();
    }

    /// <summary>Toggles between bytes/sec and bits/sec display (b).</summary>
    public void ToggleUnits()
    {
        _state.Units = _state.Units == Units.Bytes ? Units.Bits : Units.Bytes;
        RefreshStats();
    }

    /// <summary>Increases the sampling interval by one step, clamped to range (+).</summary>
    public void IncreaseInterval()
    {
        _intervalMs = Math.Clamp(_intervalMs + IntervalStepMs, MinIntervalMs, MaxIntervalMs);
        RefreshStats();
    }

    /// <summary>Decreases the sampling interval by one step, clamped to range (-).</summary>
    public void DecreaseInterval()
    {
        _intervalMs = Math.Clamp(_intervalMs - IntervalStepMs, MinIntervalMs, MaxIntervalMs);
        RefreshStats();
    }

    /// <summary>Cycles the display mode (Hero → Compact → Mini → Tiny → Hero) and resizes to match (m).</summary>
    public void CycleMode() => SwitchMode(NextMode(_mode), applyPlacement: true);

    /// <summary>Opens the theme picker portal (t).</summary>
    public void OpenThemePicker() => ThemePortal.Open(_ws);

    /// <summary>Opens the desktop-background picker portal (g).</summary>
    public void OpenBackgroundPicker() => BackgroundPortal.Open(_ws);

    /// <summary>Opens the connections portal (n).</summary>
    public void OpenConnections() => ConnectionsPortal.Open(_ws);

    /// <summary>Opens the interface-picker portal (i): choose the monitored interface.</summary>
    public void OpenInterfacePicker() => InterfacePortal.Open(_ws, _sampler,
        onSelected: () => { _state.ResetPeaks(); _state.InterfaceName = _sampler.InterfaceName; RefreshStats(); });

    /// <summary>The stat lines appropriate for the current display mode.</summary>
    private List<string> CurrentStatLines() => _mode switch
    {
        DisplayMode.Tiny => TinyStatLines(),
        DisplayMode.Compact => CompactStatLines(),
        _ => BuildStatLines(), // Hero (Mini has no stats control, so this is harmless there)
    };

    private void RefreshStats()
    {
        _window?.FindControl<MarkupControl>("stats")?.SetContent(CurrentStatLines());
    }
}
