using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using OpenPedalControl.Hid;
using OpenPedalControl.Model;

namespace OpenPedalControl.ViewModels;

public sealed class AxisOption
{
    public AxisOption(HidAxis? axis, string? label = null)
    {
        Axis = axis;
        Label = label ?? axis?.Name ?? "None";
    }

    public HidAxis? Axis { get; }
    public string Label { get; }
    public override string ToString() => Label;
}

/// <summary>One editable point of an output curve.</summary>
public sealed class CurvePointViewModel : ObservableObject
{
    private readonly ControlViewModel _owner;

    internal CurvePointViewModel(ControlViewModel owner, int index)
    {
        _owner = owner;
        Index = index;
    }

    public int Index { get; }
    public string InputLabel => Curve.InputOf(Index) + " %";
    public string AccessibleName => "Output at " + InputLabel + " travel";

    public double Value
    {
        get => _owner.Settings.CurvePoints[Index];
        set => _owner.SetCurvePoint(Index, value);
    }

    internal void Refresh() => Raise(nameof(Value));
}

/// <summary>One pedal card: its settings, the calibration they produce and the live readout.</summary>
public sealed class ControlViewModel : ObservableObject
{
    private readonly IAxisSource _reader;
    private AxisOption _selectedAxis;
    private AxisCalibration _computed;
    private AxisCalibration? _applied;
    private int? _raw;
    private bool _liveStale = true;

    private double _rawLevel = double.NaN;
    private double _outputLevel = double.NaN;
    private double _travel = double.NaN;
    private string _rawText = "–";
    private string _outputText = "–";

    private OutputMode _mode;
    private bool _onboardSaved;

    public ControlViewModel(ControlSettings settings, IAxisSource reader, IReadOnlyList<AxisOption> axisOptions)
    {
        Settings = settings;
        _reader = reader;
        AxisOptions = axisOptions;
        Kind = settings.GetKind();
        Accent = AccentFor(Kind);
        _selectedAxis = axisOptions.FirstOrDefault(o => o.Axis != null && o.Axis.UsagePage == settings.UsagePage && o.Axis.Usage == settings.Usage)
                        ?? axisOptions[0];
        CurvePoints = Enumerable.Range(0, Curve.PointCount).Select(i => new CurvePointViewModel(this, i)).ToList();
        Recompute();
    }

    /// <summary>Raised whenever a setting changes the resulting calibration.</summary>
    public event EventHandler? SettingsChanged;

    /// <summary>Raised when the control is moved to a different axis.</summary>
    public event EventHandler? AxisChanged;

    public ControlSettings Settings { get; }
    public ControlKind Kind { get; }
    public string Name => Settings.Name;
    public Brush Accent { get; }
    public IReadOnlyList<AxisOption> AxisOptions { get; }

