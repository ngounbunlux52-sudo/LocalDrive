using System.ComponentModel;
using System.Windows;
using LocalDrive.Core.Interfaces;

namespace LocalDrive.App;

public partial class MainWindow : Window
{
    private readonly ISettingsService _settingsService;
    private readonly Func<Task> _requestFullExitAsync;
    public bool IsExplicitExitApproved { get; set; }

    public MainWindow(
        ISettingsService settingsService,
        Func<Task> requestFullExitAsync)
    {
        _settingsService = settingsService;
        _requestFullExitAsync = requestFullExitAsync;
        InitializeComponent();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (IsExplicitExitApproved)
        {
            base.OnClosing(e);
            return;
        }

        if (_settingsService.Current.MinimizeToTrayOnClose)
        {
            e.Cancel = true;
            Hide();
            return;
        }

        // Intercept close so we can safely check pending cloud uploads and unmount drives asynchronously
        e.Cancel = true;
        _ = _requestFullExitAsync();
    }
}
