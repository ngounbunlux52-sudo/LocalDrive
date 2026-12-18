using System.Collections.ObjectModel;
using System.Windows;
using LocalDrive.App.Services;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;
using Microsoft.Win32;

namespace LocalDrive.App.ViewModels;

public sealed class ActivityLogsViewModel : ObservableObject
{
    private readonly IActivityLogger _activityLogger;
    private readonly ToastNotificationService _toasts;

    private string _selectedSeverityFilter = "All";
    private string _searchQuery = string.Empty;

    public ObservableCollection<ActivityLogEntry> Entries { get; } = new();
    public IReadOnlyList<string> SeverityFilters { get; } = new[] { "All", "Info", "Success", "Warning", "Error" };

    public string SelectedSeverityFilter
    {
        get => _selectedSeverityFilter;
        set
        {
            if (SetProperty(ref _selectedSeverityFilter, value))
            {
                _ = LoadLogsAsync();
            }
        }
    }

    public string SearchQuery
    {
        get => _searchQuery;
        set => SetProperty(ref _searchQuery, value);
    }

    public AsyncRelayCommand RefreshCommand { get; }
    public AsyncRelayCommand ExportLogsCommand { get; }
    public AsyncRelayCommand ClearLogsCommand { get; }

    public ActivityLogsViewModel(
        IActivityLogger activityLogger,
        ToastNotificationService toasts)
    {
        _activityLogger = activityLogger;
        _toasts = toasts;

        RefreshCommand = new AsyncRelayCommand(LoadLogsAsync, onError: ex => _toasts.Error(ex));
        ExportLogsCommand = new AsyncRelayCommand(ExportAsync, onError: ex => _toasts.Error(ex));
        ClearLogsCommand = new AsyncRelayCommand(ClearAsync, onError: ex => _toasts.Error(ex));

        _activityLogger.EntryAdded += (_, entry) =>
        {
            Application.Current?.Dispatcher.InvokeAsync(() =>
            {
                if (MatchesFilter(entry))
                {
                    Entries.Insert(0, entry);
                    while (Entries.Count > 300)
                    {
                        Entries.RemoveAt(Entries.Count - 1);
                    }
                }
            });
        };
    }

    public async Task LoadLogsAsync()
    {
        LogSeverity? exactSeverity = SelectedSeverityFilter switch
        {
            "Info" => LogSeverity.Info,
            "Success" => LogSeverity.Success,
            "Warning" => LogSeverity.Warning,
            "Error" => LogSeverity.Error,
            _ => null
        };

        // Load full filtered set and enforce exact severity parity with live MatchesFilter()
        var items = await _activityLogger.GetRecentEntriesAsync(500, exactSeverity, SearchQuery);
        Entries.Clear();
        foreach (var item in items)
        {
            if (exactSeverity.HasValue && item.Severity != exactSeverity.Value)
            {
                continue;
            }
            Entries.Add(item);
            if (Entries.Count >= 300)
            {
                break;
            }
        }
    }

    private bool MatchesFilter(ActivityLogEntry entry)
    {
        if (SelectedSeverityFilter != "All" && !string.Equals(entry.Severity.ToString(), SelectedSeverityFilter, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        if (!string.IsNullOrWhiteSpace(SearchQuery))
        {
            var q = SearchQuery.Trim();
            return entry.Summary.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   entry.Category.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                   (entry.Details?.Contains(q, StringComparison.OrdinalIgnoreCase) ?? false);
        }
        return true;
    }

    private async Task ExportAsync()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export Redacted Diagnostic Logs",
            Filter = "Log File (*.log)|*.log|Text File (*.txt)|*.txt",
            FileName = $"LocalDrive-Diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.log"
        };
        if (dlg.ShowDialog() == true)
        {
            await _activityLogger.ExportLogsAsync(dlg.FileName);
            _toasts.Success("Logs Exported", $"Saved redacted diagnostics log to '{dlg.FileName}'.");
        }
    }

    private async Task ClearAsync()
    {
        await _activityLogger.ClearHistoryAsync();
        Entries.Clear();
        _toasts.Info("History Cleared", "Cleared activity log history.");
    }
}
