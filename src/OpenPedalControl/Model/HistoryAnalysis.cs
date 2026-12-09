using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace OpenPedalControl.Model;

public enum HistoryVerdict
{
    NotEnoughData,
    Good,
    /// <summary>The setting does not cover what the pedal does: raise it.</summary>
    TooSmall,
    /// <summary>The setting covers more than needed and costs usable travel: it can be lowered.</summary>
    LargerThanNeeded,
    /// <summary>Brake max force that is never reached in driving.</summary>
    TooHigh,
    /// <summary>Brake max force that keeps the output stuck at 100 %.</summary>
    TooLow,
}

/// <summary>A verdict on one setting, with a suggested value in the unit its editor shows.</summary>
public sealed class HistoryAdvice
{
    public HistoryAdvice(HistoryVerdict verdict, string text, double? suggested = null)
    {
        Verdict = verdict;
        Text = text;
        Suggested = suggested;
    }

    public HistoryVerdict Verdict { get; }
    public string Text { get; }
    public double? Suggested { get; }
}

/// <summary>The settings a history is checked against. Deadzones in percent, as stored in the profile.</summary>
public sealed class HistorySettings
{
    public double BottomDeadzone { get; set; }
    public double TopDeadzone { get; set; }

    /// <summary>The brake's upper limit is shown as "Max force" (100 minus the top deadzone).</summary>
    public bool UsesMaxForce { get; set; }

    /// <summary>Limits of the editors, so a suggestion can always be applied.</summary>
    public double BottomMaximum { get; set; } = 50;
    public double TopMinimum { get; set; }
    public double TopMaximum { get; set; } = 80;
}

public sealed class HistoryReport
{
    public double RecordedSeconds { get; internal set; }

    /// <summary>Share of the recorded time in which the game saw some input.</summary>
    public double PressedShare { get; internal set; }

    /// <summary>Share of the pressed time in which the game saw 100 %.</summary>
    public double SaturatedShare { get; internal set; }

    /// <summary>Highest reading, as a share of the calibrated travel (NaN without data).</summary>
    public double PeakInput { get; internal set; } = double.NaN;

    public int PressCount { get; internal set; }

    /// <summary>Highest level of the released pedal, as a share of the calibrated travel.</summary>
    public double RestLevel { get; internal set; } = double.NaN;
    public double RestSeconds { get; internal set; }

    /// <summary>Typical level of the fully pressed pedal (not the brake).</summary>
    public double FullLevel { get; internal set; } = double.NaN;

    /// <summary>Force of a hard brake application: 90 % of the brake applications stay below it.</summary>
    public double HardPress { get; internal set; } = double.NaN;

    public HistoryAdvice Bottom { get; internal set; } = new HistoryAdvice(HistoryVerdict.NotEnoughData, "");
    public HistoryAdvice Top { get; internal set; } = new HistoryAdvice(HistoryVerdict.NotEnoughData, "");
}

/// <summary>
/// Checks deadzones and brake max force against what the pedal really did. The input is a series of 100 ms buckets,
/// each with its lowest and highest reading as a share of the calibrated travel (0 released, 1 fully pressed,
/// deadzones not applied); NaN marks buckets without data.
/// </summary>
public static class HistoryAnalysis
{
    public const double BucketSeconds = InputHistory.BucketMilliseconds / 1000.0;

    // A pedal resting this long (and the 0.3 s trimmed at both ends) is considered released.
    private const int RestRunBuckets = 10, RestTrimBuckets = 3;
    private const int MinRestBuckets = 50;
    // A pedal held above FullZone for half a second is considered fully pressed.
    private const double FullZone = 0.75;
    private const int FullRunBuckets = 5, FullTrimBuckets = 2, MinFullRuns = 3;
    // Brake applications below 20 % are ignored when judging max force.
    private const double BrakeApplication = 0.20;
    private const int MinBrakeApplications = 5;
    // A deadzone is "larger than needed" only when it exceeds the suggestion by this many percent.
    private const double Slack = 3;

    public static HistoryReport Analyze(IReadOnlyList<float> low, IReadOnlyList<float> high, int count, HistorySettings settings)
    {
        (double bottomPct, double topPct) = CalibrationMath.ClampDeadzones(settings.BottomDeadzone, settings.TopDeadzone);
        double bottomEdge = bottomPct / 100, topEdge = 1 - topPct / 100;
        var report = new HistoryReport();

        int recorded = 0, pressed = 0, saturated = 0;
        double peak = double.NaN;
        for (int i = 0; i < count; i++)
        {
            float h = high[i];
            if (float.IsNaN(h)) continue;
            recorded++;
            if (double.IsNaN(peak) || h > peak) peak = h;
            if (h > bottomEdge)
            {
                pressed++;
                if (h >= topEdge) saturated++;
            }
        }
        report.RecordedSeconds = recorded * BucketSeconds;
        report.PressedShare = recorded == 0 ? 0 : pressed / (double)recorded;
        report.SaturatedShare = pressed == 0 ? 0 : saturated / (double)pressed;
        report.PeakInput = peak;

        List<double> peaks = PressPeaks(high, count, bottomEdge);
        report.PressCount = peaks.Count;

        report.Bottom = JudgeBottom(report, high, count, bottomPct, settings);
        report.Top = settings.UsesMaxForce
            ? JudgeMaxForce(report, peaks, topPct, settings)
            : JudgeTop(report, low, high, count, topPct, settings);
        return report;
    }

