using System.Runtime.InteropServices;
using System.Text;
using Aetherlink.Agent;
using Serilog;
using Serilog.Events;

// 默认不弹控制台 (WinExe), 日志写 logs\agent-*.log; 调试时加 --console 显示输出
var hasConsole = args.Contains("--console") && (Native.AttachConsole(-1) || Native.AllocConsole());
if (hasConsole)
{
    try
    {
        Console.OutputEncoding = Encoding.UTF8;
    }
    catch (IOException)
    {
        // ignored
    }
}

var baseDir    = AppContext.BaseDirectory;
var configPath = args.FirstOrDefault(a => a.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) ?? Path.Combine(baseDir, "agent.json");
var verbose    = args.Contains("--verbose");

var logCfg = new LoggerConfiguration()
             .MinimumLevel.Is(verbose ? LogEventLevel.Debug : LogEventLevel.Information)
             .WriteTo.File(Path.Combine(baseDir, "logs", "agent-.log"), rollingInterval: RollingInterval.Day, retainedFileCountLimit: 14,
                           outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}");
if (hasConsole)
    logCfg = logCfg.WriteTo.Console(outputTemplate: "{Timestamp:HH:mm:ss} {Level:u3} {Message:lj}{NewLine}{Exception}");
Log.Logger = logCfg.CreateLogger();

// 一台机器只跑一个 agent (后台启动时防止重复开)
using var single = new Mutex(true, @"Local\Aetherlink.Agent", out var first);
if (!first)
{
    Log.Warning("已经有一个 Aetherlink.Agent 在运行, 退出");
    await Log.CloseAndFlushAsync();
    return 2;
}

try
{
    var cfg = AgentConfig.Load(configPath);
    Log.Information("Aetherlink.Agent {Version} 服务器 {Server}", AgentHost.Version, cfg.ServerUrl);

    using var cts = new CancellationTokenSource();
    if (hasConsole)
    {
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };
    }

    await new AgentHost(cfg).RunAsync(cts.Token);
    return 0;
}
catch (Exception ex)
{
    Log.Fatal(ex, "启动失败");
    return 1;
}
finally
{
    await Log.CloseAndFlushAsync();
}

internal static partial class Native
{
    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AttachConsole(int processId);

    [LibraryImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    internal static partial bool AllocConsole();
}