    public AxisOption SelectedAxis
    {
        get => _selectedAxis;
        set
        {
            if (value == null || ReferenceEquals(value, _selectedAxis)) return;
            _selectedAxis = value;
            Settings.UsagePage = value.Axis?.UsagePage ?? 0;
            Settings.Usage = value.Axis?.Usage ?? 0;
            if (value.Axis is HidAxis axis)
            {
                Settings.RawRest = CalibrationMath.Clamp(Settings.RawRest, axis.LogicalMin, axis.LogicalMax);
                Settings.RawFull = CalibrationMath.Clamp(Settings.RawFull, axis.LogicalMin, axis.LogicalMax);
            }
            _raw = null;
            Raise();
            Raise(nameof(IsAssigned));
            Raise(nameof(AxisMinimum));
            Raise(nameof(AxisMaximum));
            Raise(nameof(RawRest));
            Raise(nameof(RawFull));
            OnSettingsChanged();
            AxisChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public HidAxis? Axis => _selectedAxis.Axis;
    public bool IsAssigned => Axis != null;
    public double AxisMinimum => Axis?.LogicalMin ?? 0;
    public double AxisMaximum => Axis?.LogicalMax ?? 0;

    public double RawRest
    {
        get => Settings.RawRest;
        set
        {
            int rounded = (int)Math.Round(value);
            if (rounded == Settings.RawRest) return;
            Settings.RawRest = rounded;
            Raise();
            OnSettingsChanged();
        }
    }

    public double RawFull
    {
        get => Settings.RawFull;
        set
        {
            int rounded = (int)Math.Round(value);
            if (rounded == Settings.RawFull) return;
            Settings.RawFull = rounded;
            Raise();
            OnSettingsChanged();
        }
    }

    public double BottomDeadzone
    {
        get => Settings.BottomDeadzone;
        set
        {
            if (value.Equals(Settings.BottomDeadzone)) return;
            Settings.BottomDeadzone = value;
            Raise();
            Raise(nameof(TopMinimum));
            Raise(nameof(TopMaximum));
            OnSettingsChanged();
        }
    }

    // A load cell brake has no end stop, so its upper limit is expressed as a share of the calibrated force
    // ("Max force") rather than as a deadzone. Both map onto the same stored setting.
    public bool UsesMaxForce => Kind == ControlKind.Brake;
    public string TopLabel => UsesMaxForce ? "Max force" : "Top deadzone";
    public string TopToolTip => UsesMaxForce
        ? "Share of the calibrated press that gives 100 % braking. Lower it to reach full braking with less force."
        : "Share of the travel ignored at the fully pressed end, so 100 % is always reached.";
    public double TopMinimum => UsesMaxForce ? 100 - TopLimit : 0;
    public double TopMaximum => UsesMaxForce ? 100 : TopLimit;
    // Both editors keep the sum of the deadzones below 100 %, otherwise the released and pressed edges cross.
    private double TopLimit => Math.Max(0, Math.Min(_mode == OutputMode.Onboard ? 90 : 80,
        CalibrationMath.MaxCombinedDeadzonePercent - Settings.BottomDeadzone));
    public double BottomMaximum => Math.Max(0, Math.Min(_mode == OutputMode.Onboard ? 90 : 50,
        CalibrationMath.MaxCombinedDeadzonePercent - Settings.TopDeadzone));

    public double TopValue
    {
        get => UsesMaxForce ? 100 - Settings.TopDeadzone : Settings.TopDeadzone;
        set
        {
            double deadzone = UsesMaxForce ? 100 - value : value;
            if (deadzone.Equals(Settings.TopDeadzone)) return;
            Settings.TopDeadzone = deadzone;
            Raise();
            Raise(nameof(BottomMaximum));
            OnSettingsChanged();
        }
    }

    public double Midpoint
    {
        get => Settings.CurveMidpoint;
        set
        {
            double rounded = Math.Round(value);
            if (rounded.Equals(Settings.CurveMidpoint)) return;
            Settings.CurveMidpoint = rounded;
            Raise();
            Raise(nameof(CurveName));
            OnSettingsChanged();
        }
    }

    public double MidpointMinimum => CalibrationMath.MinMidpointPercent;
    public double MidpointMaximum => CalibrationMath.MaxMidpointPercent;

    private static readonly CurvePreset CustomPreset = new CurvePreset("Custom");

    public static IReadOnlyList<CurvePreset> PresetOptions { get; } = Curve.Presets.Concat(new[] { CustomPreset }).ToList();

    public bool IsWindows => _mode == OutputMode.Windows;
    public bool UsesCurvePoints => !IsWindows;
    public string OutputLabel => _mode == OutputMode.Onboard ? "Preview" : "Output";
    public string InputLabel => _mode == OutputMode.Onboard ? "Sensor" : "Axis";
    private string GameAxis => Kind switch
    {
        ControlKind.Throttle => "Game axis X",
        ControlKind.Brake => "Game axis Y",
        ControlKind.Clutch => "Game axis Z",
        _ => "",
    };

    public IReadOnlyList<CurvePointViewModel> CurvePoints { get; }

    public CurvePreset SelectedPreset
    {
        get => Curve.MatchPreset(Settings.CurvePoints) ?? CustomPreset;
        set
        {
            if (value == null || ReferenceEquals(value, CustomPreset) || value.Points.Count != Curve.PointCount) return;
            Settings.CurvePoints = value.Points.ToList();
            OnCurveChanged();
        }
    }

    /// <summary>Null draws the one-bend Windows curve.</summary>
    public IReadOnlyList<double>? GraphPoints => UsesCurvePoints ? Settings.CurvePoints.ToArray() : null;

    internal void SetCurvePoint(int index, double value)
    {
        value = Math.Round(CalibrationMath.Clamp(value, 0, 100));
        if (value.Equals(Settings.CurvePoints[index])) return;
        var points = Settings.CurvePoints.ToList();
        points[index] = value;
        Settings.CurvePoints = points;
        OnCurveChanged();
    }

    private void OnCurveChanged()
    {
        foreach (CurvePointViewModel point in CurvePoints) point.Refresh();
        Raise(nameof(SelectedPreset));
        Raise(nameof(GraphPoints));
        _liveStale = true;
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetOutputMode(OutputMode mode)
    {
        if (_mode == mode) return;
        _mode = mode;
        _liveStale = true;
        Raise(nameof(IsWindows));
        Raise(nameof(UsesCurvePoints));
        Raise(nameof(OutputLabel));
        Raise(nameof(InputLabel));
        Raise(nameof(BottomMaximum));
        Raise(nameof(TopMinimum));
        Raise(nameof(TopMaximum));
        Raise(nameof(GraphPoints));
        Raise(nameof(IsApplied));
        Raise(nameof(StateText));
    }

    public void SetOnboardSaved(bool saved)
    {
        if (_onboardSaved == saved) return;
        _onboardSaved = saved;
        Raise(nameof(IsApplied));
        Raise(nameof(StateText));
    }

    public string CurveName =>
        Settings.CurveMidpoint > 50 ? "Progressive – gentle at first" :
        Settings.CurveMidpoint < 50 ? "Degressive – strong at first" :
        "Linear";

    /// <summary>True when the raw value falls as the pedal is pressed.</summary>
    public bool IsInverted => Settings.RawFull < Settings.RawRest;

    public AxisCalibration Computed => _computed;

    /// <summary>The calibration is saved to the selected target.</summary>
    public bool IsApplied => IsAssigned && (_mode switch
    {
        OutputMode.Onboard => _onboardSaved,
        _ => _applied.HasValue && _applied.Value == _computed,
    });

    public string StateText =>
        !IsAssigned ? "No axis assigned" :
        _mode == OutputMode.Onboard ? GameAxis + (_onboardSaved ? " · Profile saved on controller" : " · Profile has unsaved edits") :
        IsApplied ? "Saved in Windows" : "Not saved yet";

    public string ActiveRangeText
    {
        get
        {
            if (!IsAssigned) return "Pick an axis or run the calibration.";
            int start = IsInverted ? _computed.Max : _computed.Min;
            int end = IsInverted ? _computed.Min : _computed.Max;
            return $"0 % at raw {start}, 100 % at raw {end}" + (IsInverted ? " (inverted axis)" : "");
        }
    }

    // --- Live readout -------------------------------------------------------------------------------

    /// <summary>Raw position within the sensor's full range, 0..1 (NaN while unknown).</summary>
    public double RawLevel { get => _rawLevel; private set => Set(ref _rawLevel, value); }

    /// <summary>What a game receives, 0..1 in pedal direction (NaN while unknown).</summary>
    public double OutputLevel { get => _outputLevel; private set => Set(ref _outputLevel, value); }

    /// <summary>Position within the active range, 0..1 in pedal direction (NaN while unknown).</summary>
    public double Travel { get => _travel; private set => Set(ref _travel, value); }

    public string RawText { get => _rawText; private set => Set(ref _rawText, value); }
    public string OutputText { get => _outputText; private set => Set(ref _outputText, value); }

    /// <summary>Lower edge of the active range as a share of the sensor range (for the raw bar).</summary>
    public double ZoneLow { get; private set; }
    public double ZoneHigh { get; private set; } = 1;

    /// <summary>Share of the active travel at which the output reaches 50 %.</summary>
    public double Knee { get; private set; } = 0.5;

    public void UpdateLive()
    {
        int? raw = Axis is HidAxis axis && _reader.TryGetValue(axis.Index, out int value) ? value : (int?)null;
        if (raw == _raw && !_liveStale) return;
        _raw = raw;
        _liveStale = false;

        if (raw is int r && Axis is HidAxis a)
        {
            double output = Evaluate(r, out double travel);

            RawLevel = (r - a.LogicalMin) / (double)Math.Max(1, a.LogicalMax - a.LogicalMin);
            OutputLevel = output;
            Travel = CalibrationMath.Clamp(travel, 0, 1);
            RawText = r.ToString();
            OutputText = Math.Round(output * 100) + " %";
        }
        else
        {
            RawLevel = double.NaN;
            OutputLevel = double.NaN;
            Travel = double.NaN;
            RawText = "–";
            OutputText = "–";
        }
    }

    /// <summary>What a game receives for a raw reading with the settings shown, 0..1 in pedal direction.</summary>
    public double OutputOf(int raw) => Evaluate(raw, out _);

    /// <summary>
    /// Position of a raw reading within the calibrated travel, before deadzones: 0 released, 1 fully pressed.
    /// Readings beyond the calibration fall outside 0..1.
    /// </summary>
    public double InputShareOf(double raw)
    {
        double travel = Settings.RawFull - Settings.RawRest;
        return Math.Abs(travel) < 1 ? 0 : (raw - Settings.RawRest) / travel;
    }

    private double Evaluate(int raw, out double travel)
    {
        if (UsesCurvePoints)
        {
            travel = CalibrationMath.Travel(raw, Settings.RawRest, Settings.RawFull, Settings.BottomDeadzone, Settings.TopDeadzone);
            return Curve.Evaluate(Settings.CurvePoints, travel);
        }
        double cooked = CalibrationMath.CookedOutput(raw, _computed);
        double span = Math.Max(1, _computed.Max - _computed.Min);
        travel = IsInverted ? (_computed.Max - raw) / span : (raw - _computed.Min) / span;
        return IsInverted ? 1 - cooked : cooked;
    }

    // --- Changes coming from outside the card -------------------------------------------------------

    public void SetApplied(AxisCalibration? applied)
    {
        _applied = applied;
        Raise(nameof(IsApplied));
        Raise(nameof(StateText));
    }

    /// <summary>Takes over the result of the calibration wizard.</summary>
    public void ApplyMeasurement(HidAxis axis, int rest, int full)
    {
        AxisOption option = AxisOptions.First(o => ReferenceEquals(o.Axis, axis));
        Settings.RawRest = rest;
        Settings.RawFull = full;
        if (ReferenceEquals(option, _selectedAxis))
        {
            Raise(nameof(RawRest));
            Raise(nameof(RawFull));
            OnSettingsChanged();
        }
        else
        {
            SelectedAxis = option; // Also announces the new raw values.
        }
    }

    public void Unassign() => SelectedAxis = AxisOptions[0];

    /// <summary>Sets the bottom deadzone, kept within what its editor allows.</summary>
    public void ApplyBottomDeadzone(double percent) => BottomDeadzone = CalibrationMath.Clamp(percent, 0, BottomMaximum);

    /// <summary>Sets the top deadzone or, on the brake, the max force, kept within what its editor allows.</summary>
    public void ApplyTopValue(double percent) => TopValue = CalibrationMath.Clamp(percent, TopMinimum, TopMaximum);

    public void ResetTuning()
    {
        DeviceTemplates.ResetTuning(Settings);
        Raise(nameof(BottomDeadzone));
        Raise(nameof(TopValue));
        Raise(nameof(BottomMaximum));
        Raise(nameof(TopMinimum));
        Raise(nameof(TopMaximum));
        Raise(nameof(Midpoint));
        Raise(nameof(CurveName));
        foreach (CurvePointViewModel point in CurvePoints) point.Refresh();
        Raise(nameof(SelectedPreset));
        Raise(nameof(GraphPoints));
        OnSettingsChanged();
    }

    private void OnSettingsChanged()
    {
        Recompute();
        SettingsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void Recompute()
    {
        if (Axis is HidAxis axis)
        {
            _computed = CalibrationMath.Compute(Settings.RawRest, Settings.RawFull, Settings.BottomDeadzone,
                Settings.TopDeadzone, Settings.CurveMidpoint, axis.LogicalMin, axis.LogicalMax);

            double range = Math.Max(1, axis.LogicalMax - axis.LogicalMin);
            double span = Math.Max(1, _computed.Max - _computed.Min);
            ZoneLow = (_computed.Min - axis.LogicalMin) / range;
            ZoneHigh = (_computed.Max - axis.LogicalMin) / range;
            Knee = IsInverted ? (_computed.Max - _computed.Center) / span : (_computed.Center - _computed.Min) / span;
        }
        else
        {
            _computed = default;
            ZoneLow = 0;
            ZoneHigh = 1;
            Knee = 0.5;
        }

        _liveStale = true;
        Raise(nameof(ZoneLow));
        Raise(nameof(ZoneHigh));
        Raise(nameof(Knee));
        Raise(nameof(IsInverted));
        Raise(nameof(ActiveRangeText));
        Raise(nameof(IsApplied));
        Raise(nameof(StateText));
    }

    private static Brush AccentFor(ControlKind kind)
    {
        Color color = kind switch
        {
            ControlKind.Clutch => Color.FromRgb(0x3B, 0x82, 0xF6),
            ControlKind.Brake => Color.FromRgb(0xE5, 0x48, 0x4D),
            ControlKind.Throttle => Color.FromRgb(0x2F, 0xA3, 0x6B),
            ControlKind.Handbrake => Color.FromRgb(0xE0, 0x8A, 0x1B),
            _ => Color.FromRgb(0x64, 0x74, 0x8B),
        };
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
