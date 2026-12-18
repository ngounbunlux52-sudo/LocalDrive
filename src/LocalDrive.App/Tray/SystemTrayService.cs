using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using LocalDrive.Core.Interfaces;
using LocalDrive.Core.Models;

namespace LocalDrive.App.Tray;

/// <summary>
/// Pure Win32 Shell_NotifyIconW System Tray integration for WPF without requiring WinForms.
/// </summary>
public sealed class SystemTrayService : IDisposable
{
    private const int WM_APP = 0x8000;
    private const int WM_TRAYMESSAGE = WM_APP + 42;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;
    private const int WM_CONTEXTMENU = 0x007B;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private readonly IMountManager _mountManager;
    private readonly ITransferManager _transferManager;
    private readonly Action _openMainWindowAction;
    private readonly Func<Task> _exitApplicationAsync;

    private readonly object _traySync = new();
    private HwndSource? _hwndSource;
    private IntPtr _iconHandle = IntPtr.Zero;
    private NotifyIconData _nid;
    private bool _isAdded;
    private ContextMenu? _activeMenu;

    public SystemTrayService(
        IMountManager mountManager,
        ITransferManager transferManager,
        Action openMainWindowAction,
        Func<Task> exitApplicationAsync)
    {
        _mountManager = mountManager;
        _transferManager = transferManager;
        _openMainWindowAction = openMainWindowAction;
        _exitApplicationAsync = exitApplicationAsync;
    }

