using System.Runtime.InteropServices;
using SkyVault.Core.Localization;

namespace SkyVault.App.Services;

public sealed class SystemTrayService : IDisposable
{
    private const int WM_APP = 0x8000;
    private const int WM_TRAYCALLBACK = WM_APP + 42;
    private const int WM_LBUTTONDBLCLK = 0x0203;
    private const int WM_LBUTTONUP = 0x0202;
    private const int WM_RBUTTONUP = 0x0205;

    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;
    private const uint NIF_INFO = 0x00000010;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_MODIFY = 0x00000001;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIIF_INFO = 0x00000001;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint MF_GRAYED = 0x00000001;
    private const uint TPM_RETURNCMD = 0x0100;
    private const uint TPM_RIGHTBUTTON = 0x0002;

    private const int CmdOpen = 1001;
    private const int CmdTogglePause = 1002;
    private const int CmdExit = 1003;

    private IntPtr _messageHwnd;
    private IntPtr _hIcon;
    private WndProcDelegate? _wndProcRef;
    private bool _added;
    private string _statusLine = string.Empty;
    private string _lastAppliedTip = string.Empty;
    private long _lastTipUpdateTick;
    private int _trayUpdateQueued;
    private bool _isQueuePaused;

    public event EventHandler? OpenRequested;
    public event EventHandler? TogglePauseRequested;
    public event EventHandler? ExitApplicationRequested;

    public void Initialize()
    {
        if (_added) return;

        _wndProcRef = WindowProc;
        string className = $"SkyVaultTrayHost_{Environment.ProcessId}";

        var wc = new WNDCLASSW
        {
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcRef),
            hInstance = GetModuleHandleW(null),
            lpszClassName = className
        };

        RegisterClassW(ref wc);
        _messageHwnd = CreateWindowExW(0, className, "SkyVaultTray", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
        _hIcon = CreateSkyVaultIconHandle();

        var nid = CreateBaseNotifyData();
        nid.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        nid.szTip = "SkyVault - Drone Footage Sync";
        _added = Shell_NotifyIconW(NIM_ADD, ref nid);
    }

