using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Windows.Media;
using System.Windows.Threading;
using OpenPedalControl.Controls;
using OpenPedalControl.Hid;
using OpenPedalControl.Model;

namespace OpenPedalControl.ViewModels;

/// <summary>One of the time spans the history window can show.</summary>
public sealed class HistoryRangeOption : ObservableObject
{
    private readonly HistoryViewModel _owner;

    internal HistoryRangeOption(HistoryViewModel owner, int minutes)
    {
        _owner = owner;
        Minutes = minutes;
    }

    public int Minutes { get; }
    public string Label => Minutes + " min";
    public string AccessibleName => "Last " + Minutes + " minutes";

    public bool IsSelected
    {
        get => _owner.Minutes == Minutes;
        set
        {
            if (value) _owner.Minutes = Minutes;
        }
    }

    internal void Refresh() => Raise(nameof(IsSelected));
}

/// <summary>A verdict on one setting, with a button that applies the suggested value in the main window.</summary>
public sealed class AdviceViewModel : ObservableObject
{
    private readonly Action<double> _apply;
    private string _title = "";
    private HistoryAdvice _advice = new HistoryAdvice(HistoryVerdict.NotEnoughData, "");

    internal AdviceViewModel(Action<double> apply)
    {
        _apply = apply;
        ApplyCommand = new RelayCommand(() =>
        {
            if (_advice.Suggested is double value) _apply(value);
        }, () => _advice.Suggested.HasValue);
    }

    public string Title { get => _title; private set => Set(ref _title, value); }
    public HistoryVerdict Verdict => _advice.Verdict;
    public string Text => _advice.Text;
    public bool CanApply => _advice.Suggested.HasValue;
    public string ApplyText => _advice.Suggested is double value ? "Use " + HistoryAnalysis.Percent(value) : "";
    public RelayCommand ApplyCommand { get; }

    public string VerdictText => Verdict switch
    {
        HistoryVerdict.Good => "Looks right",
        HistoryVerdict.TooSmall => "Too small",
        HistoryVerdict.LargerThanNeeded => "Larger than needed",
        HistoryVerdict.TooHigh => "Too high",
        HistoryVerdict.TooLow => "Too low",
        _ => "Not enough data",
    };

    internal void Update(string title, HistoryAdvice advice)
    {
        Title = title;
        bool changed = advice.Verdict != _advice.Verdict || advice.Text != _advice.Text || advice.Suggested != _advice.Suggested;
        _advice = advice;
        if (!changed) return;
        Raise(nameof(Verdict));
        Raise(nameof(VerdictText));
        Raise(nameof(Text));
        Raise(nameof(CanApply));
        Raise(nameof(ApplyText));
        System.Windows.Input.CommandManager.InvalidateRequerySuggested();
    }
}

/// <summary>
/// The history window of one pedal: its recorded input, what the game receives with the settings shown now, and
/// whether deadzones and max force suit the way it was used. Follows the pedal of the same name when the device
/// reconnects.
/// </summary>
public sealed class HistoryViewModel : ObservableObject, IDisposable
{
    public static readonly IReadOnlyList<int> RangeMinutes = new[] { 5, 15, 30, InputHistory.MaxMinutes };
    private static int s_lastMinutes = 15;

    private readonly MainViewModel _main;
    private readonly Dispatcher _dispatcher = Dispatcher.CurrentDispatcher;
    private bool _refreshQueued, _disposed;
    private readonly ushort[] _storedLow = new ushort[InputHistory.Capacity], _storedHigh = new ushort[InputHistory.Capacity];
    private readonly float[] _inputLow = new float[InputHistory.Capacity], _inputHigh = new float[InputHistory.Capacity];
    private readonly float[] _outputLow = new float[InputHistory.Capacity], _outputHigh = new float[InputHistory.Capacity];
    private ControlViewModel? _control;
    private int _minutes = s_lastMinutes;
    private bool _isAvailable;
    private string _unavailableText = "";
    private HistoryTrace? _input, _output;
    private double _inputMinimum, _inputMaximum = 1;
    private double _lowZone = double.NaN, _highZone = double.NaN;
    private string _lowZoneLabel = "", _highZoneLabel = "";
    private string _recordedText = "–", _pressedText = "–", _peakText = "–", _saturatedText = "–";

