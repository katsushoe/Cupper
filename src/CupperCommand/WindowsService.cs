using System.Diagnostics;
using System.Runtime.Versioning;
using System.ServiceProcess;
using System.Text.Json;
using Cupper.Core;
using Cupper.Core.Ipc;

namespace CupperCommand;

[SupportedOSPlatform("windows")]
internal static class WindowsService
{
    private const string Name = "CupperService";
    private static readonly string Bin = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Akatsukisoft", "Cupper", "bin");

    internal static bool InstalledLayout =>
        Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory).Equals(Bin, StringComparison.OrdinalIgnoreCase)
        && CupperPipe.ReceiveServicePipeName == CupperPipe.ReceiveServicePipe;

    internal static async Task<int> ControlAsync(string verb)
    {
        using var controller = new ServiceController(Name);
        if (verb == "register")
        {
            var exe = Path.Combine(Bin, "service", "CupperService.exe");
            if (!File.Exists(exe)) throw new FileNotFoundException("MSI 版をインストールしてください。");
            return await RunScAsync("create", Name, "binPath=", $"\"{exe}\" --service", "start=", "auto");
        }

        var state = controller.Status;
        if (verb == "unregister")
        {
            if (state != ServiceControllerStatus.Stopped)
                throw new InvalidOperationException("先にサービスを停止してください。");
            return await RunScAsync("delete", Name);
        }
        var target = verb switch
        {
            "start" or "resume" => ServiceControllerStatus.Running,
            "stop" => ServiceControllerStatus.Stopped,
            "pause" => ServiceControllerStatus.Paused,
            "status" => state,
            _ => throw new ArgumentException("service コマンドが不正です。")
        };
        if (state != target)
        {
            switch (verb)
            {
                case "start": controller.Start(); break;
                case "stop": controller.Stop(false); break;
                case "pause": controller.Pause(); break;
                case "resume": controller.Continue(); break;
            }
            controller.WaitForStatus(target, TimeSpan.FromSeconds(50));
        }
        Console.WriteLine(JsonSerializer.Serialize(new { app = Name, status = controller.Status.ToString() }));
        return 0;
    }

    private static async Task<int> RunScAsync(params string[] args)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "sc.exe")) { UseShellExecute = false };
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("sc.exe の起動に失敗しました。");
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return process.ExitCode;
    }
}