    /// <summary>Highest level of each press: from rising clearly out of the deadzone until falling back into it.</summary>
    private static List<double> PressPeaks(IReadOnlyList<float> high, int count, double bottomEdge)
    {
        double off = Math.Max(bottomEdge, 0.03), on = off + 0.05;
        var peaks = new List<double>();
        double peak = double.NaN;
        for (int i = 0; i < count; i++)
        {
            float h = high[i];
            bool inPress = !double.IsNaN(peak);
            if (inPress && (float.IsNaN(h) || h <= off))
            {
                peaks.Add(peak);
                peak = double.NaN;
            }
            else if (inPress)
            {
                peak = Math.Max(peak, h);
            }
            else if (!float.IsNaN(h) && h > on)
            {
                peak = h;
            }
        }
        if (!double.IsNaN(peak)) peaks.Add(peak);
        return peaks;
    }

    private static HistoryAdvice JudgeBottom(HistoryReport report, IReadOnlyList<float> high, int count, double bottomPct, HistorySettings settings)
    {
        // Released: a stretch of at least a second below a band just above the deadzone.
        double band = Math.Min(0.30, Math.Max(bottomPct / 100, 0.03) + 0.05);
        var levels = new Histogram(-0.10, 0.40, 0.001);
        int runStart = -1;
        for (int i = 0; i <= count; i++)
        {
            bool resting = i < count && !float.IsNaN(high[i]) && high[i] < band;
            if (resting)
            {
                if (runStart < 0) runStart = i;
                continue;
            }
            if (runStart >= 0 && i - runStart >= RestRunBuckets)
            {
                for (int j = runStart + RestTrimBuckets; j < i - RestTrimBuckets; j++) levels.Add(high[j]);
            }
            runStart = -1;
        }

        report.RestSeconds = levels.Count * BucketSeconds;
        if (levels.Count < MinRestBuckets)
            return new HistoryAdvice(HistoryVerdict.NotEnoughData, "Leave the pedal released for a few seconds while the app is open.");

        report.RestLevel = levels.Percentile(0.99);
        double rest = Math.Max(0, Math.Round(report.RestLevel * 100, 1));
        double suggested = Math.Min(Math.Max(1, Math.Ceiling(rest + 1 - 1e-6)), Math.Floor(settings.BottomMaximum));
        string restText = Percent(rest);
        if (rest > bottomPct + 0.05)
        {
            return new HistoryAdvice(HistoryVerdict.TooSmall,
                $"Released, the pedal still reaches {restText} of its travel, above the {Percent(bottomPct)} deadzone: " +
                $"the game sees a little input with your foot off. {Percent(suggested)} hides it.",
                suggested > bottomPct ? suggested : null);
        }
        if (bottomPct - suggested >= Slack)
        {
            return new HistoryAdvice(HistoryVerdict.LargerThanNeeded,
                $"Released, the pedal stays below {restText}. A {Percent(suggested)} deadzone is enough " +
                $"and gives back {Percent(bottomPct - suggested)} of travel.", suggested);
        }
        return new HistoryAdvice(HistoryVerdict.Good, $"Released, the pedal stays below {restText}, inside the {Percent(bottomPct)} deadzone.");
    }

