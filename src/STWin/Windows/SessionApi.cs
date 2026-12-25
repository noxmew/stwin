using System;
using System.ComponentModel;
using System.Runtime.InteropServices;

namespace STWin.Windows;

internal static class SessionApi
{
    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSIsChildSessionsEnabled([MarshalAs(UnmanagedType.Bool)] out bool enabled);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnableChildSessions([MarshalAs(UnmanagedType.Bool)] bool enable);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSGetChildSessionId(out uint id);
    [DllImport("wtsapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSEnumerateSessionsW(IntPtr server, uint reserved, uint version, out IntPtr sessions, out int count);
    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);
    [DllImport("wtsapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WTSLogoffSession(IntPtr server, uint id, [MarshalAs(UnmanagedType.Bool)] bool wait);

    public static bool IsEnabled()
    {
        if (!WTSIsChildSessionsEnabled(out var enabled)) throw Error("读取桌面分身能力失败");
        return enabled;
    }
    public static void Enable()
    {
        if (!IsEnabled() && !WTSEnableChildSessions(true)) throw Error("启用桌面分身失败");
    }
    public static uint? ChildId()
    {
        var success = WTSGetChildSessionId(out var id);
        var error = success ? 0 : Marshal.GetLastWin32Error();
        var child = DecodeChildQuery(success, id, error);
        if (!child.HasValue) return null;
        // Windows can retain the last child ID after that session has ended.
        // Only expose it while it is present in the live session list.
        if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var sessions, out var count))
            throw Error("读取桌面会话列表失败");
        try
        {
            var size = Marshal.SizeOf<SessionInfo>();
            for (var index = 0; index < count; index++)
                if (Marshal.PtrToStructure<SessionInfo>(IntPtr.Add(sessions, index * size)).Id == child.Value)
                    return child;
            return null;
        }
        finally { WTSFreeMemory(sessions); }
    }
    internal static uint? DecodeChildQuery(bool success, uint id, int error)
    {
        if (success) return id == uint.MaxValue ? null : id;
        // Windows also reports an absent child as ERROR_NOT_FOUND.
        // Do not infer absence from the output ID when other errors occur.
        if (error == 1168) return null;
        throw new Win32Exception(error, $"查询桌面分身失败（Windows {error}）：{new Win32Exception(error).Message}");
    }
    public static void Logoff(uint expectedId)
    {
        if (ChildId() != expectedId) throw new InvalidOperationException("桌面会话已变化，已取消结束操作。请重新连接后再试。");
        if (!WTSLogoffSession(IntPtr.Zero, expectedId, false)) throw Error("结束桌面分身失败");
    }
    private static Win32Exception Error(string operation)
    {
        var code = Marshal.GetLastWin32Error();
        return new Win32Exception(code, $"{operation}（Windows {code}）：{new Win32Exception(code).Message}");
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct SessionInfo
    {
        public uint Id;
        public IntPtr StationName;
        public int State;
    }
}
