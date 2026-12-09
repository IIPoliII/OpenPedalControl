using System;
using System.Windows;
using System.Windows.Threading;
using OpenPedalControl.ViewModels;

namespace OpenPedalControl;

/// <summary>
/// Shows a pedal's recorded history next to the main window. Refreshes once a second while it can be seen; settings
/// changed in the main window apply right away.
/// </summary>
public partial class HistoryWindow : Window
{
    private readonly HistoryViewModel _viewModel;
    private readonly DispatcherTimer _timer;

    public HistoryWindow(MainViewModel main, ControlViewModel control)
    {
        InitializeComponent();
        _viewModel = new HistoryViewModel(main, control);
        DataContext = _viewModel;

        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) =>
        {
            if (IsVisible && WindowState != WindowState.Minimized) _viewModel.Refresh();
        };
        Loaded += (_, _) => _timer.Start();
        Closed += (_, _) =>
        {
            _timer.Stop();
            _viewModel.Dispose();
        };
    }

    /// <summary>The pedal this window follows.</summary>
    public string ControlName => _viewModel.Name;

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
