using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using OpenPedalControl.Hid;

namespace OpenPedalControl.Model;

/// <summary>
/// The last hour of raw readings of every axis of one device, kept in memory while the app runs (also from the
/// notification area). Each 100 ms keeps only the lowest and highest reading, stored in 16 bits of the axis range:
/// about 144 KB per axis for the full hour. Nothing is written to disk.
/// </summary>
/// <remarks>
/// <see cref="Record(IAxisSource)"/> runs on the reader's background thread for every input report and only does
/// a few comparisons; the window that shows the history copies what it needs about once a second.
/// </remarks>
public sealed class InputHistory
{
    public const int BucketMilliseconds = 100;
    public const int BucketsPerMinute = 60_000 / BucketMilliseconds;
    public const int MaxMinutes = 60;
    public const int Capacity = MaxMinutes * BucketsPerMinute;

    /// <summary>Marks a bucket without readings: its minimum is above its maximum.</summary>
    public const ushort EmptyMin = ushort.MaxValue, EmptyMax = 0;

    private static readonly Stopwatch SharedClock = Stopwatch.StartNew();

    private readonly object _sync = new object();
    private readonly Func<long> _clock;
    private readonly ushort[][] _min, _max;
    private readonly ushort[] _currentMin, _currentMax, _last;
    private readonly bool[] _hasLast;
    private long _slot = -1;
    private long _firstSlot = long.MaxValue;
    private bool _paused = true;

    public InputHistory(IReadOnlyList<HidAxis> axes, Func<long>? clockMilliseconds = null)
    {
        Axes = axes;
        _clock = clockMilliseconds ?? (() => SharedClock.ElapsedMilliseconds);
        int count = axes.Count;
        _min = new ushort[count][];
        _max = new ushort[count][];
        for (int i = 0; i < count; i++)
        {
            _min[i] = new ushort[Capacity];
            _max[i] = new ushort[Capacity];
        }
        _currentMin = new ushort[count];
        _currentMax = new ushort[count];
        _last = new ushort[count];
        _hasLast = new bool[count];
        ResetCurrent();
    }

    public IReadOnlyList<HidAxis> Axes { get; }

    /// <summary>Recording runs between <see cref="Resume"/> and <see cref="Pause"/>.</summary>
    public bool IsRecording
    {
        get { lock (_sync) return !_paused; }
    }

    /// <summary>Identifies the device and its axis layout, so a reconnected device continues its own history.</summary>
    public static string KeyOf(HidDeviceReader reader) => KeyOf(reader.VendorId, reader.ProductId,
        string.IsNullOrEmpty(reader.Serial) ? reader.Path : reader.Serial, reader.Axes);

    public static string KeyOf(int vendorId, int productId, string identity, IReadOnlyList<HidAxis> axes) =>
        $"{vendorId:X4}:{productId:X4}:{identity.ToUpperInvariant()}|" +
        string.Join(",", axes.Select(a => $"{a.UsagePage:X}.{a.Usage:X}.{a.LogicalMin}.{a.LogicalMax}"));

    /// <summary>Starts or continues recording. Time while paused shows as a gap.</summary>
    public void Resume(IAxisSource source)
    {
        lock (_sync)
        {
            if (!_paused)
            {
                Sample(source);
                return;
            }
            _paused = false;
            Array.Clear(_hasLast, 0, _hasLast.Length);
            Advance(SlotAt(_clock()), gap: true);
            Sample(source);
        }
    }

    public void Pause()
    {
        lock (_sync)
        {
            if (_paused) return;
            Advance(SlotAt(_clock()), gap: false);
            _paused = true;
        }
    }

    /// <summary>Forgets everything recorded so far; recording itself continues.</summary>
    public void Clear()
    {
        lock (_sync)
        {
            _firstSlot = _slot < 0 ? long.MaxValue : _slot;
            ResetCurrent();
            for (int i = 0; i < _last.Length; i++)
            {
                if (!_hasLast[i] || _paused) continue;
                _currentMin[i] = _last[i];
                _currentMax[i] = _last[i];
            }
        }
    }

    /// <summary>Takes the latest values of a report. Matches <see cref="HidDeviceReader.ReportReceived"/>.</summary>
    public void Record(IAxisSource source)
    {
        lock (_sync)
        {
            if (_paused) return;
            long slot = SlotAt(_clock());
            if (slot != _slot) Advance(slot, gap: false);
            Sample(source);
        }
    }

