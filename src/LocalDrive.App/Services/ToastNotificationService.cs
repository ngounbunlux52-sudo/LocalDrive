using System.Collections.ObjectModel;
using System.Windows;
using LocalDrive.Core.Errors;
using LocalDrive.Core.Models;
using LocalDrive.Infrastructure.Security;

namespace LocalDrive.App.Services;

public sealed record ToastItem(
    string Id,
    LogSeverity Severity,
    string Title,
    string Message);

public sealed class ToastNotificationService
{
    public ObservableCollection<ToastItem> ActiveToasts { get; } = new();

    public void Show(LogSeverity severity, string title, string message, int durationMs = 5200)
    {
        var safeTitle = SensitiveLogRedactor.Redact(title);
        var safeMessage = SensitiveLogRedactor.Redact(message);
        var item = new ToastItem(Guid.NewGuid().ToString("N"), severity, safeTitle, safeMessage);
        Application.Current?.Dispatcher.InvokeAsync(async () =>
        {
            ActiveToasts.Insert(0, item);
            while (ActiveToasts.Count > 4)
            {
                ActiveToasts.RemoveAt(ActiveToasts.Count - 1);
            }

            await Task.Delay(durationMs);
            ActiveToasts.Remove(item);
        });
    }

    public void Success(string title, string message) => Show(LogSeverity.Success, title, message);
    public void Info(string title, string message) => Show(LogSeverity.Info, title, message, 4200);
    public void Warning(string title, string message) => Show(LogSeverity.Warning, title, message, 6500);

    public void Error(Exception ex, string fallbackTitle = "Operation Failed")
    {
        var classified = ErrorClassifier.Classify(ex);
        var msg = string.IsNullOrWhiteSpace(classified.RecoveryAction)
            ? classified.Explanation
            : $"{classified.Explanation} {classified.RecoveryAction}";
        Show(LogSeverity.Error, string.IsNullOrWhiteSpace(classified.Title) ? fallbackTitle : classified.Title, msg, 8000);
    }

    public void Dismiss(ToastItem item)
    {
        Application.Current?.Dispatcher.InvokeAsync(() => ActiveToasts.Remove(item));
    }
}
