using System.Runtime.InteropServices;

namespace AppTun.WinUI.Services;

internal sealed class TrayIconService : IDisposable
{
    private const uint WmApp = 0x8000;
    private const uint CallbackMessage = WmApp + 42;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint NimAdd = 0;
    private const uint NimModify = 1;
    private const uint NimDelete = 2;
    private const uint NimSetVersion = 4;
    private const uint NifMessage = 1;
    private const uint NifIcon = 2;
    private const uint NifTip = 4;
    private const uint NifInfo = 16;
    private const uint NotifyIconVersion4 = 4;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x0010;
    private const uint MfString = 0;
    private const uint MfSeparator = 0x0800;
    private const uint TpmRightButton = 0x0002;
    private const uint TpmReturnCommand = 0x0100;
    private const int OpenCommand = 1001;
    private const int ToggleCommand = 1002;
    private const int ExitCommand = 1003;

    private readonly WndProc _windowProcedure;
    private readonly string _windowClass;
    private readonly Func<bool> _isFilteringActive;
    private readonly IntPtr _instance;
    private readonly uint _taskbarCreatedMessage;
    private IntPtr _window;
    private IntPtr _icon;
    private bool _disposed;

    public TrayIconService(string installationDirectory, Func<bool> isFilteringActive)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(installationDirectory);
        _isFilteringActive = isFilteringActive;
        _windowProcedure = WindowProcedure;
        _instance = GetModuleHandle(null);
        _windowClass = $"AppTun.Tray.{Environment.ProcessId}";
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
        var windowClass = new WindowClass
        {
            Size = (uint)Marshal.SizeOf<WindowClass>(),
            Instance = _instance,
            ClassName = _windowClass,
            WindowProcedure = Marshal.GetFunctionPointerForDelegate(_windowProcedure)
        };
        if (RegisterClassEx(ref windowClass) == 0)
            throw new InvalidOperationException("The notification area window class could not be registered.");
        _window = CreateWindowEx(
            0,
            _windowClass,
            "AppTun notification area",
            0,
            0,
            0,
            0,
            0,
            IntPtr.Zero,
            IntPtr.Zero,
            _instance,
            IntPtr.Zero);
        if (_window == IntPtr.Zero)
            throw new InvalidOperationException("The notification area window could not be created.");
        var iconPath = Path.Combine(installationDirectory, "Assets", "AppTun.ico");
        _icon = LoadImage(IntPtr.Zero, iconPath, ImageIcon, 16, 16, LrLoadFromFile);
        if (_icon == IntPtr.Zero)
            throw new InvalidOperationException("The AppTun notification area icon could not be loaded.");
        AddIcon();
    }

    public event Action? OpenRequested;
    public event Action? ToggleRequested;
    public event Action? ExitRequested;

    public void ShowWarning(string message)
    {
        if (_disposed) return;
        var data = CreateData(NifInfo);
        data.InfoTitle = "AppTun";
        data.Info = message;
        data.InfoFlags = 2;
        ShellNotifyIcon(NimModify, ref data);
    }

    private void AddIcon()
    {
        var data = CreateData(NifMessage | NifIcon | NifTip);
        if (!ShellNotifyIcon(NimAdd, ref data))
            throw new InvalidOperationException("The notification area icon could not be added.");
        data.VersionOrTimeout = NotifyIconVersion4;
        ShellNotifyIcon(NimSetVersion, ref data);
    }

    private NotifyIconData CreateData(uint flags) => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        Window = _window,
        Id = 1,
        Flags = flags,
        CallbackMessage = CallbackMessage,
        Icon = _icon,
        Tip = Loc.GetString("Tray_ToolTip"),
        Info = string.Empty,
        InfoTitle = string.Empty
    };

    private IntPtr WindowProcedure(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == _taskbarCreatedMessage)
        {
            try { AddIcon(); } catch { }
            return IntPtr.Zero;
        }
        if (message != CallbackMessage) return DefWindowProc(window, message, wParam, lParam);
        var notification = (uint)lParam.ToInt64() & 0xFFFF;
        if (notification == WmLButtonDblClk)
        {
            OpenRequested?.Invoke();
            return IntPtr.Zero;
        }
        if (notification == WmRButtonUp)
        {
            ShowContextMenu();
            return IntPtr.Zero;
        }
        return DefWindowProc(window, message, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;
        try
        {
            AppendMenu(menu, MfString, OpenCommand, Loc.GetString("Tray_Open"));
            AppendMenu(menu, MfSeparator, 0, null);
            AppendMenu(
                menu,
                MfString,
                ToggleCommand,
                _isFilteringActive() ? Loc.GetString("Tray_Stop") : Loc.GetString("Tray_Start"));
            AppendMenu(menu, MfSeparator, 0, null);
            AppendMenu(menu, MfString, ExitCommand, Loc.GetString("Tray_Exit"));
            GetCursorPos(out var point);
            SetForegroundWindow(_window);
            var command = TrackPopupMenu(
                menu,
                TpmRightButton | TpmReturnCommand,
                point.X,
                point.Y,
                0,
                _window,
                IntPtr.Zero);
            switch (command)
            {
                case OpenCommand:
                    OpenRequested?.Invoke();
                    break;
                case ToggleCommand:
                    ToggleRequested?.Invoke();
                    break;
                case ExitCommand:
                    ExitRequested?.Invoke();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        var data = CreateData(0);
        ShellNotifyIcon(NimDelete, ref data);
        if (_icon != IntPtr.Zero) DestroyIcon(_icon);
        if (_window != IntPtr.Zero) DestroyWindow(_window);
        UnregisterClass(_windowClass, _instance);
        _icon = IntPtr.Zero;
        _window = IntPtr.Zero;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WindowClass
    {
        public uint Size;
        public uint Style;
        public IntPtr WindowProcedure;
        public int ClassExtra;
        public int WindowExtra;
        public IntPtr Instance;
        public IntPtr Icon;
        public IntPtr Cursor;
        public IntPtr Background;
        public string? MenuName;
        public string ClassName;
        public IntPtr SmallIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr Window;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string Tip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string Info;
        public uint VersionOrTimeout;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    private delegate IntPtr WndProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassEx(ref WindowClass windowClass);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool UnregisterClass(string className, IntPtr instance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        uint extendedStyle,
        string className,
        string windowName,
        uint style,
        int x,
        int y,
        int width,
        int height,
        IntPtr parent,
        IntPtr menu,
        IntPtr instance,
        IntPtr parameter);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport(
        "shell32.dll",
        EntryPoint = "Shell_NotifyIconW",
        CharSet = CharSet.Unicode,
        SetLastError = true)]
    private static extern bool ShellNotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImage(
        IntPtr instance,
        string name,
        uint type,
        int desiredWidth,
        int desiredHeight,
        uint load);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr icon);

    [DllImport("user32.dll")]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, uint id, string? text);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint TrackPopupMenu(
        IntPtr menu,
        uint flags,
        int x,
        int y,
        int reserved,
        IntPtr window,
        IntPtr rectangle);
}
