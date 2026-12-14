using System.ComponentModel;
using System.Runtime.InteropServices;

namespace LanMouse.App;

internal sealed class NotificationAreaIcon : IDisposable
{
    private const uint CallbackMessage = 0x8000 + 42;
    private const uint WmSysCommand = 0x0112;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDoubleClick = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint WmContextMenu = 0x007B;
    private const uint WmSetIcon = 0x0080;
    private const uint ScMinimize = 0xF020;
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;
    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;
    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x0010;
    private const uint PopupRightButton = 0x0002;
    private const uint PopupReturnCommand = 0x0100;
    private const uint PopupNoNotify = 0x0080;
    private const uint MenuString = 0x0000;
    private const uint MenuSeparator = 0x0800;
    private const uint OpenCommand = 1;
    private const uint HideCommand = 2;
    private const uint ExitCommand = 3;
    private const uint IconId = 1;
    private static readonly IntPtr IconSmall = IntPtr.Zero;
    private static readonly IntPtr IconBig = new(1);
    private static readonly UIntPtr SubclassId = new(0x4C4D);

    private readonly IntPtr _windowHandle;
    private readonly Action _showWindow;
    private readonly Action _hideWindow;
    private readonly Action _exit;
    private IntPtr _iconHandle;
    private readonly SubclassProcedure _subclassProcedure;
    private readonly uint _taskbarCreatedMessage;
    private bool _isAdded;
    private bool? _isDarkTheme;
    private bool _disposed;