    public HistoryViewModel(MainViewModel main, ControlViewModel control)
    {
        _main = main;
        Name = control.Name;
        Accent = control.Accent;
        RangeOptions = RangeMinutes.Select(m => new HistoryRangeOption(this, m)).ToList();
        Bottom = new AdviceViewModel(value => _control?.ApplyBottomDeadzone(value));
        Top = new AdviceViewModel(value => _control?.ApplyTopValue(value));
        ClearCommand = new RelayCommand(() =>
        {
            _main.History?.Clear();
            Refresh();
        }, () => _main.History != null);
        _main.Controls.CollectionChanged += OnControlsChanged;
        Bind(control);
        Refresh();
    }

    public string Name { get; }
    public string Title => Name + " history";
    public Brush Accent { get; }
    public IReadOnlyList<HistoryRangeOption> RangeOptions { get; }
    public AdviceViewModel Bottom { get; }
    public AdviceViewModel Top { get; }
    public RelayCommand ClearCommand { get; }

    public int Minutes
    {
        get => _minutes;
        set
        {
            if (!RangeMinutes.Contains(value) || !Set(ref _minutes, value)) return;
            s_lastMinutes = value;
            foreach (HistoryRangeOption option in RangeOptions) option.Refresh();
            Refresh();
        }
    }

    public bool IsAvailable { get => _isAvailable; private set => Set(ref _isAvailable, value); }
    public string UnavailableText { get => _unavailableText; private set => Set(ref _unavailableText, value); }

    public string OutputTitle => _control?.IsWindows == false ? "Preview of the controller output" : "Game output";

    public HistoryTrace? Input { get => _input; private set => Set(ref _input, value); }
    public HistoryTrace? Output { get => _output; private set => Set(ref _output, value); }
    public double InputMinimum { get => _inputMinimum; private set => Set(ref _inputMinimum, value); }
    public double InputMaximum { get => _inputMaximum; private set => Set(ref _inputMaximum, value); }
    public double LowZone { get => _lowZone; private set => Set(ref _lowZone, value); }
    public double HighZone { get => _highZone; private set => Set(ref _highZone, value); }
    public string LowZoneLabel { get => _lowZoneLabel; private set => Set(ref _lowZoneLabel, value); }
    public string HighZoneLabel { get => _highZoneLabel; private set => Set(ref _highZoneLabel, value); }

    public string RecordedText { get => _recordedText; private set => Set(ref _recordedText, value); }
    public string PressedText { get => _pressedText; private set => Set(ref _pressedText, value); }
    public string PeakText { get => _peakText; private set => Set(ref _peakText, value); }
    public string SaturatedText { get => _saturatedText; private set => Set(ref _saturatedText, value); }

    /// <summary>Reads the recorded history again and re-evaluates it with the current settings.</summary>
    public void Refresh()
    {
        if (_disposed) return;
        Bind(_main.Controls.FirstOrDefault(c => c.Name == Name));
        ControlViewModel? control = _control;
        InputHistory? history = _main.History;
        HidAxis? axis = control?.Axis;
        if (control == null || history == null || axis == null || axis.Index >= history.Axes.Count)
        {
            UnavailableText = control == null || history == null ? "The device is not connected." : "No sensor is assigned to this pedal.";
            IsAvailable = false;
            Input = null;
            Output = null;
            return;
        }

        int buckets = Minutes * InputHistory.BucketsPerMinute;
        history.CopyRecent(axis.Index, buckets, _storedLow, _storedHigh);
        for (int i = 0; i < buckets; i++)
        {
            if (_storedLow[i] > _storedHigh[i])
            {
                _inputLow[i] = _inputHigh[i] = _outputLow[i] = _outputHigh[i] = float.NaN;
                continue;
            }
            double rawLow = history.ToRaw(axis.Index, _storedLow[i]), rawHigh = history.ToRaw(axis.Index, _storedHigh[i]);
            double a = control.InputShareOf(rawLow), b = control.InputShareOf(rawHigh);
            _inputLow[i] = (float)Math.Min(a, b);
            _inputHigh[i] = (float)Math.Max(a, b);
            double c = control.OutputOf((int)Math.Round(rawLow)), d = control.OutputOf((int)Math.Round(rawHigh));
            _outputLow[i] = (float)Math.Min(c, d);
            _outputHigh[i] = (float)Math.Max(c, d);
        }

        var settings = new HistorySettings
        {
            BottomDeadzone = control.BottomDeadzone,
            TopDeadzone = control.Settings.TopDeadzone,
            UsesMaxForce = control.UsesMaxForce,
            BottomMaximum = control.BottomMaximum,
            TopMinimum = control.TopMinimum,
            TopMaximum = control.TopMaximum,
        };
        HistoryReport report = HistoryAnalysis.Analyze(_inputLow, _inputHigh, buckets, settings);
        ShowReport(control, report, settings);

        IsAvailable = true;
        Input = new HistoryTrace(_inputLow, _inputHigh, buckets);
        Output = new HistoryTrace(_outputLow, _outputHigh, buckets);
        Raise(nameof(OutputTitle));
    }