    private static HistoryAdvice JudgeTop(HistoryReport report, IReadOnlyList<float> low, IReadOnlyList<float> high, int count,
        double topPct, HistorySettings settings)
    {
        // Fully pressed: held high for half a second. Its level is the low side of the hold, so that the output
        // stays at 100 % for the whole hold, not just at its peaks.
        var plateaus = new List<double>();
        var hold = new List<double>();
        int runStart = -1;
        for (int i = 0; i <= count; i++)
        {
            bool held = i < count && !float.IsNaN(high[i]) && high[i] >= FullZone;
            if (held)
            {
                if (runStart < 0) runStart = i;
                continue;
            }
            if (runStart >= 0 && i - runStart >= FullRunBuckets)
            {
                hold.Clear();
                for (int j = runStart + FullTrimBuckets; j < i - FullTrimBuckets; j++)
                    hold.Add(float.IsNaN(low[j]) ? high[j] : low[j]);
                plateaus.Add(PercentileOf(hold, 0.10));
            }
            runStart = -1;
        }

        if (plateaus.Count < MinFullRuns)
            return new HistoryAdvice(HistoryVerdict.NotEnoughData, "Press the pedal fully a few times and hold it there for a moment.");

        report.FullLevel = PercentileOf(plateaus, 0.5);
        double full = Math.Round(report.FullLevel * 100, 1);
        double suggested = Math.Min(Math.Max(settings.TopMinimum, Math.Ceiling(Math.Max(0, 100 - full) + 1 - 1e-6)), Math.Floor(settings.TopMaximum));
        double edge = 100 - topPct;
        if (full < edge - 0.05)
        {
            return new HistoryAdvice(HistoryVerdict.TooSmall,
                $"Fully pressed, the pedal reaches {Percent(full)} of its travel, short of the {Percent(edge)} where the game gets 100 %. " +
                $"A {Percent(suggested)} top deadzone makes sure it does.", suggested > topPct ? suggested : null);
        }
        if (topPct - suggested >= Slack)
        {
            return new HistoryAdvice(HistoryVerdict.LargerThanNeeded,
                $"Fully pressed, the pedal reaches {Percent(full)}. A {Percent(suggested)} top deadzone is enough " +
                $"and gives back {Percent(topPct - suggested)} of travel.", suggested);
        }
        return new HistoryAdvice(HistoryVerdict.Good,
            $"Fully pressed, the pedal reaches {Percent(full)}, past the {Percent(edge)} where the game gets 100 %.");
    }

    private static HistoryAdvice JudgeMaxForce(HistoryReport report, List<double> peaks, double topPct, HistorySettings settings)
    {
        List<double> applications = peaks.Where(p => p >= BrakeApplication).ToList();
        if (applications.Count < MinBrakeApplications)
            return new HistoryAdvice(HistoryVerdict.NotEnoughData, "Brake a few times as you would in a race.");

        report.HardPress = PercentileOf(applications, 0.90);
        double hard = Math.Round(report.HardPress * 100, 1), hardest = Math.Round(applications.Max() * 100, 1);
        double maxForce = 100 - topPct;
        double suggested = Math.Min(Math.Max(settings.TopMinimum, Math.Floor(hard)), Math.Min(100, settings.TopMaximum));
        double stuck = report.SaturatedShare * 100;

        if (hardest < maxForce - 1)
        {
            return new HistoryAdvice(HistoryVerdict.TooHigh,
                $"Your hardest stop reached {Percent(hardest)} of the calibrated force, below the {Percent(maxForce)} max force: " +
                $"you never got full braking. Around {Percent(suggested)} gives 100 % on your hard stops.",
                suggested < maxForce ? suggested : null);
        }
        if (stuck >= 15 && hard >= maxForce + 10)
        {
            bool canRaise = suggested > maxForce;
            return new HistoryAdvice(HistoryVerdict.TooLow,
                $"{Percent(stuck)} of your braking time is stuck at 100 %: hard stops reach {Percent(hard)} of the calibrated force, " +
                $"far past the {Percent(maxForce)} max force, so you lose control at the top. " +
                (canRaise ? $"Try {Percent(suggested)}." : "Calibrate again, pressing as hard as in a hard stop."),
                canRaise ? suggested : null);
        }
        return new HistoryAdvice(HistoryVerdict.Good,
            $"Hard stops reach {Percent(hard)} of the calibrated force with a {Percent(maxForce)} max force: " +
            $"you get full braking and are stuck at 100 % for {Percent(stuck)} of your braking time.");
    }

    private static double PercentileOf(List<double> values, double share)
    {
        values.Sort();
        int index = (int)Math.Round(share * (values.Count - 1));
        return values[Math.Max(0, Math.Min(values.Count - 1, index))];
    }

    internal static string Percent(double value) =>
        (Math.Abs(value - Math.Round(value)) < 0.05 ? Math.Round(value).ToString(CultureInfo.InvariantCulture)
            : value.ToString("0.#", CultureInfo.InvariantCulture)) + " %";

    /// <summary>Counts values in fixed bins, for percentiles without sorting tens of thousands of numbers.</summary>
    private sealed class Histogram
    {
        private readonly double _from, _step;
        private readonly int[] _bins;

        public Histogram(double from, double to, double step)
        {
            _from = from;
            _step = step;
            _bins = new int[(int)Math.Ceiling((to - from) / step) + 1];
        }

        public int Count { get; private set; }

        public void Add(double value)
        {
            int bin = (int)Math.Floor((value - _from) / _step);
            _bins[Math.Max(0, Math.Min(_bins.Length - 1, bin))]++;
            Count++;
        }

        /// <summary>The lower edge of the bin holding the given share of the values.</summary>
        public double Percentile(double share)
        {
            int target = Math.Max(1, (int)Math.Ceiling(share * Count)), seen = 0;
            for (int i = 0; i < _bins.Length; i++)
            {
                seen += _bins[i];
                if (seen >= target) return _from + i * _step;
            }
            return _from + (_bins.Length - 1) * _step;
        }
    }
}
