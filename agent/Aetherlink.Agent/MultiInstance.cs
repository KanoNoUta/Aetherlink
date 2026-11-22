using System.Diagnostics;
using System.Runtime.InteropServices;
using Serilog;

namespace Aetherlink.Agent;

/// <summary>
///     解除游戏多开限制 (同 DailyRoutines「自动解除游戏多开限制」的思路):
///     游戏启动时会建命名互斥体 ...6AA83AB5-BAC4-4a36-9F66-A309770760CB_ffxiv_game00 / 01, 两个都在就不让开第三个.
///     DR 是在游戏进程里用 NtQueryInformationProcess(ProcessHandleInformation) 列自己的句柄, NtQueryObject 查类型/名字, CloseHandle 关掉.
///     这里在训练机上从外面做: 列游戏进程的句柄 → DuplicateHandle 拷过来查 → DUPLICATE_CLOSE_SOURCE 把游戏里那份关掉.
///     开新号前扫一遍所有游戏进程, 新开的进程启动后再补关几次.
/// </summary>
internal static partial class MultiInstance
{
    private const string MUTEX_MARK  = "_ffxiv_game";
    private const string GAME_PROC   = "ffxiv_dx11";

    private const int  PROCESS_HANDLE_INFORMATION   = 51;
    private const int  OBJECT_NAME_INFORMATION      = 1;
    private const int  OBJECT_TYPE_INFORMATION      = 2;
    private const uint STATUS_INFO_LENGTH_MISMATCH  = 0xC0000004;
    private const uint PROCESS_DUP_HANDLE           = 0x0040;
    private const uint PROCESS_QUERY_INFORMATION    = 0x0400;
    private const uint DUPLICATE_CLOSE_SOURCE       = 0x1;
    private const uint DUPLICATE_SAME_ACCESS        = 0x2;

    [StructLayout(LayoutKind.Sequential)]
    private struct HandleEntry
    {
        public nint  HandleValue;
        public nuint HandleCount;
        public nuint PointerCount;
        public uint  GrantedAccess;
        public uint  ObjectTypeIndex;
        public uint  HandleAttributes;
        public uint  Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public char*  Buffer;
    }

    /// <summary>关掉所有正在运行的游戏进程里的多开互斥体, 返回关掉的个数.</summary>
    public static int UnlockAll()
    {
        var closed = 0;
        foreach (var p in Process.GetProcessesByName(GAME_PROC))
        {
            using (p)
                closed += Unlock(p.Id);
        }

        return closed;
    }

    public static int Unlock(int pid)
    {
        var proc = OpenProcess(PROCESS_DUP_HANDLE | PROCESS_QUERY_INFORMATION, false, (uint)pid);
        if (proc == 0)
        {
            Log.Debug("[MultiInstance] 打不开进程 {Pid} ({Err})", pid, Marshal.GetLastPInvokeError());
            return 0;
        }

        var closed = 0;
        try
        {
            var self = GetCurrentProcess();
            foreach (var h in Handles(proc))
            {
                if (!DuplicateHandle(proc, h, self, out var dup, 0, false, DUPLICATE_SAME_ACCESS))
                    continue;
                try
                {
                    // 先查类型 (查类型不会卡住), 只对 Mutant 查名字
                    if (QueryString(dup, OBJECT_TYPE_INFORMATION) != "Mutant")
                        continue;
                    var name = QueryString(dup, OBJECT_NAME_INFORMATION);
                    if (name == null || !name.Contains(MUTEX_MARK, StringComparison.OrdinalIgnoreCase))
                        continue;
                }
                finally
                {
                    CloseHandle(dup);
                }

                if (DuplicateHandle(proc, h, 0, out _, 0, false, DUPLICATE_CLOSE_SOURCE))
                {
                    closed++;
                    Log.Information("[MultiInstance] 已解除 PID {Pid} 的多开互斥体 (句柄 0x{Handle:X})", pid, h);
                }
            }
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "[MultiInstance] 处理 PID {Pid} 失败", pid);
        }
        finally
        {
            CloseHandle(proc);
        }

        return closed;
    }

    /// <summary>新开的游戏进程: 互斥体是启动后才建的, 过几秒补关几次.</summary>
    public static void UnlockLater(int pid)
    {
        _ = Task.Run(async () =>
        {
            foreach (var delay in new[] { 3, 5, 10, 20 })
            {
                await Task.Delay(TimeSpan.FromSeconds(delay)).ConfigureAwait(false);
                try
                {
                    using var p = Process.GetProcessById(pid);
                    if (p.HasExited)
                        return;
                }
                catch (ArgumentException)
                {
                    return;
                }

                if (Unlock(pid) > 0)
                    return;
            }
        });
    }

    private static unsafe List<nint> Handles(nint proc)
    {
        var size = 0x10000u;
        while (true)
        {
            var buf = NativeMemory.Alloc(size);
            try
            {
                uint need;
                var st = (uint)NtQueryInformationProcess(proc, PROCESS_HANDLE_INFORMATION, buf, size, &need);
                if (st == STATUS_INFO_LENGTH_MISMATCH)
                {
                    size = Math.Max(size * 2, need + 0x1000);
                    if (size > 64 * 1024 * 1024)
                        return [];
                    continue;
                }

                if (st != 0)
                    return [];

                // PROCESS_HANDLE_SNAPSHOT_INFORMATION { NumberOfHandles, Reserved, Handles[] }
                var count   = (long)*(nuint*)buf;
                var entries = (HandleEntry*)((byte*)buf + 2 * sizeof(nuint));
                var list    = new List<nint>((int)Math.Min(count, 100000));
                for (long i = 0; i < count; i++)
                    list.Add(entries[i].HandleValue);
                return list;
            }
            finally
            {
                NativeMemory.Free(buf);
            }
        }
    }

    private static unsafe string? QueryString(nint handle, int infoClass)
    {
        const uint size = 0x1000;
        var        buf  = stackalloc byte[(int)size];
        uint       len;
        if (NtQueryObject(handle, infoClass, buf, size, &len) != 0)
            return null;
        // OBJECT_NAME_INFORMATION / OBJECT_TYPE_INFORMATION 都以 UNICODE_STRING 开头
        var us = (UnicodeString*)buf;
        return us->Buffer == null || us->Length == 0 ? string.Empty : new string(us->Buffer, 0, us->Length / 2);
    }

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryInformationProcess(nint processHandle, int processInformationClass, void* processInformation, uint processInformationLength, uint* returnLength);

    [LibraryImport("ntdll.dll")]
    private static unsafe partial int NtQueryObject(nint handle, int objectInformationClass, void* objectInformation, uint objectInformationLength, uint* returnLength);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    private static partial nint OpenProcess(uint desiredAccess, [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint processId);

    [LibraryImport("kernel32.dll")]
    private static partial nint GetCurrentProcess();

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool DuplicateHandle(nint sourceProcess, nint sourceHandle, nint targetProcess, out nint targetHandle, uint desiredAccess,
                                                [MarshalAs(UnmanagedType.Bool)] bool inheritHandle, uint options);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool CloseHandle(nint handle);
}
