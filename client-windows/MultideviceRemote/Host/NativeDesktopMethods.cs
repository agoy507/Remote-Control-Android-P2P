using System.Runtime.InteropServices;
using System.Text;

namespace MultideviceRemote.Host;

/// <summary>
/// P/Invoke Win32 dasar untuk perpindahan desktop (Default <-> Winlogon/UAC),
/// pencegahan sleep saat sesi remote aktif, serta Secure Attention Sequence (SAS).
/// </summary>
internal static class NativeDesktopMethods
{
    public const uint DESKTOP_READOBJECTS = 0x0001;
    public const uint DESKTOP_CREATEWINDOW = 0x0002;
    public const uint DESKTOP_CREATEMENU = 0x0004;
    public const uint DESKTOP_HOOKCONTROL = 0x0008;
    public const uint DESKTOP_JOURNALRECORD = 0x0010;
    public const uint DESKTOP_JOURNALPLAYBACK = 0x0020;
    public const uint DESKTOP_ENUMERATE = 0x0040;
    public const uint DESKTOP_WRITEOBJECTS = 0x0080;
    public const uint DESKTOP_SWITCHDESKTOP = 0x0100;
    public const uint GENERIC_READ = 0x80000000;
    public const uint GENERIC_WRITE = 0x40000000;

    public const uint DesktopAccessAll =
        DESKTOP_READOBJECTS | DESKTOP_CREATEWINDOW | DESKTOP_CREATEMENU |
        DESKTOP_HOOKCONTROL | DESKTOP_ENUMERATE | DESKTOP_WRITEOBJECTS |
        DESKTOP_SWITCHDESKTOP | GENERIC_READ | GENERIC_WRITE;

    public const uint DesktopAccessFallback =
        DESKTOP_READOBJECTS | DESKTOP_CREATEWINDOW | DESKTOP_WRITEOBJECTS | DESKTOP_SWITCHDESKTOP;

    private const int UOI_NAME = 2;

    public const uint ES_SYSTEM_REQUIRED = 0x00000001;
    public const uint ES_DISPLAY_REQUIRED = 0x00000002;
    public const uint ES_CONTINUOUS = 0x80000000;

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr OpenInputDesktop(uint dwFlags, [MarshalAs(UnmanagedType.Bool)] bool fInherit, uint dwDesiredAccess);

    [DllImport("user32.dll", SetLastError = true)]
    public static extern IntPtr GetThreadDesktop(uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetThreadDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool CloseDesktop(IntPtr hDesktop);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetUserObjectInformationW(IntPtr hObj, int nIndex, byte[] pvInfo, int nLength, out int lpnLengthNeeded);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern uint SetThreadExecutionState(uint esFlags);

    [DllImport("sas.dll", SetLastError = true)]
    private static extern void SendSAS([MarshalAs(UnmanagedType.Bool)] bool asUser);

    public static string GetDesktopName(IntPtr hDesktop)
    {
        if (hDesktop == IntPtr.Zero) return string.Empty;
        var buffer = new byte[256];
        if (!GetUserObjectInformationW(hDesktop, UOI_NAME, buffer, buffer.Length, out int needed) || needed <= 2)
        {
            return string.Empty;
        }
        return Encoding.Unicode.GetString(buffer, 0, Math.Min(buffer.Length, needed) - 2);
    }

    /// <summary>
    /// Menyinkronkan thread aktif (capture/input) ke input desktop yang sedang tampil (misalnya Default <-> Winlogon).
    /// Hanya aman dipanggil dari thread khusus yang tidak memiliki window UI/WinUI.
    /// </summary>
    public static bool SyncThreadToInputDesktop(
        ref IntPtr assignedDesktopHandle,
        ref string currentDesktopName,
        out bool desktopSwitched,
        out int lastError)
    {
        desktopSwitched = false;
        lastError = 0;

        IntPtr hInput = OpenInputDesktop(0, false, DesktopAccessAll);
        if (hInput == IntPtr.Zero)
        {
            hInput = OpenInputDesktop(0, false, DesktopAccessFallback);
        }

        if (hInput == IntPtr.Zero)
        {
            lastError = Marshal.GetLastWin32Error();
            return false;
        }

        string nextName = GetDesktopName(hInput);
        if (string.IsNullOrEmpty(currentDesktopName))
        {
            currentDesktopName = GetDesktopName(GetThreadDesktop(GetCurrentThreadId()));
        }

        if (assignedDesktopHandle != IntPtr.Zero &&
            !string.IsNullOrEmpty(nextName) &&
            string.Equals(nextName, currentDesktopName, StringComparison.OrdinalIgnoreCase))
        {
            CloseDesktop(hInput);
            return true;
        }

        if (!SetThreadDesktop(hInput))
        {
            lastError = Marshal.GetLastWin32Error();
            CloseDesktop(hInput);
            return false;
        }

        if (assignedDesktopHandle != IntPtr.Zero)
        {
            CloseDesktop(assignedDesktopHandle);
        }

        assignedDesktopHandle = hInput;
        if (!string.Equals(nextName, currentDesktopName, StringComparison.OrdinalIgnoreCase))
        {
            desktopSwitched = !string.IsNullOrEmpty(currentDesktopName);
        }
        currentDesktopName = nextName;
        return true;
    }

    public static bool TrySendSecureAttentionSequence()
    {
        try
        {
            SendSAS(false);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