    private void ShowReport(ControlViewModel control, HistoryReport report, HistorySettings settings)
    {
        (double bottom, double top) = CalibrationMath.ClampDeadzones(settings.BottomDeadzone, settings.TopDeadzone);
        LowZone = bottom > 0 ? bottom / 100 : double.NaN;
        LowZoneLabel = "Bottom deadzone " + HistoryAnalysis.Percent(bottom);
        HighZone = settings.UsesMaxForce || top > 0 ? 1 - top / 100 : double.NaN;
        HighZoneLabel = settings.UsesMaxForce ? "Max force " + HistoryAnalysis.Percent(100 - top) + ": 100 % braking above"
            : "Top deadzone " + HistoryAnalysis.Percent(top);

        // Room for presses beyond the calibration, which matter for the brake's max force.
        double peak = double.IsNaN(report.PeakInput) ? 1 : report.PeakInput;
        InputMaximum = Math.Min(2, Math.Max(1, Math.Ceiling((peak + 0.02) * 10) / 10));
        double lowest = LowestInput(Minutes * InputHistory.BucketsPerMinute);
        InputMinimum = lowest < -0.05 ? Math.Max(-0.5, Math.Floor(lowest * 10) / 10) : 0;

        bool any = report.RecordedSeconds > 0;
        RecordedText = any ? Duration(report.RecordedSeconds) : "Nothing yet";
        PressedText = any ? HistoryAnalysis.Percent(Math.Round(report.PressedShare * 100)) + " of the time" : "–";
        PeakText = double.IsNaN(report.PeakInput) ? "–" : HistoryAnalysis.Percent(Math.Round(report.PeakInput * 100)) + " of calibration";
        SaturatedText = any && report.PressedShare > 0 ? HistoryAnalysis.Percent(Math.Round(report.SaturatedShare * 100)) + " of pressed time" : "–";

        Bottom.Update("Bottom deadzone", report.Bottom);
        Top.Update(control.TopLabel, report.Top);
    }

    private double LowestInput(int count)
    {
        double lowest = 0;
        for (int i = 0; i < count; i++)
        {
            if (!float.IsNaN(_inputLow[i]) && _inputLow[i] < lowest) lowest = _inputLow[i];
        }
        return lowest;
    }

    internal static string Duration(double seconds)
    {
        int total = (int)Math.Round(seconds);
        if (total < 60) return total + " s";
        int minutes = total / 60, rest = total % 60;
        return rest == 0 ? minutes + " min" : $"{minutes} min {rest} s";
    }

    private void Bind(ControlViewModel? control)
    {
        if (ReferenceEquals(control, _control)) return;
        if (_control != null) _control.SettingsChanged -= OnSettingsChanged;
        _control = control;
        if (_control != null) _control.SettingsChanged += OnSettingsChanged;
    }

    private void OnSettingsChanged(object? sender, EventArgs e) => QueueRefresh();

    private void OnControlsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueRefresh();

    /// <summary>One refresh after a burst of changes, such as a held spin button or a device being reloaded.</summary>
    private void QueueRefresh()
    {
        if (_refreshQueued) return;
        _refreshQueued = true;
        _dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _refreshQueued = false;
            Refresh();
        }));
    }

    public void Dispose()
    {
        _disposed = true;
        _main.Controls.CollectionChanged -= OnControlsChanged;
        Bind(null);
    }
}
