using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using QuestDay.Models;

namespace QuestDay.Services;

/// <summary>
/// Pure Win32 Shell_NotifyIconW system tray service attached directly to MainWindow's HwndSource.
/// Zero extra windows, zero WinForms dependency, auto re-registers on Explorer TaskbarCreated.
/// </summary>
public sealed class TrayService : IDisposable
{
    private const int WM_USER = 0x0400;
    private const int WM_TRAYICON = WM_USER + 101;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint IMAGE_ICON = 1;
    private const uint LR_LOADFROMFILE = 0x00000010;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATA lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ExtractIconExW(string lpszFile, int nIconIndex, IntPtr[]? phiconLarge, IntPtr[]? phiconSmall, uint nIcons);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImageW(IntPtr hInst, string name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    private readonly uint _taskbarCreatedMsg;
    private readonly ContextMenu _contextMenu;
    private HwndSource? _hwndSource;
    private IntPtr _hwnd;
    private IntPtr _hIcon;
    private string _tooltip = "QuestDay · RPG Takvim & Görev Widget'ı";
    private bool _isAdded;
    private bool _disposed;

    public event Action? ToggleVisibilityRequested;
    public event Action? ShowWindowRequested;
    public event Action? ToggleCompactRequested;
    public event Action<WidgetPinMode>? PinModeRequested;
    public event Action? ExitRequested;

    public TrayService()
    {
        _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
        _hIcon = LoadNativeAppIcon();
        _contextMenu = BuildContextMenu();
    }

    public void Attach(Window hostWindow)
    {
        if (_disposed || _hwndSource != null) return;
        _hwnd = new WindowInteropHelper(hostWindow).Handle;
        if (_hwnd == IntPtr.Zero) return;

        _hwndSource = HwndSource.FromHwnd(_hwnd);
        _hwndSource?.AddHook(WndProc);
        AddTrayIcon();
    }

    public void UpdateTooltip(int level, string rankTitle, int todayPercent)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        string text = $"QuestDay · Lv.{level} {rankTitle} (Bugün %{todayPercent})";
        _tooltip = text.Length <= 120 ? text : text[..120];

        if (!_isAdded)
        {
            AddTrayIcon();
            return;
        }

        var data = CreateNotifyData(NIF_TIP);
        Shell_NotifyIconW(NIM_MODIFY, ref data);
    }

    private void AddTrayIcon()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        var data = CreateNotifyData(NIF_MESSAGE | NIF_ICON | NIF_TIP);
        _isAdded = Shell_NotifyIconW(NIM_ADD, ref data);
    }

    private NOTIFYICONDATA CreateNotifyData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _hwnd,
        uID = 1,
        uFlags = flags,
        uCallbackMessage = WM_TRAYICON,
        hIcon = _hIcon,
        szTip = _tooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_TRAYICON)
        {
            int mouseMsg = lParam.ToInt32() & 0xFFFF;
            if (mouseMsg == WM_LBUTTONUP || mouseMsg == WM_LBUTTONDBLCLK)
            {
                ShowWindowRequested?.Invoke();
                handled = true;
            }
            else if (mouseMsg == WM_RBUTTONUP)
            {
                ShowContextMenu();
                handled = true;
            }
        }
        else if (_taskbarCreatedMsg != 0 && (uint)msg == _taskbarCreatedMsg)
        {
            _isAdded = false;
            AddTrayIcon();
        }

        return IntPtr.Zero;
    }

    private void ShowContextMenu()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        SetForegroundWindow(_hwnd);
        _contextMenu.IsOpen = true;
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu
        {
            Style = Application.Current?.TryFindResource("DiscordContextMenuStyle") as Style
        };

        var normalStyle = Application.Current?.TryFindResource("DiscordMenuItemStyle") as Style;
        var dangerStyle = Application.Current?.TryFindResource("DiscordDangerMenuItemStyle") as Style;
        var sepStyle = Application.Current?.TryFindResource("DiscordMenuSeparatorStyle") as Style;

        MenuItem Item(string header, Action click, bool isDanger = false)
        {
            var mi = new MenuItem
            {
                Header = header,
                Style = isDanger ? dangerStyle : normalStyle
            };
            mi.Click += (_, _) => click();
            return mi;
        }

        Separator Sep() => new() { Style = sepStyle };

        menu.Items.Add(Item("Aç / Öne Getir", () => ShowWindowRequested?.Invoke()));
        menu.Items.Add(Item("Göster / Gizle", () => ToggleVisibilityRequested?.Invoke()));
        menu.Items.Add(Item("Kompakt / Takvim Modu", () => ToggleCompactRequested?.Invoke()));
        menu.Items.Add(Sep());
        menu.Items.Add(Item("Masaüstüne Sabitle", () => PinModeRequested?.Invoke(WidgetPinMode.DesktopPinned)));
        menu.Items.Add(Item("Her Zaman Üstte", () => PinModeRequested?.Invoke(WidgetPinMode.AlwaysOnTop)));
        menu.Items.Add(Item("Normal Pencere", () => PinModeRequested?.Invoke(WidgetPinMode.Normal)));
        menu.Items.Add(Sep());
        menu.Items.Add(Item("QuestDay'den Çık", () => ExitRequested?.Invoke(), isDanger: true));

        return menu;
    }

    private static IntPtr LoadNativeAppIcon()
    {
        string appDataDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "QuestDay");
        string baseDir = AppContext.BaseDirectory;
        string[] candidateIcos =
        [
            Path.Combine(appDataDir, "custom_logo.ico"),
            Path.Combine(baseDir, "questday.ico"),
            Path.Combine(baseDir, "Assets", "questday.ico")
        ];

        foreach (string icoPath in candidateIcos)
        {
            if (File.Exists(icoPath))
            {
                IntPtr h = LoadImageW(IntPtr.Zero, icoPath, IMAGE_ICON, 32, 32, LR_LOADFROMFILE);
                if (h != IntPtr.Zero) return h;
            }
        }

        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            var small = new IntPtr[1];
            var large = new IntPtr[1];
            uint count = ExtractIconExW(exePath, 0, large, small, 1);
            if (count > 0)
            {
                if (large[0] != IntPtr.Zero && small[0] != IntPtr.Zero)
                {
                    DestroyIcon(large[0]);
                    return small[0];
                }
                if (small[0] != IntPtr.Zero) return small[0];
                if (large[0] != IntPtr.Zero) return large[0];
            }
        }

        return IntPtr.Zero;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_isAdded && _hwnd != IntPtr.Zero)
            {
                var data = CreateNotifyData(0);
                Shell_NotifyIconW(NIM_DELETE, ref data);
                _isAdded = false;
            }
        }
        catch { }

        try
        {
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;
        }
        catch { }

        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
    }
}