    /// <summary>
    /// Copies the newest <paramref name="buckets"/> buckets of an axis, oldest first; the last one is the bucket in
    /// progress. Buckets without readings have <see cref="EmptyMin"/> and <see cref="EmptyMax"/>.
    /// While recording, a device that sent no report since its last change still holds its last value.
    /// </summary>
    public void CopyRecent(int axisIndex, int buckets, ushort[] min, ushort[] max)
    {
        if (buckets > Capacity || buckets > min.Length || buckets > max.Length) throw new ArgumentOutOfRangeException(nameof(buckets));
        lock (_sync)
        {
            long now = Math.Max(SlotAt(_clock()), _slot);
            long start = now - buckets + 1;
            for (int i = 0; i < buckets; i++)
            {
                long slot = start + i;
                ushort low = EmptyMin, high = EmptyMax;
                if (slot > _slot)
                {
                    if (!_paused && _hasLast[axisIndex]) low = high = _last[axisIndex];
                }
                else if (slot == _slot)
                {
                    low = _currentMin[axisIndex];
                    high = _currentMax[axisIndex];
                }
                else if (slot >= _firstSlot && slot > _slot - Capacity)
                {
                    int index = (int)(slot % Capacity);
                    low = _min[axisIndex][index];
                    high = _max[axisIndex][index];
                }
                min[i] = low;
                max[i] = high;
            }
        }
    }

    /// <summary>Raw axis value of a stored 16-bit reading.</summary>
    public double ToRaw(int axisIndex, ushort stored)
    {
        HidAxis axis = Axes[axisIndex];
        return axis.LogicalMin + stored * (double)(axis.LogicalMax - axis.LogicalMin) / ushort.MaxValue;
    }

    private static long SlotAt(long milliseconds) => Math.Max(0, milliseconds) / BucketMilliseconds;

    private void Sample(IAxisSource source)
    {
        int count = Math.Min(_last.Length, source.Axes.Count);
        for (int i = 0; i < count; i++)
        {
            if (!source.TryGetValue(i, out int raw)) continue;
            HidAxis axis = Axes[i];
            double share = (raw - (double)axis.LogicalMin) / Math.Max(1, axis.LogicalMax - (double)axis.LogicalMin);
            ushort value = (ushort)Math.Round(share <= 0 ? 0 : share >= 1 ? ushort.MaxValue : share * ushort.MaxValue);
            if (value < _currentMin[i]) _currentMin[i] = value;
            if (value > _currentMax[i]) _currentMax[i] = value;
            _last[i] = value;
            _hasLast[i] = true;
        }
    }

    /// <summary>
    /// Stores the bucket in progress and starts <paramref name="slot"/>. Buckets skipped in between hold the last
    /// value, since devices may report only when something moves, or stay empty after a <paramref name="gap"/>.
    /// </summary>
    private void Advance(long slot, bool gap)
    {
        if (slot <= _slot) return; // The clock never runs backwards; ignore it if it seems to.
        if (_slot >= 0)
        {
            Store(_slot);
            long from = Math.Max(_slot + 1, slot - Capacity);
            for (long skipped = from; skipped < slot; skipped++) StoreHeld(skipped, gap);
        }
        if (_firstSlot == long.MaxValue) _firstSlot = slot;
        _slot = slot;
        ResetCurrent();
        if (gap) return;
        // The new bucket starts where the previous one ended, so a quick move leaves no hole in the graph.
        for (int i = 0; i < _last.Length; i++)
        {
            if (!_hasLast[i]) continue;
            _currentMin[i] = _last[i];
            _currentMax[i] = _last[i];
        }
    }

    private void Store(long slot)
    {
        int index = (int)(slot % Capacity);
        for (int i = 0; i < _min.Length; i++)
        {
            _min[i][index] = _currentMin[i];
            _max[i][index] = _currentMax[i];
        }
    }

    private void StoreHeld(long slot, bool gap)
    {
        int index = (int)(slot % Capacity);
        for (int i = 0; i < _min.Length; i++)
        {
            bool held = !gap && _hasLast[i];
            _min[i][index] = held ? _last[i] : EmptyMin;
            _max[i][index] = held ? _last[i] : EmptyMax;
        }
    }

    private void ResetCurrent()
    {
        for (int i = 0; i < _currentMin.Length; i++)
        {
            _currentMin[i] = EmptyMin;
            _currentMax[i] = EmptyMax;
        }
    }
}
