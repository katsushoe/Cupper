using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;
using Cupper.Core.Ipc;

namespace CupperTray;

internal enum ReceiverState { Stopped, Running, Unresponsive }

internal static class Receiver
{
    private static bool Exists()
    {
        using var handle = Mutex.TryOpenExisting(CupperSingleInstance.ForPipe(CupperPipe.ReceiveServicePipeName),
            out var mutex) ? mutex : null;
        return handle != null;
    }

    private static async Task SendAsync(string command)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        var ct = timeout.Token;
        using var pipe = new NamedPipeClientStream(".", CupperPipe.ReceiveServicePipeName,
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        await pipe.ConnectAsync(1200, ct);
        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(new PipeRequest { Cmd = command }).AsMemory(), ct);
        var line = await reader.ReadLineAsync(ct);
        if (line == null || JsonSerializer.Deserialize<PipeResponse>(line)?.Ok != true)
            throw new IOException("受信サーバーから正常な応答がありません。");
    }

    internal static async Task<ReceiverState> StateAsync()
    {
        if (!Exists()) return ReceiverState.Stopped;
        try
        {
            await SendAsync("ping");
            return ReceiverState.Running;
        }
        catch (Exception ex) when (ex is IOException or TimeoutException or OperationCanceledException)
        {
            return Exists() ? ReceiverState.Unresponsive : ReceiverState.Stopped;
        }
    }

    internal static async Task StartAsync(string executable)
    {
        if (Exists()) return;
        using var process = Process.Start(new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(executable)!
        }) ?? throw new IOException("受信サーバーを起動できません。");
        var timer = Stopwatch.StartNew();
        while (timer.Elapsed < TimeSpan.FromSeconds(30))
        {
            await Task.Delay(250);
            if (await StateAsync() == ReceiverState.Running) return;
            if (process.HasExited) throw new IOException($"受信サーバーが終了しました（終了コード {process.ExitCode}）。");
        }
        throw new TimeoutException("起動を確認できませんでした。");
    }

    internal static async Task StopAsync()
    {
        if (!Exists()) return;
        await SendAsync("stop");
        for (var i = 0; i < 120 && Exists(); i++) await Task.Delay(250);
        if (Exists()) throw new TimeoutException("停止を確認できませんでした。");
    }
}
