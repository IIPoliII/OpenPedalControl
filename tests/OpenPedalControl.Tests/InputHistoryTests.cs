using System.Collections.Generic;
using System.Linq;
using OpenPedalControl.Hid;
using OpenPedalControl.Model;
using Xunit;

namespace OpenPedalControl.Tests;

public class InputHistoryTests
{
    /// <summary>Two 12-bit axes whose values and clock the test sets by hand.</summary>
    private sealed class Source : IAxisSource
    {
        private readonly int?[] _values = new int?[2];

        public IReadOnlyList<HidAxis> Axes { get; } = new[]
        {
            new HidAxis(0, 0x01, 0x30, 0, 16, 0, 4095, "X"),
            new HidAxis(1, 0x01, 0x31, 0, 16, 0, 4095, "Y"),
        };

        public long Now { get; set; }

        public void Set(int axis, int value) => _values[axis] = value;

        public bool TryGetValue(int axisIndex, out int value)
        {
            value = _values[axisIndex] ?? 0;
            return _values[axisIndex].HasValue;
        }
    }

    private static (Source Source, InputHistory History) Create()
    {
        var source = new Source();
        return (source, new InputHistory(source.Axes, () => source.Now));
    }

    /// <summary>Raw (lowest, highest) per bucket, oldest first; null for a bucket without readings.</summary>
    private static List<(int, int)?> Recent(InputHistory history, int axis, int buckets)
    {
        var min = new ushort[buckets];
        var max = new ushort[buckets];
        history.CopyRecent(axis, buckets, min, max);
        return Enumerable.Range(0, buckets)
            .Select(i => min[i] > max[i] ? null : ((int, int)?)((int)System.Math.Round(history.ToRaw(axis, min[i])), (int)System.Math.Round(history.ToRaw(axis, max[i]))))
            .ToList();
    }

    [Fact]
    public void One_hour_of_buckets_costs_about_144_kb_per_axis()
    {
        Assert.Equal(36_000, InputHistory.Capacity);
        Assert.Equal(144_000, InputHistory.Capacity * 2 * sizeof(ushort));
    }

    [Fact]
    public void Keeps_the_lowest_and_highest_reading_of_each_100_ms()
    {
        var (source, history) = Create();
        source.Set(0, 1000);
        history.Resume(source);
        source.Now = 40;
        source.Set(0, 1500);
        history.Record(source);
        source.Now = 90;
        source.Set(0, 900);
        history.Record(source);
        source.Now = 120;
        source.Set(0, 2000);
        history.Record(source);

        // The second bucket starts at the last value of the first, so a quick move leaves no hole.
        Assert.Equal(new (int, int)?[] { (900, 1500), (900, 2000) }, Recent(history, 0, 2));
        // Every 12-bit value comes back unchanged from its 16-bit storage.
        Assert.All(new[] { 0, 1, 2047, 4094, 4095 }, raw =>
        {
            source.Set(1, raw);
            source.Now += 100;
            history.Record(source);
            source.Now += 100;
            history.Record(source);
            Assert.Equal((raw, raw), Recent(history, 1, 1)[0]);
        });
    }

    [Fact]
    public void A_device_that_reports_only_on_change_holds_its_value()
    {
        var (source, history) = Create();
        source.Set(0, 3000);
        history.Resume(source);
        source.Now = 450;

        Assert.All(Recent(history, 0, 5), bucket => Assert.Equal((3000, 3000), bucket));

        source.Set(0, 3500);
        history.Record(source);
        source.Now = 600;
        source.Set(0, 3600);
        history.Record(source);
        Assert.Equal(new (int, int)?[] { (3000, 3000), (3000, 3000), (3000, 3500), (3500, 3500), (3500, 3600) }, Recent(history, 0, 5));
    }

    [Fact]
    public void Time_while_paused_is_a_gap()
    {
        var (source, history) = Create();
        source.Set(0, 100);
        history.Resume(source);
        source.Now = 150;
        history.Pause();
        Assert.False(history.IsRecording);

        source.Now = 450;
        history.Record(source); // A late report after closing the device is ignored.
        Assert.Equal(new (int, int)?[] { (100, 100), (100, 100), null, null, null }, Recent(history, 0, 5));

        source.Set(0, 200);
        history.Resume(source);
        source.Now = 520;
        Assert.Equal(new (int, int)?[] { (100, 100), null, null, (200, 200), (200, 200) }, Recent(history, 0, 5));
        Assert.Null(Recent(history, 1, 1)[0]);
    }

    [Fact]
    public void Keeps_one_hour_and_can_be_cleared()
    {
        var (source, history) = Create();
        source.Set(0, 1000);
        history.Resume(source);
        source.Now = 30 * 60_000;
        source.Set(0, 2000);
        history.Record(source);
        source.Now = 90 * 60_000;
        source.Set(0, 3000);
        history.Record(source);

        List<(int, int)?> hour = Recent(history, 0, InputHistory.Capacity);
        Assert.Equal((2000, 2000), hour[0]);
        Assert.Equal((2000, 3000), hour[hour.Count - 1]);

        history.Clear();
        source.Now += 200;
        List<(int, int)?> cleared = Recent(history, 0, 4);
        Assert.Null(cleared[0]);
        Assert.Equal((3000, 3000), cleared[3]);
    }

    [Fact]
    public void Key_tells_devices_and_axis_layouts_apart()
    {
        var axes = new Source().Axes;
        string key = InputHistory.KeyOf(0x10C4, 0x8B02, "abc", axes);
        Assert.Equal(key, InputHistory.KeyOf(0x10C4, 0x8B02, "ABC", axes));
        Assert.NotEqual(key, InputHistory.KeyOf(0x10C4, 0x8B02, "other", axes));
        Assert.NotEqual(key, InputHistory.KeyOf(0x10C4, 0x8B02, "abc", axes.Take(1).ToList()));
    }
}
