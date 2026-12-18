using LocalDrive.Core.Interfaces;
using Microsoft.Win32;

namespace LocalDrive.Infrastructure.SystemIntegration;

public sealed class StartupRegistrationService : IStartupRegistrationService
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LocalDrive";

    public bool IsRegisteredForStartup()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: false);
            var val = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(val);
        }
        catch
        {
            return false;
        }
    }

    public void SetStartupRegistration(bool enabled, string executablePath, string arguments = "--minimized")
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
            ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);

        if (enabled)
        {
            var fullExe = Path.GetFullPath(executablePath);
            var command = string.IsNullOrWhiteSpace(arguments)
                ? $"\"{fullExe}\""
                : $"\"{fullExe}\" {arguments}";
            key.SetValue(ValueName, command, RegistryValueKind.String);
        }
        else
        {
            if (key.GetValue(ValueName) is not null)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
            }
        }
    }
}
