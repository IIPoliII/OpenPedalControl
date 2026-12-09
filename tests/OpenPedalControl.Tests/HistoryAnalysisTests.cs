using System;
using System.Collections.Generic;
using OpenPedalControl.Model;
using Xunit;

namespace OpenPedalControl.Tests;

public class HistoryAnalysisTests
{
    /// <summary>Builds 100 ms buckets of pedal input, as a share of the calibrated travel.</summary>
    private sealed class Drive
    {
        private readonly List<float> _low = new List<float>(), _high = new List<float>();

        public Drive Hold(double level, double seconds, double noise = 0)
        {
            for (int i = 0; i < Buckets(seconds); i++)
            {
                _low.Add((float)(level - noise));
                _high.Add((float)(level + noise));
            }
            return this;
        }

        public Drive Ramp(double from, double to, double seconds)
        {
            int count = Buckets(seconds);
            for (int i = 0; i < count; i++)
            {
                double a = from + (to - from) * i / count, b = from + (to - from) * (i + 1) / count;
                _low.Add((float)Math.Min(a, b));
                _high.Add((float)Math.Max(a, b));
            }
            return this;
        }

        public Drive Nothing(double seconds)
        {
            for (int i = 0; i < Buckets(seconds); i++)
            {
                _low.Add(float.NaN);
                _high.Add(float.NaN);
            }
            return this;
        }

        /// <summary>Presses to <paramref name="peak"/>, holds it, releases and rests.</summary>
        public Drive Presses(int count, double peak, double holdSeconds, double restSeconds = 4, double restNoise = 0.003)
        {
            for (int i = 0; i < count; i++)
                Ramp(0, peak, 0.3).Hold(peak, holdSeconds).Ramp(peak, 0, 0.3).Hold(0, restSeconds, restNoise);
            return this;
        }

        public HistoryReport Analyze(HistorySettings settings) => HistoryAnalysis.Analyze(_low, _high, _low.Count, settings);

        private static int Buckets(double seconds) => (int)Math.Round(seconds / HistoryAnalysis.BucketSeconds);
    }

    private static HistorySettings Pedal(double bottom, double top) => new HistorySettings { BottomDeadzone = bottom, TopDeadzone = top };

    private static HistorySettings Brake(double bottom, double maxForce) => new HistorySettings
    {
        BottomDeadzone = bottom, TopDeadzone = 100 - maxForce, UsesMaxForce = true, TopMinimum = 20, TopMaximum = 100,
    };

    [Fact]
    public void Nothing_recorded_gives_no_verdict()
    {
        HistoryReport report = new Drive().Nothing(30).Analyze(Pedal(2, 2));
        Assert.Equal(0, report.RecordedSeconds);
        Assert.Equal(HistoryVerdict.NotEnoughData, report.Bottom.Verdict);
        Assert.Equal(HistoryVerdict.NotEnoughData, report.Top.Verdict);
        Assert.Null(report.Bottom.Suggested);
    }

    [Fact]
    public void Bottom_deadzone_far_above_the_resting_noise_is_larger_than_needed()
    {
        HistoryReport report = new Drive().Hold(0, 60, noise: 0.004).Analyze(Pedal(8, 2));
        Assert.Equal(60, report.RecordedSeconds, 1);
        Assert.Equal(0.004, report.RestLevel, 3);
        Assert.Equal(HistoryVerdict.LargerThanNeeded, report.Bottom.Verdict);
        Assert.Equal(2, report.Bottom.Suggested);
        Assert.Contains("6 %", report.Bottom.Text);
    }

    [Fact]
    public void Resting_noise_above_the_bottom_deadzone_is_reported_as_too_small()
    {
        HistoryReport report = new Drive().Hold(0.01, 30, noise: 0.02).Analyze(Pedal(2, 2));
        Assert.Equal(HistoryVerdict.TooSmall, report.Bottom.Verdict);
        Assert.Equal(4, report.Bottom.Suggested);
    }

    [Fact]
    public void Bottom_deadzone_just_above_the_resting_noise_looks_right()
    {
        HistoryReport report = new Drive().Presses(10, 0.9, 1).Analyze(Pedal(2, 2));
        Assert.Equal(HistoryVerdict.Good, report.Bottom.Verdict);
        Assert.Null(report.Bottom.Suggested);
        // Ramps through the low range are not mistaken for rest.
        Assert.True(report.RestLevel < 0.01);
        Assert.Equal(10, report.PressCount);
    }