    public void Initialize()
    {
        if (_isAdded) return;

        var parameters = new HwndSourceParameters("LocalDriveTrayMessageWindow")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };

        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);

        _iconHandle = LoadApplicationTrayIcon();

        _nid = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwndSource.Handle,
            uID = 1001,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYMESSAGE,
            hIcon = _iconHandle,
            szTip = "LocalDrive — Cloud Virtual Drives"
        };

        _isAdded = Shell_NotifyIconW(NIM_ADD, ref _nid);

        _mountManager.MountStatesChanged += (_, _) => UpdateTooltip();
        _transferManager.TransfersUpdated += (_, _) => UpdateTooltip();
    }

    private void UpdateTooltip()
    {
        var states = _mountManager.GetActiveStates();
        var mounted = states.Count(s => s.Status == MountStatus.Mounted);
        var up = _transferManager.CurrentUploadSpeedBytesPerSec + states.Sum(s => s.UploadSpeedBytesPerSec);
        var down = _transferManager.CurrentDownloadSpeedBytesPerSec + states.Sum(s => s.DownloadSpeedBytesPerSec);

        var tip = $"LocalDrive ({mounted} mounted)\n↑ {ByteFormatter.FormatSpeed(up)} | ↓ {ByteFormatter.FormatSpeed(down)}";
        if (tip.Length >= 127) tip = tip[..126];

        lock (_traySync)
        {
            if (!_isAdded) return;
            _nid.szTip = tip;
            _nid.uFlags = NIF_TIP;
            Shell_NotifyIconW(NIM_MODIFY, ref _nid);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAYMESSAGE)
        {
            int eventId = lParam.ToInt32() & 0xFFFF;
            if (eventId == WM_LBUTTONDBLCLK)
            {
                handled = true;
                Application.Current?.Dispatcher.InvokeAsync(_openMainWindowAction);
            }
            else if (eventId is WM_RBUTTONUP or WM_CONTEXTMENU)
            {
                handled = true;
                Application.Current?.Dispatcher.InvokeAsync(ShowTrayContextMenu);
            }
        }
        return IntPtr.Zero;
    }

    private void ShowTrayContextMenu()
    {
        if (_hwndSource is not null)
        {
            SetForegroundWindow(_hwndSource.Handle);
        }

        var menu = new ContextMenu
        {
            FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
            FontSize = 13
        };

        var states = _mountManager.GetActiveStates();
        var mountedStates = states.Where(s => s.Status == MountStatus.Mounted).ToList();
        var upSpeed = _transferManager.CurrentUploadSpeedBytesPerSec + mountedStates.Sum(s => s.UploadSpeedBytesPerSec);
        var downSpeed = _transferManager.CurrentDownloadSpeedBytesPerSec + mountedStates.Sum(s => s.DownloadSpeedBytesPerSec);

        var openAppItem = new MenuItem { Header = "Open LocalDrive", FontWeight = FontWeights.SemiBold };
        openAppItem.Click += (_, _) => _openMainWindowAction();
        menu.Items.Add(openAppItem);

        var speedHeader = new MenuItem
        {
            Header = $"Speeds: ↑ {ByteFormatter.FormatSpeed(upSpeed)}   ↓ {ByteFormatter.FormatSpeed(downSpeed)}",
            IsEnabled = false
        };
        menu.Items.Add(speedHeader);
        menu.Items.Add(new Separator());

        var mountAllItem = new MenuItem { Header = "Mount All Configured Drives" };
        mountAllItem.Click += async (_, _) => await _mountManager.MountAllConfiguredAsync(false);
        menu.Items.Add(mountAllItem);

        var unmountAllItem = new MenuItem
        {
            Header = "Unmount All Drives Safely",
            IsEnabled = mountedStates.Count > 0
        };
        unmountAllItem.Click += async (_, _) =>
        {
            try
            {
                await _mountManager.UnmountAllAsync(flushPendingUploadsFirst: true);
            }
            catch
            {
                _openMainWindowAction();
            }
        };
        menu.Items.Add(unmountAllItem);

        if (mountedStates.Count > 0)
        {
            menu.Items.Add(new Separator());
            foreach (var drv in mountedStates)
            {
                var openDriveItem = new MenuItem
                {
                    Header = $"Open {drv.DriveLetter}: ({drv.VolumeName}) in File Explorer"
                };
                var letter = drv.DriveLetter;
                openDriveItem.Click += (_, _) =>
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "explorer.exe",
                        Arguments = $"\"{letter}:\\\"",
                        UseShellExecute = true
                    });
                };
                menu.Items.Add(openDriveItem);
            }
        }

        menu.Items.Add(new Separator());

        bool paused = _transferManager.IsQueuePaused;
        var pauseTransfersItem = new MenuItem
        {
            Header = paused ? "Resume Cloud Transfers" : "Pause Supported Transfers"
        };
        pauseTransfersItem.Click += async (_, _) =>
        {
            if (_transferManager.IsQueuePaused)
                await _transferManager.ResumeQueueAsync();
            else
                await _transferManager.PauseQueueAsync();
        };
        menu.Items.Add(pauseTransfersItem);

        menu.Items.Add(new Separator());

        var exitItem = new MenuItem { Header = "Exit LocalDrive" };
        exitItem.Click += async (_, _) => await _exitApplicationAsync();
        menu.Items.Add(exitItem);

        _activeMenu = menu;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
        menu.IsOpen = true;
    }

    private static IntPtr LoadApplicationTrayIcon()
    {
        var exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            var hIcon = ExtractIconW(IntPtr.Zero, exePath!, 0);
            if (hIcon != IntPtr.Zero && hIcon.ToInt64() != 1)
            {
                return hIcon;
            }
        }

        var icoFile = Path.Combine(AppContext.BaseDirectory, "Assets", "LocalDrive.ico");
        if (File.Exists(icoFile))
        {
            return LoadImageW(IntPtr.Zero, icoFile, 1, 32, 32, 0x00000010);
        }

        return LoadIconW(IntPtr.Zero, new IntPtr(32512)); // IDI_APPLICATION fallback
    }

    public void Dispose()
    {
        if (_activeMenu is not null)
        {
            _activeMenu.IsOpen = false;
        }

        if (_isAdded)
        {
            Shell_NotifyIconW(NIM_DELETE, ref _nid);
            _isAdded = false;
        }

        if (_iconHandle != IntPtr.Zero)
        {
            DestroyIcon(_iconHandle);
            _iconHandle = IntPtr.Zero;
        }

        _hwndSource?.Dispose();
        _hwndSource = null;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr ExtractIconW(IntPtr hInst, string lpszExeFileName, int nIconIndex);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string lpszName, uint uType, int cxDesired, int cyDesired, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
