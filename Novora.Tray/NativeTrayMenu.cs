using System.ComponentModel;
using System.Runtime.InteropServices;

namespace Novora.Tray;

internal sealed class NativeTrayMenu : IDisposable
{
    internal const int OpenControlCenter = 1001;
    internal const int OpenBrowser = 1002;
    internal const int CopyLanAddress = 1003;
    internal const int OpenLanBrowser = 1004;
    internal const int StartService = 1005;
    internal const int StopService = 1006;
    internal const int RestartService = 1007;
    internal const int OpenLogs = 1008;
    internal const int OpenBackups = 1009;
    internal const int OpenUpdates = 1010;
    internal const int CheckUpdates = 1011;
    internal const int ToggleAutoUpdate = 1012;
    internal const int OpenSystemSettings = 1013;
    internal const int OpenWindowsSetup = 1014;
    internal const int ExitTray = 1015;

    private const uint MfString = 0x0000;
    private const uint MfPopup = 0x0010;
    private const uint MfSeparator = 0x0800;
    private const uint MfByCommand = 0x0000;
    private const uint MfEnabled = 0x0000;
    private const uint MfGrayed = 0x0001;
    private const uint MfChecked = 0x0008;
    private const uint TpmReturndcmd = 0x0100;
    private const uint TpmRightbutton = 0x0002;
    private const uint WmNull = 0x0000;

    private readonly IntPtr handle;
    private readonly IntPtr serviceMenu;
    private readonly IntPtr lanMenu;
    private readonly IntPtr operationsMenu;
    private readonly IntPtr updatesMenu;
    private readonly IntPtr windowsMenu;
    private readonly MenuOwner owner;
    private bool disposed;

    public NativeTrayMenu(bool autoUpdateEnabled)
    {
        owner = new MenuOwner();
        handle = CreatePopupMenu();
        if (handle == IntPtr.Zero)
        {
            owner.Dispose();
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建托盘菜单。");
        }

        try
        {
            AppendCommand(handle, OpenControlCenter, "打开控制中心(&O)");
            AppendCommand(handle, OpenBrowser, "在浏览器中打开(&B)");

            lanMenu = CreateSubmenu(handle, "局域网访问(&N)");
            AppendCommand(lanMenu, CopyLanAddress, "复制访问地址");
            AppendCommand(lanMenu, OpenLanBrowser, "在浏览器中打开");

            AppendSeparator(handle);

            serviceMenu = CreateSubmenu(handle, "服务控制");
            AppendCommand(serviceMenu, StartService, "启动服务");
            AppendCommand(serviceMenu, StopService, "停止服务");
            AppendCommand(serviceMenu, RestartService, "重启服务");

            operationsMenu = CreateSubmenu(handle, "日志与备份");
            AppendCommand(operationsMenu, OpenLogs, "查看日志(&L)");
            AppendCommand(operationsMenu, OpenBackups, "备份与恢复(&R)");

            updatesMenu = CreateSubmenu(handle, "软件更新");
            AppendCommand(updatesMenu, OpenUpdates, "软件更新(&U)");
            AppendCommand(updatesMenu, CheckUpdates, "立即检查更新");
            AppendCommand(updatesMenu, ToggleAutoUpdate, "自动检查更新");

            windowsMenu = CreateSubmenu(handle, "Windows 设置");
            AppendCommand(windowsMenu, OpenSystemSettings, "Windows 设置(&S)");
            AppendCommand(windowsMenu, OpenWindowsSetup, "初始化与修复(&I)");

            AppendSeparator(handle);
            AppendCommand(handle, ExitTray, "退出托盘(&X)");
            SetAutoUpdateChecked(autoUpdateEnabled);
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public void ShowAtCursor(Action<int> commandHandler)
    {
        if (disposed) return;
        if (!GetCursorPos(out var cursor)) return;

        SetForegroundWindow(owner.Handle);
        var command = TrackPopupMenuEx(handle, TpmReturndcmd | TpmRightbutton, cursor.X, cursor.Y, owner.Handle, IntPtr.Zero);
        PostMessage(owner.Handle, WmNull, IntPtr.Zero, IntPtr.Zero);
        if (command != 0) commandHandler(command);
    }

    public void SetServiceState(TrayServiceState state, bool operating)
    {
        if (disposed) return;
        SetEnabled(StartService, !operating && state == TrayServiceState.Stopped);
        SetEnabled(StopService, !operating && state == TrayServiceState.Running);
        SetEnabled(RestartService, !operating && state == TrayServiceState.Running);
    }

    public void SetAutoUpdateChecked(bool enabled)
    {
        if (disposed) return;
        CheckMenuItem(updatesMenu, ToggleAutoUpdate, MfByCommand | (enabled ? MfChecked : 0));
    }

    private void SetEnabled(int command, bool enabled)
    {
        EnableMenuItem(handle, (uint)command, MfByCommand | (enabled ? MfEnabled : MfGrayed));
        EnableMenuItem(serviceMenu, (uint)command, MfByCommand | (enabled ? MfEnabled : MfGrayed));
    }

    private static IntPtr CreateSubmenu(IntPtr parent, string text)
    {
        var submenu = CreatePopupMenu();
        if (submenu == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "无法创建托盘子菜单。");
        if (!AppendMenu(parent, MfPopup, unchecked((nuint)submenu.ToInt64()), text))
        {
            DestroyMenu(submenu);
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法添加托盘子菜单。");
        }
        return submenu;
    }

    private static void AppendCommand(IntPtr menu, int command, string text)
    {
        if (!AppendMenu(menu, MfString, (nuint)command, text))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法添加托盘菜单项。");
    }

    private static void AppendSeparator(IntPtr menu)
    {
        if (!AppendMenu(menu, MfSeparator, 0, string.Empty))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "无法添加托盘菜单分隔线。");
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        owner.Dispose();
        DestroyMenu(handle);
    }

    private sealed class MenuOwner : NativeWindow, IDisposable
    {
        public MenuOwner()
        {
            CreateHandle(new CreateParams
            {
                Caption = "NovoraTrayMenuOwner",
                ClassName = "STATIC",
                Style = 0
            });
        }

        public void Dispose() => DestroyHandle();
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenu(IntPtr menu, uint flags, nuint itemId, string text);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr owner, IntPtr parameters);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint EnableMenuItem(IntPtr menu, uint item, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint CheckMenuItem(IntPtr menu, int item, uint flags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct POINT
    {
        public readonly int X;
        public readonly int Y;

        public POINT(int x, int y) => (X, Y) = (x, y);
    }
}
