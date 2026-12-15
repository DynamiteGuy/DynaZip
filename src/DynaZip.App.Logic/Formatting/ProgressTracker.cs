using System.Diagnostics;
using DynaZip.Core.Model;

namespace DynaZip.App.Logic.Formatting;

/// <summary>Turns a stream of progress reports into percent, speed and time left.</summary>
public sealed class ProgressTracker
{
    private static readonly TimeSpan Window = TimeSpan.FromSeconds(3);
    private readonly Queue<(TimeSpan Time, long Bytes)> _samples = new();
    private readonly Func<TimeSpan> _clock;

    public ProgressTracker()
        : this(Stopwatch.StartNew())
    {
    }

    private ProgressTracker(Stopwatch stopwatch)
        : this(() => stopwatch.Elapsed)
    {
    }

    /// <summary>For tests: supply the clock.</summary>
    internal ProgressTracker(Func<TimeSpan> clock) => _clock = clock;

    public double? Fraction { get; private set; }

    /// <summary>Bytes per second over the last few seconds.</summary>
    public double BytesPerSecond { get; private set; }

    public TimeSpan? TimeLeft { get; private set; }

    public void Report(OperationProgress progress)
    {
        var now = _clock();
        _samples.Enqueue((now, progress.BytesProcessed));
        while (_samples.Count > 2 && now - _samples.Peek().Time > Window) _samples.Dequeue();

        Fraction = progress.Fraction;
        var (firstTime, firstBytes) = _samples.Peek();
        double seconds = (now - firstTime).TotalSeconds;
        BytesPerSecond = seconds >= 0.25 ? Math.Max(0, (progress.BytesProcessed - firstBytes) / seconds) : BytesPerSecond;

        long remaining = progress.BytesTotal - progress.BytesProcessed;
        TimeLeft = BytesPerSecond > 0 && remaining >= 0 && progress.BytesTotal > 0
            ? TimeSpan.FromSeconds(remaining / BytesPerSecond)
            : null;
    }

    /// <summary>"42% · 18.3 MB/s · 12 s left", leaving out what is not known yet.</summary>
    public string Describe()
    {
        var parts = new List<string>(3);
        if (Fraction is { } f) parts.Add($"{(int)(f * 100)}%");
        string speed = SizeText.Speed(BytesPerSecond);
        if (speed.Length > 0) parts.Add(speed);
        if (TimeLeft is { } left) parts.Add(SizeText.Duration(left) + " left");
        return string.Join(" · ", parts);
    }
}
