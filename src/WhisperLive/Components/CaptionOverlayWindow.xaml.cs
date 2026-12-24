using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using WhisperLive.Helpers;
using WhisperLive.Infrastructure;
using WhisperLive.Models;
using WhisperLive.Services.Audio;
using Windows.Graphics;

namespace WhisperLive.Components;

/// <summary>
/// Film-style subtitle box: only the translation, a few lines, hidden during silence.
/// Timing lives in <see cref="CaptionPacer"/>; this class feeds it and draws the result.
/// </summary>
public sealed partial class CaptionOverlayWindow : Window
{
    // Window metrics follow the font size, so a full line always fits.
    private const double WidthPerFontUnit = 820 / 28.0;
    private const double LineHeightPerFontUnit = 40 / 28.0;
    private const double VerticalPaddingDip = 48; // 8 above the text + 40 for the controls strip
    private const double DefaultFontSize = 28;
    private const double MinFontSize = 16;
    private const double MaxFontSize = 120;
    private const double FontStep = 2;
    private const double MaxScreenFraction = 0.96;
    private const int BottomMarginDip = 16;
    // A translation this late would hold back every later line, so show the original.
    private const double TranslationTimeoutSeconds = 4;
    private static readonly CaptionLine WaitingLine = new(-1, "Aguardando fala…", false);

    private const double ReadOpacity = 0.65;
    private const double ScrollSeconds = 0.4;
    private const double WordFadeSeconds = 0.3;
    private const double WordStaggerSeconds = 0.05;
    // Runs even when Windows animations are off: here motion shows what is new to read.