    [Fact]
    public void A_few_seconds_released_are_needed_to_judge_the_bottom_deadzone()
    {
        HistoryReport report = new Drive().Hold(0, 3).Hold(0.5, 10).Analyze(Pedal(2, 2));
        Assert.Equal(HistoryVerdict.NotEnoughData, report.Bottom.Verdict);
    }

    [Fact]
    public void Throttle_that_never_reaches_the_top_edge_needs_a_larger_top_deadzone()
    {
        HistoryReport report = new Drive().Presses(4, 0.96, 2).Analyze(Pedal(2, 2));
        Assert.Equal(0.96, report.FullLevel, 3);
        Assert.Equal(HistoryVerdict.TooSmall, report.Top.Verdict);
        Assert.Equal(5, report.Top.Suggested);
        Assert.Equal(0, report.SaturatedShare);
    }

    [Fact]
    public void Top_deadzone_far_beyond_the_fully_pressed_level_is_larger_than_needed()
    {
        HistoryReport report = new Drive().Presses(4, 0.995, 2).Analyze(Pedal(2, 10));
        Assert.Equal(HistoryVerdict.LargerThanNeeded, report.Top.Verdict);
        Assert.Equal(2, report.Top.Suggested);
        Assert.True(report.SaturatedShare > 0.5);
    }

    [Fact]
    public void Top_deadzone_needs_a_few_full_presses()
    {
        HistoryReport report = new Drive().Presses(2, 1, 2).Presses(5, 0.5, 2).Analyze(Pedal(2, 2));
        Assert.Equal(HistoryVerdict.NotEnoughData, report.Top.Verdict);
    }

    [Fact]
    public void Brake_max_force_that_is_never_reached_is_too_high()
    {
        var drive = new Drive();
        foreach (double peak in new[] { 0.5, 0.54, 0.58, 0.62, 0.66, 0.7 }) drive.Presses(1, peak, 1);
        HistoryReport report = drive.Analyze(Brake(2, 100));

        Assert.Equal(HistoryVerdict.TooHigh, report.Top.Verdict);
        Assert.Equal(66, report.Top.Suggested);
        Assert.Equal(0.7, report.PeakInput, 3);
        Assert.Equal(0, report.SaturatedShare);
    }

    [Fact]
    public void Brake_stuck_at_100_percent_most_of_the_time_has_too_low_a_max_force()
    {
        HistoryReport report = new Drive().Presses(6, 1, 1.5).Analyze(Brake(2, 70));
        Assert.Equal(HistoryVerdict.TooLow, report.Top.Verdict);
        Assert.Equal(100, report.Top.Suggested);
        Assert.True(report.SaturatedShare > 0.15);
    }

    [Fact]
    public void Brake_too_low_at_100_percent_max_force_asks_for_a_new_calibration()
    {
        HistoryReport report = new Drive().Presses(6, 1.4, 1.5).Analyze(Brake(2, 100));
        Assert.Equal(HistoryVerdict.TooLow, report.Top.Verdict);
        Assert.Null(report.Top.Suggested);
        Assert.Contains("Calibrate again", report.Top.Text);
    }

    [Fact]
    public void Brake_max_force_just_below_the_hard_stops_looks_right()
    {
        HistoryReport report = new Drive().Presses(8, 0.85, 0.5).Analyze(Brake(2, 80));
        Assert.Equal(HistoryVerdict.Good, report.Top.Verdict);
        Assert.Equal(0.85, report.HardPress, 3);
    }

    [Fact]
    public void Light_brake_taps_are_not_enough_to_judge_max_force()
    {
        HistoryReport report = new Drive().Presses(10, 0.15, 0.5).Presses(2, 0.9, 1).Analyze(Brake(2, 100));
        Assert.Equal(HistoryVerdict.NotEnoughData, report.Top.Verdict);
        Assert.Equal(12, report.PressCount);
    }

    [Fact]
    public void Suggestions_respect_the_editor_limits()
    {
        var settings = Pedal(2, 2);
        settings.BottomMaximum = 3;
        HistoryReport report = new Drive().Hold(0.05, 30, noise: 0.01).Analyze(settings);
        Assert.Equal(HistoryVerdict.TooSmall, report.Bottom.Verdict);
        Assert.Equal(3, report.Bottom.Suggested);
    }
}