    public void UpdateStatus(string statusLine, bool isPaused)
    {
        _statusLine = statusLine;
        _isQueuePaused = isPaused;
        if (!_added) return;

        string truncated = statusLine.Length > 120 ? statusLine[..120] : statusLine;
        if (string.Equals(truncated, _lastAppliedTip, StringComparison.Ordinal)) return;

        long now = Environment.TickCount64;
        // Throttle Shell_NotifyIconW IPC to explorer.exe (at most once per 2.5s unless paused/state transition)
        if (!isPaused && now - Interlocked.Read(ref _lastTipUpdateTick) < 2500)
        {
            return;
        }

        _lastAppliedTip = truncated;
        Interlocked.Exchange(ref _lastTipUpdateTick, now);

        // Dispatch Shell_NotifyIconW off the WinUI 3 UI thread so explorer.exe tray IPC never stalls XAML input!
        if (Interlocked.CompareExchange(ref _trayUpdateQueued, 1, 0) == 0)
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (!_added) return;
                    var nid = CreateBaseNotifyData();
                    nid.uFlags = NIF_TIP;
                    nid.szTip = _lastAppliedTip;
                    Shell_NotifyIconW(NIM_MODIFY, ref nid);
                }
                catch
                {
                }
                finally
                {
                    Interlocked.Exchange(ref _trayUpdateQueued, 0);
                }
            });
        }
    }

    public void ShowNotification(string title, string message)
    {
        if (!_added) return;

        string safeTitle = title.Length > 60 ? title[..60] : title;
        string safeMsg = message.Length > 240 ? message[..240] : message;

        ThreadPool.QueueUserWorkItem(_ =>
        {
            try
            {
                if (!_added) return;
                var nid = CreateBaseNotifyData();
                nid.uFlags = NIF_INFO;
                nid.szInfoTitle = safeTitle;
                nid.szInfo = safeMsg;
                nid.dwInfoFlags = NIIF_INFO;
                Shell_NotifyIconW(NIM_MODIFY, ref nid);
            }
            catch
            {
            }
        });
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WM_TRAYCALLBACK)
        {
            int mouseMsg = (int)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg is WM_LBUTTONDBLCLK or WM_LBUTTONUP)
            {
                OpenRequested?.Invoke(this, EventArgs.Empty);
                return IntPtr.Zero;
            }

            if (mouseMsg == WM_RBUTTONUP)
            {
                ShowContextMenu();
                return IntPtr.Zero;
            }
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        try
        {
            var loc = LocalizationService.Instance;
            string effectiveStatus = string.IsNullOrWhiteSpace(_statusLine) ? loc["TrayReady"] : _statusLine;
            AppendMenuW(hMenu, MF_STRING | MF_GRAYED, 0, effectiveStatus);
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING, CmdOpen, loc["TrayOpenGallery"]);
            AppendMenuW(hMenu, MF_STRING, CmdTogglePause, _isQueuePaused ? loc["TrayResumeSync"] : loc["TrayPauseSync"]);
            AppendMenuW(hMenu, MF_SEPARATOR, 0, null);
            AppendMenuW(hMenu, MF_STRING, CmdExit, loc["TrayExitFull"]);

            GetCursorPos(out var pt);
            SetForegroundWindow(_messageHwnd);

            int cmd = TrackPopupMenuEx(hMenu, TPM_RETURNCMD | TPM_RIGHTBUTTON, pt.X, pt.Y, _messageHwnd, IntPtr.Zero);
            switch (cmd)
            {
                case CmdOpen:
                    OpenRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case CmdTogglePause:
                    TogglePauseRequested?.Invoke(this, EventArgs.Empty);
                    break;
                case CmdExit:
                    ExitApplicationRequested?.Invoke(this, EventArgs.Empty);
                    break;
            }
        }
        finally
        {
            DestroyMenu(hMenu);
        }
    }

    private NOTIFYICONDATAW CreateBaseNotifyData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _messageHwnd,
        uID = 1,
        uCallbackMessage = WM_TRAYCALLBACK,
        hIcon = _hIcon,
        szTip = string.Empty,
        szInfo = string.Empty,
        szInfoTitle = string.Empty
    };

    private static IntPtr CreateSkyVaultIconHandle()
    {
        // Load standard crisp system application icon fallback + custom 16x16/32x32 DIB icon
        IntPtr std = LoadIconW(IntPtr.Zero, (IntPtr)32512); // IDI_APPLICATION fallback if custom fails
        try
        {
            const int size = 32;
            uint[] pixels = new uint[size * size];
            // Draw clean rounded Sky Cyan (#38BDF8) badge with white diamond vault emblem
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    double dx = Math.Abs(x - 15.5);
                    double dy = Math.Abs(y - 15.5);
                    if (dx <= 13 && dy <= 13 && (dx + dy <= 22))
                    {
                        bool isInnerDiamond = (dx + dy) <= 7.5 && (dx + dy) >= 4.0;
                        bool isCenterDot = (dx + dy) <= 2.0;
                        pixels[y * size + x] = (isInnerDiamond || isCenterDot) ? 0xFFFFFFFFu : 0xFF0284C7u;
                    }
                }
            }

            IntPtr colorBmp = CreateBitmap(size, size, 1, 32, pixels);
            IntPtr maskBmp = CreateBitmap(size, size, 1, 1, new byte[size * size / 8]);
            var iconInfo = new ICONINFO { fIcon = true, hbmColor = colorBmp, hbmMask = maskBmp };
            IntPtr created = CreateIconIndirect(ref iconInfo);
            DeleteObject(colorBmp);
            DeleteObject(maskBmp);
            return created != IntPtr.Zero ? created : std;
        }
        catch
        {
            return std;
        }
    }

    public void Dispose()
    {
        if (_added)
        {
            var nid = CreateBaseNotifyData();
            Shell_NotifyIconW(NIM_DELETE, ref nid);
            _added = false;
        }
        if (_hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
            _hIcon = IntPtr.Zero;
        }
        if (_messageHwnd != IntPtr.Zero)
        {
            DestroyWindow(_messageHwnd);
            _messageHwnd = IntPtr.Zero;
        }
    }

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSW
    {
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern ushort RegisterClassW(ref WNDCLASSW lpWndClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateWindowExW(uint exStyle, string className, string windowName, uint style,
        int x, int y, int width, int height, IntPtr hWndParent, IntPtr hMenu, IntPtr hInstance, IntPtr lpParam);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenuEx(IntPtr hmenu, uint fuFlags, int x, int y, IntPtr hwnd, IntPtr lptpm);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, uint[] lpBits);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, byte[] lpBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);
}
