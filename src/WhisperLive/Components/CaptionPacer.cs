using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace WhisperLive.Components;

/// <summary>A caption line on screen; <paramref name="IsRead"/> lines are drawn dimmed.</summary>
public sealed record CaptionLine(int Id, string Text, bool IsRead);

/// <summary>
/// Film-style caption pacing: at most <see cref="MaxLines"/> lines on screen, wrapped once
/// and never re-flowed. A line leaves only when a new one needs its place and the viewer
/// has had time to read it. Has no UI dependency; the caller supplies the clock (seconds).
/// </summary>
public sealed class CaptionPacer
{
    public const int FewestLines = 2;
    public const int MostLines = 10;
    public const int DefaultLines = 3;
    public const int MaxLineChars = 46;

    private const double BaseCharsPerSecond = 20;
    private const double MinReadSeconds = 1.0;
    // Longer than the gap between 5 s audio chunks, so captions do not blink mid-speech.
    private const double LingerSeconds = 5;
    // Far behind live speech: allow one early eviction at a time.
    private const int HurryBacklog = 6;
    private const double HurryMinSeconds = 1.0;

    private sealed record Line(int Id, string Text, double ShownAt, double ReadDoneAt)
    {
        public bool IsRead { get; set; }
    }

    private readonly Queue<string> _queue = new();
    private readonly List<Line> _visible = [];
    private double _lastHurriedAt = double.NegativeInfinity;
    private int _nextId;
    private int _maxLines = DefaultLines;

    /// <summary>Lines allowed on screen. Lowering it drops the oldest lines at once.</summary>
    public int MaxLines
    {
        get => _maxLines;
        set
        {
            _maxLines = Math.Clamp(value, FewestLines, MostLines);
            if (_visible.Count > _maxLines) _visible.RemoveRange(0, _visible.Count - _maxLines);
        }
    }

    public IReadOnlyList<CaptionLine> Visible =>
        _visible.Select(l => new CaptionLine(l.Id, l.Text, l.IsRead)).ToList();
    public int Backlog => _queue.Count;

    public void Clear()
    {
        _queue.Clear();
        _visible.Clear();
        _lastHurriedAt = double.NegativeInfinity;
    }

    public void Enqueue(string text)
    {
        foreach (var line in Wrap(text)) _queue.Enqueue(line);
    }

    /// <summary>Advances the captions; returns true when the visible lines changed.</summary>
    public bool Tick(double now)
    {
        var changed = false;
        while (_queue.Count > 0)
        {
            if (_visible.Count >= MaxLines)
            {
                var top = _visible[0];
                if (now < top.ReadDoneAt)
                {
                    var hurry = _queue.Count >= HurryBacklog
                        && now - top.ShownAt >= HurryMinSeconds
                        && now - _lastHurriedAt >= HurryMinSeconds;
                    if (!hurry) break;
                    _lastHurriedAt = now;
                }
                _visible.RemoveAt(0);
            }

            // Lines are read in order, so reading starts once the previous line is done.
            // Speed up gently as the backlog grows to stay close to live speech.
            var speed = BaseCharsPerSecond * (1 + 0.12 * Math.Min(_queue.Count - 1, 6));
            var text = _queue.Dequeue();
            var start = _visible.Count > 0 ? Math.Max(now, _visible[^1].ReadDoneAt) : now;
            _visible.Add(new Line(_nextId++, text, now, start + Math.Max(MinReadSeconds, text.Length / speed)));
            changed = true;
        }

        // Dim a line once there is something newer to read and its own reading time is over.
        // The newest group always stays bright.
        foreach (var line in _visible)
        {
            if (line.IsRead || line.ShownAt >= _visible[^1].ShownAt || now < line.ReadDoneAt) continue;
            line.IsRead = true;
            changed = true;
        }

        if (!changed && _queue.Count == 0 && _visible.Count > 0
            && now >= _visible[^1].ReadDoneAt + LingerSeconds)
        {
            _visible.Clear();
            changed = true;
        }
        return changed;
    }

    /// <summary>Wraps into the fewest lines, then evens out their lengths (no orphan words).</summary>
    public static IReadOnlyList<string> Wrap(string text)
    {
        text = Regex.Replace(text.Trim(), @"\s+", " ");
        text = Regex.Replace(text, @" ([?!.,;:])", "$1");
        if (text.Length == 0) return [];

        var best = WrapAt(text, MaxLineChars);
        for (var width = MaxLineChars - 1; width >= 10; width--)
        {
            var candidate = WrapAt(text, width);
            if (candidate.Count > best.Count) break;
            best = candidate;
        }
        return best;
    }

    private static List<string> WrapAt(string text, int width)
    {
        var lines = new List<string>();
        var current = "";
        foreach (var word in text.Split(' '))
        {
            if (current.Length > 0 && current.Length + 1 + word.Length > width)
            {
                lines.Add(current);
                current = word;
            }
            else current = current.Length == 0 ? word : $"{current} {word}";
        }
        lines.Add(current);
        return lines;
    }
}