    public NotificationAreaIcon(IntPtr windowHandle, string iconPath, Action showWindow, Action hideWindow, Action exit)
    {
        _windowHandle = windowHandle;
        _showWindow = showWindow;
        _hideWindow = hideWindow;
        _exit = exit;
        _iconHandle = LoadImage(IntPtr.Zero, iconPath, ImageIcon, 0, 0, LrLoadFromFile);
        if (_iconHandle == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Unable to load tray icon from {iconPath}.");

        _subclassProcedure = WindowProcedure;
        _taskbarCreatedMessage = RegisterWindowMessage("TaskbarCreated");
        if (!SetWindowSubclass(_windowHandle, _subclassProcedure, SubclassId, UIntPtr.Zero))
        {
            DestroyIcon(_iconHandle);
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to register the tray icon window handler.");
        }

        if (!AddIcon())
        {
            RemoveWindowSubclass(_windowHandle, _subclassProcedure, SubclassId);
            DestroyIcon(_iconHandle);
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to add Lan Mouse to the notification area.");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_isAdded)
        {
            var data = CreateData();
            Shell_NotifyIcon(NimDelete, ref data);
            _isAdded = false;
        }

        RemoveWindowSubclass(_windowHandle, _subclassProcedure, SubclassId);
        DestroyIcon(_iconHandle);
    }

    public void SetTheme(bool isDark)
    {
        if (_disposed || _isDarkTheme == isDark) return;

        var themedIcon = CreateThemedMouseIcon(isDark);
        var previousIcon = _iconHandle;
        _iconHandle = themedIcon;

        if (_isAdded)
        {
            var data = CreateData();
            if (!Shell_NotifyIcon(NimModify, ref data))
            {
                _iconHandle = previousIcon;
                DestroyIcon(themedIcon);
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to update the notification area icon.");
            }
        }

        SendMessage(_windowHandle, WmSetIcon, IconSmall, themedIcon);
        SendMessage(_windowHandle, WmSetIcon, IconBig, themedIcon);

        _isDarkTheme = isDark;
        if (previousIcon != IntPtr.Zero) DestroyIcon(previousIcon);
    }

    private bool AddIcon()
    {
        var data = CreateData();
        _isAdded = Shell_NotifyIcon(NimAdd, ref data);
        return _isAdded;
    }

    private NotifyIconData CreateData() => new()
    {
        Size = (uint)Marshal.SizeOf<NotifyIconData>(),
        WindowHandle = _windowHandle,
        Id = IconId,
        Flags = NifMessage | NifIcon | NifTip,
        CallbackMessage = CallbackMessage,
        IconHandle = _iconHandle,
        Tooltip = "Lan Mouse"
    };

    private static IntPtr CreateThemedMouseIcon(bool isDark)
    {
        const int size = 32;
        var pixels = new byte[size * size * 4];
        var body = isDark ? (byte)255 : (byte)32;
        var detail = isDark ? (byte)32 : (byte)255;

        for (var y = 0; y < size; y++)
        for (var x = 0; x < size; x++)
        {
            var bodyCoverage = 0;
            var wheelCoverage = 0;
            const int samples = 4;
            for (var sampleY = 0; sampleY < samples; sampleY++)
            for (var sampleX = 0; sampleX < samples; sampleX++)
            {
                var px = x + (sampleX + 0.5) / samples;
                var py = y + (sampleY + 0.5) / samples;
                var centerY = Math.Clamp(py, 8.0, 23.0);
                var dx = px - 16.0;
                var dy = py - centerY;
                if (dx * dx + dy * dy > 8.25 * 8.25) continue;

                if (Math.Abs(px - 16.0) <= 1.0 && py >= 4.0 && py <= 11.0)
                    wheelCoverage++;
                else
                    bodyCoverage++;
            }

            var offset = (y * size + x) * 4;
            if (bodyCoverage > 0)
            {
                var alpha = (byte)(bodyCoverage * 255 / (samples * samples));
                pixels[offset] = body;
                pixels[offset + 1] = body;
                pixels[offset + 2] = body;
                pixels[offset + 3] = alpha;
            }
            else if (wheelCoverage > 0)
            {
                var alpha = (byte)(wheelCoverage * 255 / (samples * samples));
                pixels[offset] = detail;
                pixels[offset + 1] = detail;
                pixels[offset + 2] = detail;
                pixels[offset + 3] = alpha;
            }
        }

        var bitmapInfo = new BitmapInfo
        {
            Header = new BitmapInfoHeader
            {
                Size = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                Width = size,
                Height = -size,
                Planes = 1,
                BitCount = 32,
                Compression = 0,
                SizeImage = (uint)pixels.Length
            }
        };
        var colorBitmap = CreateDIBSection(IntPtr.Zero, ref bitmapInfo, 0, out var pixelBuffer, IntPtr.Zero, 0);
        if (colorBitmap == IntPtr.Zero)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to create the themed tray icon bitmap.");

        IntPtr maskBitmap = IntPtr.Zero;
        try
        {
            Marshal.Copy(pixels, 0, pixelBuffer, pixels.Length);
            maskBitmap = CreateBitmap(size, size, 1, 1, IntPtr.Zero);
            if (maskBitmap == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to create the tray icon mask.");

            var iconInfo = new IconInfo { IsIcon = true, MaskBitmap = maskBitmap, ColorBitmap = colorBitmap };
            var icon = CreateIconIndirect(ref iconInfo);
            if (icon == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to create the themed tray icon.");
            return icon;
        }
        finally
        {
            if (maskBitmap != IntPtr.Zero) DeleteObject(maskBitmap);
            DeleteObject(colorBitmap);
        }
    }

    private IntPtr WindowProcedure(IntPtr windowHandle, uint message, IntPtr wParam, IntPtr lParam, UIntPtr subclassId, UIntPtr referenceData)
    {
        if (_taskbarCreatedMessage != 0 && message == _taskbarCreatedMessage)
        {
            _isAdded = false;
            AddIcon();
            return IntPtr.Zero;
        }

        if (message == WmSysCommand && ((uint)wParam.ToInt64() & 0xFFF0) == ScMinimize)
        {
            _hideWindow();
            return IntPtr.Zero;
        }

        if (message == CallbackMessage)
        {
            switch ((uint)lParam.ToInt64())
            {
                case WmLButtonUp:
                case WmLButtonDoubleClick:
                    _showWindow();
                    return IntPtr.Zero;
                case WmRButtonUp:
                case WmContextMenu:
                    ShowContextMenu();
                    return IntPtr.Zero;
            }
        }

        return DefSubclassProc(windowHandle, message, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        var menu = CreatePopupMenu();
        if (menu == IntPtr.Zero) return;

        try
        {
            AppendMenu(menu, MenuString, OpenCommand, "Open Lan Mouse");
            AppendMenu(menu, MenuString, HideCommand, "Hide to tray");
            AppendMenu(menu, MenuSeparator, 0, null);
            AppendMenu(menu, MenuString, ExitCommand, "Exit");

            GetCursorPos(out var cursorPosition);
            SetForegroundWindow(_windowHandle);
            var command = TrackPopupMenuEx(menu, PopupRightButton | PopupReturnCommand | PopupNoNotify, cursorPosition.X, cursorPosition.Y, _windowHandle, IntPtr.Zero);
            PostMessage(_windowHandle, 0, IntPtr.Zero, IntPtr.Zero);

            switch (command)
            {
                case OpenCommand:
                    _showWindow();
                    break;
                case HideCommand:
                    _hideWindow();
                    break;
                case ExitCommand:
                    _exit();
                    break;
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public IntPtr WindowHandle;
        public uint Id;
        public uint Flags;
        public uint CallbackMessage;
        public IntPtr IconHandle;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tooltip;
        public uint State;
        public uint StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint TimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid GuidItem;
        public IntPtr BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Point
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public BitmapInfoHeader Header;
        public uint Color;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)] public bool IsIcon;
        public uint HotspotX;
        public uint HotspotY;
        public IntPtr MaskBitmap;
        public IntPtr ColorBitmap;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate IntPtr SubclassProcedure(IntPtr windowHandle, uint message, IntPtr wParam, IntPtr lParam, UIntPtr subclassId, UIntPtr referenceData);

    [DllImport("user32.dll", EntryPoint = "LoadImageW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr LoadImage(IntPtr instance, string name, uint type, int width, int height, uint flags);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern IntPtr CreateBitmap(int width, int height, uint planes, uint bitsPerPixel, IntPtr bits);

    [DllImport("gdi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreateIconIndirect(ref IconInfo iconInfo);

    [DllImport("shell32.dll", EntryPoint = "Shell_NotifyIconW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr windowHandle, SubclassProcedure procedure, UIntPtr subclassId, UIntPtr referenceData);

    [DllImport("comctl32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr windowHandle, SubclassProcedure procedure, UIntPtr subclassId);

    [DllImport("comctl32.dll")]
    private static extern IntPtr DefSubclassProc(IntPtr windowHandle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint RegisterWindowMessage(string message);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, uint idNewItem, string? newItem);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr windowHandle, IntPtr parameters);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr windowHandle);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr windowHandle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SendMessage(IntPtr windowHandle, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr iconHandle);
}