    private const int DWMWA_WINDOW_CORNER_PREFERENCE = 33;
    private const int DWMWCP_DONOTROUND = 1;
    private const int DWMWA_BORDER_COLOR = 34;
    private const int DWMWA_COLOR_NONE = unchecked((int)0xFFFFFFFE);

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr hwnd);

    private readonly CaptionPacer _pacer = new();
    private readonly Queue<(TranslatedSegmentView View, double AddedAt)> _pending = new();
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly IntPtr _hwnd;
    private readonly IRecordingManager _manager;
    private double _dragStartX;
    private double _dragStartY;
    private bool _dismissed;
    private bool _pointerOver;
    private double _fontSize = LoadNumber(FontSizeFile, DefaultFontSize, MinFontSize, MaxFontSize);
    private readonly List<LineVisual> _lines = [];
    private double _hideAt = double.PositiveInfinity;

    private sealed record LineVisual(CaptionLine Line, FrameworkElement Root, TranslateTransform Position);

    // Kept apart from settings.json: the pages hold their own copies of it and would overwrite this.
    private const string FontSizeFile = "caption-font-size.txt";
    private const string LineCountFile = "caption-lines.txt";
    private const string MonitorFile = "caption-monitor.txt";
    private const string EnabledFile = "caption-enabled.txt";

    private const double PreviewSeconds = 8;
    private const double MonitorPollSeconds = 2;
    private double _previewUntil = double.NegativeInfinity;
    private double _nextMonitorPoll;
    private string? _preferredMonitorId = LoadText(MonitorFile);

    /// <summary>Raised when the size, line count, or set of screens changes.</summary>
    public event EventHandler? LayoutChanged;

    public IReadOnlyList<MonitorInfo> Monitors { get; private set; } = [];

    /// <summary>The chosen screen while it is connected; the primary one otherwise.</summary>
    public MonitorInfo? CurrentMonitor =>
        Monitors.FirstOrDefault(m => m.Id == _preferredMonitorId)
        ?? Monitors.FirstOrDefault(m => m.IsPrimary)
        ?? Monitors.FirstOrDefault();

    /// <summary>False when captions should appear only in the main window.</summary>
    public bool IsEnabled { get; private set; } = LoadText(EnabledFile) != "false";

    public string FontSizeText => EffectiveFontSize.ToString("0");
    public string LineCountText => $"{_pacer.MaxLines} linhas";

    private static string SettingPath(string file) => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "whisper.live", file);

    /// <summary>True when the user closed it, as opposed to being hidden during silence.</summary>
    public bool IsDismissed => _dismissed && IsEnabled;

    /// <summary>Raised when the user dismisses the overlay via the close button.</summary>
    public event EventHandler? Hidden;

    public CaptionOverlayWindow()
    {
        InitializeComponent();
        _hwnd = WinRT.Interop.WindowNative.GetWindowHandle(this);
        ((FrameworkElement)Content).RequestedTheme = ElementTheme.Dark;
        _pacer.MaxLines = (int)LoadNumber(
            LineCountFile, CaptionPacer.DefaultLines, CaptionPacer.FewestLines, CaptionPacer.MostLines);
        SystemBackdrop = new TransparentBackdrop(_hwnd);
        ConfigureWindow();

        var allSegments = ((App)Application.Current).TranscriptViewModel.Segments;
        allSegments.CollectionChanged += OnSegmentsChanged;

        _manager = ((App)Application.Current).RecordingManager;
        _manager.StateChanged += OnManagerStateChanged;

        _timer.Tick += OnTick;
        _timer.Start();

        Closed += (_, _) =>
        {
            _timer.Stop();
            allSegments.CollectionChanged -= OnSegmentsChanged;
            _manager.StateChanged -= OnManagerStateChanged;
        };
    }

    /// <summary>Shows the overlay without taking focus from the meeting window.</summary>
    public void ShowOverlay()
    {
        _dismissed = false;
        if (!IsEnabled) return;
        _pointerOver = false; // hiding under the pointer raises no PointerExited
        Render(_pacer.Visible.Count > 0 ? _pacer.Visible : [WaitingLine]);
    }

    private void OnManagerStateChanged(object? sender, RecordingState state) =>
        DispatcherQueue.TryEnqueue(() =>
            OverlayPauseIcon.Glyph = state == RecordingState.Paused ? "\uE768" : "\uE769");

    private void OnSegmentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _pending.Clear();
            _pacer.Clear();
        }
        else if (e.Action == NotifyCollectionChangedAction.Add && e.NewItems is { } added)
        {
            foreach (TranslatedSegmentView item in added)
                _pending.Enqueue((item, _clock.Elapsed.TotalSeconds));
        }
    }

    private void OnTick(object? sender, object e)
    {
        var now = _clock.Elapsed.TotalSeconds;

        // Release segments strictly in order, each once its translation is settled.
        while (_pending.TryPeek(out var next)
            && (next.View.State != TranslationSegmentState.Provisional
                || now - next.AddedAt >= TranslationTimeoutSeconds))
        {
            _pending.Dequeue();
            _pacer.Enqueue(next.View.HasTranslation ? next.View.TranslatedText! : next.View.OriginalText);
        }

        PollMonitors(now);
        if (!double.IsNegativeInfinity(_previewUntil)) EndPreviewIfDue(now);

        if (now >= _hideAt)
        {
            _hideAt = double.PositiveInfinity;
            AppWindow.Hide();
        }

        if (_pacer.Tick(now) && IsEnabled && !_dismissed && _manager.State != RecordingState.Idle)
            Render(_pacer.Visible);
    }

    /// <summary>Scrolls to the given lines: old ones leave upwards, new ones fade in word by word.</summary>
    private void Render(IReadOnlyList<CaptionLine> lines)
    {
        // While the pointer is on the box the user is adjusting it: keep the last text as a preview.
        if (lines.Count == 0 && _pointerOver) return;

        _hideAt = lines.Count == 0
            ? _clock.Elapsed.TotalSeconds + ScrollSeconds : double.PositiveInfinity;

        var wanted = lines.Select(l => l.Id).ToHashSet();
        var leaving = _lines.Where(v => !wanted.Contains(v.Line.Id)).ToList();
        var known = _lines.Select(v => v.Line.Id).ToHashSet();
        var added = lines.Count(l => !known.Contains(l.Id));
        var lineHeight = EffectiveFontSize * LineHeightPerFontUnit;

        foreach (var visual in leaving)
        {
            _lines.Remove(visual);
            var root = visual.Root;
            var y = lines.Count == 0 ? visual.Position.Y : visual.Position.Y - added * lineHeight;
            Animate(visual, y, 0, () => LinesPanel.Children.Remove(root));
        }

        var newWords = 0;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            var y = -(lines.Count - 1 - i) * lineHeight;
            var visual = _lines.FirstOrDefault(v => v.Line.Id == line.Id);
            if (visual is null)
            {
                visual = CreateLine(line, y + added * lineHeight, ref newWords);
                _lines.Add(visual);
                LinesPanel.Children.Add(visual.Root);
            }
            Animate(visual, y, line.IsRead ? ReadOpacity : 1);
        }

        FitWindow();
        if (lines.Count > 0 && !AppWindow.IsVisible) AppWindow.Show(false);
    }

    private static void Animate(LineVisual visual, double y, double opacity, Action? done = null)
    {
        var duration = TimeSpan.FromSeconds(ScrollSeconds);
        var story = new Storyboard();
        AddAnimation(story, visual.Position, "Y", y, duration);
        AddAnimation(story, visual.Root, "Opacity", opacity, duration);
        if (done is not null) story.Completed += (_, _) => done();
        story.Begin();
    }

    private static void AddAnimation(
        Storyboard story, DependencyObject target, string property, double to, TimeSpan duration, TimeSpan delay = default)
    {
        var animation = new DoubleAnimation
        {
            To = to,
            Duration = duration,
            BeginTime = delay,
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseInOut },
        };
        Storyboard.SetTarget(animation, target);
        Storyboard.SetTargetProperty(animation, property);
        story.Children.Add(animation);
    }

    /// <summary>
    /// One centred line. Each word appears slightly after the previous one, which leads the eye
    /// to the new text; <paramref name="wordIndex"/> carries that order across lines.
    /// </summary>
    private LineVisual CreateLine(CaptionLine line, double startY, ref int wordIndex, bool animate = true)
    {
        var position = new TranslateTransform { Y = startY };
        var root = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Height = EffectiveFontSize * LineHeightPerFontUnit,
            Spacing = EffectiveFontSize * 0.27,
            RenderTransform = position,
        };
        AutomationProperties.SetName(root, line.Text);

        var story = new Storyboard();
        foreach (var word in line.Text.Split(' '))
        {
            var element = CreateWord(word);
            root.Children.Add(element);
            if (!animate) continue;
            element.Opacity = 0;
            AddAnimation(story, element, "Opacity", 1, TimeSpan.FromSeconds(WordFadeSeconds),
                TimeSpan.FromSeconds(wordIndex++ * WordStaggerSeconds));
        }
        story.Begin();
        return new LineVisual(line, root, position);
    }

    /// <summary>Yellow text over black copies shifted in eight directions, i.e. a film outline.</summary>
    private Grid CreateWord(string word)
    {
        var outline = EffectiveFontSize * 0.065;
        var grid = new Grid();
        for (var i = 0; i < 8; i++)
        {
            var angle = i * Math.PI / 4;
            var shadow = CreateText(word, Colors.Black);
            shadow.RenderTransform = new TranslateTransform
            {
                X = Math.Cos(angle) * outline,
                Y = Math.Sin(angle) * outline,
            };
            AutomationProperties.SetAccessibilityView(shadow, AccessibilityView.Raw);
            grid.Children.Add(shadow);
        }
        grid.Children.Add(CreateText(word, ColorHelper.FromArgb(255, 255, 225, 0)));
        return grid;
    }

    private TextBlock CreateText(string text, Windows.UI.Color color) => new()
    {
        Text = text,
        LineHeight = EffectiveFontSize * LineHeightPerFontUnit,
        FontSize = EffectiveFontSize,
        FontWeight = FontWeights.SemiBold,
        Foreground = new SolidColorBrush(color),
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.NoWrap,
    };

    private double Scale => GetDpiForWindow(_hwnd) / 96.0;

    /// <summary>Chosen size, limited so full lines, and all of them, fit the screen the captions are on.</summary>
    private double EffectiveFontSize
    {
        get
        {
            var area = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea;
            var widest = Math.Floor(area.Width * MaxScreenFraction / Scale / WidthPerFontUnit);
            var tallest = Math.Floor((area.Height * MaxScreenFraction / Scale - VerticalPaddingDip)
                / (_pacer.MaxLines * LineHeightPerFontUnit));
            return Math.Max(MinFontSize, Math.Min(_fontSize, Math.Min(widest, tallest)));
        }
    }

    private static double LoadNumber(string file, double fallback, double min, double max) =>
        double.TryParse(LoadText(file), NumberStyles.Float, CultureInfo.InvariantCulture, out var value)
            ? Math.Clamp(value, min, max) : fallback;

    private static void SaveNumber(string file, double value) =>
        SaveText(file, value.ToString(CultureInfo.InvariantCulture));

    private static string? LoadText(string file)
    {
        try
        {
            var path = SettingPath(file);
            return File.Exists(path) ? File.ReadAllText(path).Trim() : null;
        }
        catch (Exception ex) { AppLogger.Warning(ex, "Failed to load {File}", file); }
        return null;
    }

    private static void SaveText(string file, string value)
    {
        try
        {
            var path = SettingPath(file);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, value);
        }
        catch (Exception ex) { AppLogger.Warning(ex, "Failed to save {File}", file); }
    }

    private void ChangeFontSize(double delta)
    {
        // Start from the effective size so "smaller" responds at once when the screen limit applies.
        _fontSize = Math.Clamp(EffectiveFontSize + delta, MinFontSize, MaxFontSize);
        _fontSize = EffectiveFontSize;
        SaveNumber(FontSizeFile, _fontSize);
        Redraw();
    }

    private void ChangeLineCount(int delta)
    {
        _pacer.MaxLines += delta;
        SaveNumber(LineCountFile, _pacer.MaxLines);
        Redraw();
    }

    private void UpdateLabels()
    {
        FontSizeLabel.Text = FontSizeText;
        LineCountLabel.Text = LineCountText;
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies a new size or line count without replaying the entrance.</summary>
    private void Redraw()
    {
        UpdateLabels();
        var shown = _lines.Select(v => v.Line).TakeLast(_pacer.MaxLines).ToList();
        LinesPanel.Children.Clear();
        _lines.Clear();
        var lineHeight = EffectiveFontSize * LineHeightPerFontUnit;
        for (var i = 0; i < shown.Count; i++)
        {
            var read = _pacer.Visible.Any(l => l.Id == shown[i].Id && l.IsRead);
            var wordIndex = 0;
            var visual = CreateLine(shown[i], -(shown.Count - 1 - i) * lineHeight, ref wordIndex, animate: false);
            visual.Root.Opacity = read ? ReadOpacity : 1;
            _lines.Add(visual);
            LinesPanel.Children.Add(visual.Root);
        }
        FitWindow();
    }

    private void OnFewerLinesClicked(object sender, RoutedEventArgs e) => ChangeLineCount(-1);

    private void OnMoreLinesClicked(object sender, RoutedEventArgs e) => ChangeLineCount(1);

    private void OnSmallerClicked(object sender, RoutedEventArgs e) => ChangeFontSize(-FontStep);

    private void OnLargerClicked(object sender, RoutedEventArgs e) => ChangeFontSize(FontStep);

    private void OnPointerWheelChanged(object sender, PointerRoutedEventArgs e)
    {
        var delta = e.GetCurrentPoint(RootGrid).Properties.MouseWheelDelta;
        if (delta != 0) ChangeFontSize(delta > 0 ? FontStep : -FontStep);
        e.Handled = true;
    }

    private SizeInt32 WindowSize => new(
        (int)Math.Ceiling(EffectiveFontSize * WidthPerFontUnit * Scale),
        (int)Math.Ceiling((_pacer.MaxLines * EffectiveFontSize * LineHeightPerFontUnit + VerticalPaddingDip) * Scale));

    /// <summary>
    /// Always tall enough for every line (the spare area is transparent), so the window never
    /// resizes while text scrolls. Font changes keep the bottom edge and centre fixed.
    /// </summary>
    private void FitWindow()
    {
        var target = WindowSize;
        var pos = AppWindow.Position;
        var size = AppWindow.Size;
        if (size.Width == target.Width && size.Height == target.Height) return;
        var top = DisplayArea.GetFromWindowId(AppWindow.Id, DisplayAreaFallback.Nearest).WorkArea.Y;
        AppWindow.MoveAndResize(new RectInt32(
            pos.X + (size.Width - target.Width) / 2,
            Math.Max(top, pos.Y + size.Height - target.Height),
            target.Width, target.Height));
    }

    private void ConfigureWindow()
    {
        var presenter = OverlappedPresenter.CreateForToolWindow();
        presenter.IsResizable = false;
        presenter.IsMaximizable = false;
        presenter.IsMinimizable = false;
        presenter.IsAlwaysOnTop = true;
        presenter.SetBorderAndTitleBar(false, false);
        AppWindow.SetPresenter(presenter);
        AppWindow.IsShownInSwitchers = false;

        // No rounded frame or border: only the text should be visible.
        int corners = DWMWCP_DONOTROUND;
        DwmSetWindowAttribute(_hwnd, DWMWA_WINDOW_CORNER_PREFERENCE, ref corners, sizeof(int));
        int border = DWMWA_COLOR_NONE;
        DwmSetWindowAttribute(_hwnd, DWMWA_BORDER_COLOR, ref border, sizeof(int));

        Monitors = MonitorList.Get();
        PlaceOnMonitor();
    }

    /// <summary>Puts the captions at the bottom centre of the current screen.</summary>
    private void PlaceOnMonitor()
    {
        if (CurrentMonitor is not { } monitor) return;
        var area = monitor.WorkArea;
        // Arrive first: size and scale depend on the screen the window is on.
        AppWindow.Move(new PointInt32(area.X + area.Width / 4, area.Y + area.Height / 4));
        var size = WindowSize;
        AppWindow.MoveAndResize(new RectInt32(
            area.X + (area.Width - size.Width) / 2,
            area.Y + area.Height - size.Height - (int)(BottomMarginDip * Scale), size.Width, size.Height));
        Redraw();
    }

    public void SelectMonitor(string id)
    {
        _preferredMonitorId = id;
        SaveText(MonitorFile, id);
        SetEnabled(true);
        PlaceOnMonitor();
        ShowPreview();
    }

    /// <summary>Turns the on-screen captions off; the transcript page keeps working.</summary>
    public void Disable()
    {
        SetEnabled(false);
        _previewUntil = double.NegativeInfinity;
        _hideAt = double.PositiveInfinity;
        _pointerOver = false;
        AppWindow.Hide();
        _lines.Clear();
        LinesPanel.Children.Clear();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetEnabled(bool enabled)
    {
        if (enabled && !IsEnabled) _dismissed = false;
        IsEnabled = enabled;
        SaveText(EnabledFile, enabled ? "true" : "false");
    }

    public void StepFontSize(int direction)
    {
        ChangeFontSize(direction * FontStep);
        ShowPreview();
    }

    public void StepLineCount(int direction)
    {
        ChangeLineCount(direction);
        ShowPreview();
    }

    /// <summary>Shows sample lines for a few seconds, unless real captions are on screen.</summary>
    public void ShowPreview()
    {
        if (!IsEnabled) return;
        if (_pacer.Visible.Count > 0 && !_dismissed && _manager.State != RecordingState.Idle)
        {
            Render(_pacer.Visible);
            return;
        }
        _previewUntil = _clock.Elapsed.TotalSeconds + PreviewSeconds;
        Render(Enumerable.Range(1, _pacer.MaxLines)
            .Select(i => new CaptionLine(-100 - i, $"Legenda de teste, linha {i}", false))
            .ToList());
    }

    private void EndPreviewIfDue(double now)
    {
        if (now < _previewUntil) return;
        _previewUntil = double.NegativeInfinity;
        if (_lines.All(v => v.Line.Id > -100)) return; // real captions already took over
        var live = !_dismissed && _manager.State != RecordingState.Idle;
        Render(!live ? [] : _pacer.Visible.Count > 0 ? _pacer.Visible : [WaitingLine]);
    }

    /// <summary>Follows screens being connected, removed, or resized (e.g. a wireless TV).</summary>
    private void PollMonitors(double now)
    {
        if (now < _nextMonitorPoll) return;
        _nextMonitorPoll = now + MonitorPollSeconds;
        var monitors = MonitorList.Get();
        if (monitors.SequenceEqual(Monitors)) return;
        var before = CurrentMonitor;
        Monitors = monitors;
        if (CurrentMonitor != before) PlaceOnMonitor();
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnCloseClicked(object sender, RoutedEventArgs e)
    {
        _dismissed = true;
        AppWindow.Hide();
        Hidden?.Invoke(this, EventArgs.Empty);
    }

    private void OnOverlayPauseClicked(object sender, RoutedEventArgs e)
    {
        if (_manager.State == RecordingState.Paused)
            _ = _manager.ResumeAsync();
        else if (_manager.State == RecordingState.Recording)
            _ = _manager.PauseAsync();
    }

    private void OnPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        _pointerOver = true;
        UpdateLabels();
        TopBar.Opacity = 1;
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e)
    {
        _pointerOver = false;
        TopBar.Opacity = 0;
        // Captions that expired while the pointer was here can go now.
        if (_pacer.Visible.Count == 0 && _lines.All(v => v.Line.Id != WaitingLine.Id))
            Render(_pacer.Visible);
    }

    private void OnManipulationStarted(object sender, ManipulationStartedRoutedEventArgs e)
    {
        var pos = AppWindow.Position;
        _dragStartX = pos.X;
        _dragStartY = pos.Y;
    }

    private void OnManipulationDelta(object sender, ManipulationDeltaRoutedEventArgs e)
    {
        var scale = Scale;
        AppWindow.Move(new PointInt32(
            (int)(_dragStartX + e.Cumulative.Translation.X * scale),
            (int)(_dragStartY + e.Cumulative.Translation.Y * scale)));
    }
}
