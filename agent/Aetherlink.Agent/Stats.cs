using System.Diagnostics;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Serilog;

namespace Aetherlink.Agent;

/// <summary>
///     训练机参数: CPU / 内存 / 磁盘 / 网卡 IP / 公网 IP / 每个游戏进程的 CPU 和内存. 每 5 秒发一次 stats 事件.
/// </summary>
public sealed partial class AgentHost
{
    private static readonly TimeSpan STATS_INTERVAL     = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PUBLIC_IP_INTERVAL = TimeSpan.FromMinutes(10);
    private static readonly string[] PUBLIC_IP_URLS     = ["https://4.ipw.cn", "https://api.ipify.org"];

    private (ulong Idle, ulong Total) lastCpu;
    private readonly Dictionary<int, (TimeSpan Cpu, DateTime At)> lastProcCpu = [];
    private string   publicIp   = string.Empty;
    private DateTime publicIpAt = DateTime.MinValue;

    private async Task StatsLoopAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await link.EventAsync("stats", CollectStats(), queue: false).ConfigureAwait(false);
                if (DateTime.UtcNow - publicIpAt > PUBLIC_IP_INTERVAL)
                {
                    publicIpAt = DateTime.UtcNow;
                    _ = Task.Run(RefreshPublicIpAsync, CancellationToken.None);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Log.Debug(ex, "[Stats] 发送失败");
            }

            await Task.Delay(STATS_INTERVAL, ct).ConfigureAwait(false);
        }
    }

    private async Task RefreshPublicIpAsync()
    {
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        foreach (var url in PUBLIC_IP_URLS)
        {
            try
            {
                var ip = (await http.GetStringAsync(url).ConfigureAwait(false)).Trim();
                if (ip.Length is > 0 and < 64)
                {
                    publicIp = ip;
                    return;
                }
            }
            catch (Exception ex)
            {
                Log.Debug("[Stats] 查公网 IP 失败 {Url}: {Message}", url, ex.Message);
            }
        }
    }

    private object CollectStats()
    {
        var cpu = CpuPercent();
        var mem = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        GlobalMemoryStatusEx(ref mem);

        var disks = DriveInfo.GetDrives()
                             .Where(d => d.DriveType == DriveType.Fixed && d.IsReady)
                             .Select(d => new { name = d.Name.TrimEnd('\\'), totalGb = Gb(d.TotalSize), freeGb = Gb(d.AvailableFreeSpace) })
                             .ToArray();

        var now   = DateTime.UtcNow;
        var cores = Environment.ProcessorCount;
        var procs = new List<object>();
        foreach (var g in games.Values.ToArray())
        {
            try
            {
                var p = g.Process;
                if (p.HasExited)
                    continue;
                p.Refresh();
                var t = p.TotalProcessorTime;
                double? pc = null;
                if (lastProcCpu.TryGetValue(g.Pid, out var prev) && now > prev.At)
                    pc = Math.Round((t - prev.Cpu).TotalMilliseconds / (now - prev.At).TotalMilliseconds / cores * 100, 1);
                lastProcCpu[g.Pid] = (t, now);
                procs.Add(new { pid = g.Pid, label = g.Label, cpu = pc, memMb = p.WorkingSet64 / 1024 / 1024 });
            }
            catch (Exception)
            {
                // 进程刚退出
            }
        }

        foreach (var pid in lastProcCpu.Keys.Where(k => !games.Values.Any(g => g.Pid == k)).ToArray())
            lastProcCpu.Remove(pid);

        return new
        {
            at = DateTimeOffset.Now.ToUnixTimeSeconds(),
            cpu, cores,
            cpuName = CpuName(),
            memTotalMb = mem.TotalPhys / 1024 / 1024,
            memUsedMb = (mem.TotalPhys - mem.AvailPhys) / 1024 / 1024,
            disks,
            ips = LocalIps(),
            publicIp,
            uptimeHours = Math.Round(Environment.TickCount64 / 3_600_000.0, 1),
            games = procs
        };
    }

    private double? CpuPercent()
    {
        if (!GetSystemTimes(out var idle, out var kernel, out var user))
            return null;
        var total = kernel + user; // kernel 已经包含 idle
        var prev  = lastCpu;
        lastCpu = (idle, total);
        if (prev.Total == 0 || total <= prev.Total)
            return null;
        var busy = 1 - (double)(idle - prev.Idle) / (total - prev.Total);
        return Math.Round(Math.Clamp(busy, 0, 1) * 100, 1);
    }

    private static string? cpuName;

    private static string CpuName()
    {
        if (cpuName != null)
            return cpuName;
        try
        {
            using var key = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            cpuName = (key?.GetValue("ProcessorNameString") as string)?.Trim() ?? string.Empty;
        }
        catch (Exception)
        {
            cpuName = string.Empty;
        }

        return cpuName;
    }

    private static string[] LocalIps()
    {
        try
        {
            return NetworkInterface.GetAllNetworkInterfaces()
                                   .Where(n => n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback)
                                   .SelectMany(n => n.GetIPProperties().UnicastAddresses)
                                   .Where(a => a.Address.AddressFamily == AddressFamily.InterNetwork)
                                   .Select(a => a.Address.ToString())
                                   .Where(ip => !ip.StartsWith("169.254."))
                                   .Distinct()
                                   .ToArray();
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static double Gb(long bytes) => Math.Round(bytes / 1024.0 / 1024 / 1024, 1);

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint  Length;
        public uint  MemoryLoad;
        public ulong TotalPhys;
        public ulong AvailPhys;
        public ulong TotalPageFile;
        public ulong AvailPageFile;
        public ulong TotalVirtual;
        public ulong AvailVirtual;
        public ulong AvailExtendedVirtual;
    }

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static partial bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);
}
