using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Watcher.Capture;

[SupportedOSPlatform("windows")]
internal static class SessionDesktop
{
    [DllImport("wtsapi32.dll", ExactSpelling = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int session, int info, out IntPtr data, out int bytes);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr data);
    [DllImport("user32.dll")]
    private static extern IntPtr OpenInputDesktop(int flags, bool inherit, int access);
    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern bool GetUserObjectInformationW(IntPtr handle, int index, [Out, MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.U2)] char[] value, int bytes, out int needed);
    [DllImport("user32.dll")]
    private static extern bool CloseDesktop(IntPtr desktop);

    // Начало WTSINFOEXW уровня 1 на win-x64. Data выровнено по LARGE_INTEGER.
    [StructLayout(LayoutKind.Explicit)]
    private struct SessionHeader
    {
        [FieldOffset(0)] public int Level;
        [FieldOffset(8)] public int Session;
        [FieldOffset(12)] public int State;
        [FieldOffset(16)] public int Flags;
    }

    internal static bool IsUnlocked(int expected, int actual, int state, int flags) =>
        expected > 0 && expected == actual && state == 0 && flags == 1; // WTSActive и WTS_SESSIONSTATE_UNLOCK

    internal static bool Available(int session, string user)
    {
        const int WtsSessionInfoEx = 25, WtsUserName = 5;
        if (session <= 0 || !WTSQuerySessionInformationW(IntPtr.Zero, session, WtsSessionInfoEx, out var data, out int size)) return false;
        try
        {
            if (data == IntPtr.Zero || size < Marshal.SizeOf<SessionHeader>()) return false;
            var info = Marshal.PtrToStructure<SessionHeader>(data);
            if (info.Level != 1 || !IsUnlocked(session, info.Session, info.State, info.Flags)) return false;
        }
        finally { WTSFreeMemory(data); }
        if (!WTSQuerySessionInformationW(IntPtr.Zero, session, WtsUserName, out data, out size)) return false;
        try
        {
            if (size <= 2 || !string.Equals(Marshal.PtrToStringUni(data), user, StringComparison.OrdinalIgnoreCase)) return false;
        }
        finally { WTSFreeMemory(data); }
        const int ReadObjects = 1, ObjectName = 2;
        var desktop = OpenInputDesktop(0, false, ReadObjects);
        if (desktop == IntPtr.Zero) return false;
        try
        {
            var name = new char[64];
            return GetUserObjectInformationW(desktop, ObjectName, name, name.Length * sizeof(char), out _) &&
                string.Equals(new string(name).TrimEnd('\0'), "Default", StringComparison.OrdinalIgnoreCase);
        }
        finally { CloseDesktop(desktop); }
    }
}
