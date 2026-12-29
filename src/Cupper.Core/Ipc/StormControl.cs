using System.Diagnostics;
using System.IO.Pipes;
using System.Text.Json;

namespace Cupper.Core.Ipc;

/// <summary>名前付きパイプの応答とプロセスの状態。</summary>
public enum StormState { Stopped, Running, Unresponsive }

/// <summary>トレイと CLI が共用する CupperStorm の起動・停止処理。</summary>
public static class StormControl
{
    public static async Task<PipeResponse?> SendAsync(string command, Dictionary<string, object>? args = null, int timeoutSeconds = 4)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(timeoutSeconds));
        var ct = deadline.Token;
        using var pipe = new NamedPipeClientStream(".", CupperPipe.StormCommandPipeName,
            PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        try { await pipe.ConnectAsync(1200, ct); }
        catch (TimeoutException) { return null; }

        using var reader = new StreamReader(pipe, leaveOpen: true);
        using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
        await writer.WriteLineAsync(JsonSerializer.Serialize(new PipeRequest { Cmd = command, Args = args }).AsMemory(), ct);
        var line = await reader.ReadLineAsync(ct);
        return line == null ? throw new IOException("CupperStorm が接続を閉じました。") : JsonSerializer.Deserialize<PipeResponse>(line);
    }

    private static async Task<int?> RequestAsync(string command)
    {
        var response = await SendAsync(command);
        if (response == null) return null;
        if (!response.Ok || response.Data is not JsonElement data ||
            !data.TryGetProperty("pid", out var pid) || !pid.TryGetInt32(out var id) || id <= 0 ||
            (command == "status" && (!data.TryGetProperty("app", out var app) || app.GetString() != "CupperStorm")))
            throw new IOException("CupperStorm の応答を確認できません。");
        return id;
    }

    /// <summary>
    /// 接続できなくても Storm が居るか。高負荷で接続が間に合わないときに「停止中」と誤判定し、
    /// 二つ目を起動するのを防ぐ。
    /// </summary>
    private static bool StartingOrBusy()
    {
        // 列挙はパイプに接続しないため、待ち受けを消費しない。
        if (OperatingSystem.IsWindows() && Directory.EnumerateFiles(@"\\.\pipe\")
            .Any(p => p.EndsWith(@"\" + CupperPipe.StormCommandPipeName, StringComparison.OrdinalIgnoreCase))) return true;
        if (CupperPipe.HasSuffix) return false;
        using var self = Process.GetCurrentProcess();
        var processes = Process.GetProcessesByName("CupperStorm");
        try { return processes.Any(p => IsTarget(p, self.SessionId)); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    /// <summary>操作対象の配置先で動く Storm か。別の配置先は数えず、パスを読めなければ二重起動を避けるため対象とみなす。</summary>
    private static bool IsTarget(Process process, int sessionId)
    {
        try
        {
            if (process.SessionId != sessionId || process.HasExited) return false;
            var exe = process.MainModule?.FileName;
            return exe == null || CupperSingleInstance.HashPath(StormInstallation.RootOf(exe))
                == CupperSingleInstance.HashPath(CupperPipe.StormRoot);
        }
        catch (InvalidOperationException) { return false; } // 確認中に終了した
        catch (System.ComponentModel.Win32Exception) { return true; }
    }

    /// <summary>接続できない場合は同じセッションの起動中プロセスも確認する。</summary>
    public static async Task<StormState> StateAsync()
    {
        try
        {
            if (await RequestAsync("status") != null) return StormState.Running;
            return StartingOrBusy() ? StormState.Unresponsive : StormState.Stopped;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or JsonException)
        {
            return StormState.Unresponsive;
        }
    }

    /// <summary>
    /// 起動済みなら再利用し、応答を確認してから戻る。待つ上限は既定で2分。
    /// <see cref="Timeout.InfiniteTimeSpan"/> を渡すと、Storm が動いている間は待ち続け、途中で終了したときだけ失敗とする。
    /// </summary>
    public static async Task StartAsync(TimeSpan? timeout = null)
    {
        var limit = timeout ?? TimeSpan.FromMinutes(2);
        var state = await StateAsync();
        if (state == StormState.Running) return;
        using var child = state == StormState.Stopped ? Launch() : null;
        var timer = Stopwatch.StartNew();
        var stoppedCount = 0;
        // 高負荷時の初回初期化を待てるようにし、応答が届き次第戻る。
        while (limit == Timeout.InfiniteTimeSpan || timer.Elapsed < limit)
        {
            await Task.Delay(300);
            state = await StateAsync();
            if (state == StormState.Running) return;
            // 起動操作が重なると、後から起動した側だけが二重起動防止で終了する。自分の子が終了しても、
            // ほかの Storm が起動中なら待ち続ける。待ち受けの切り替わりと区別するため2回続けて確認する。
            stoppedCount = child?.HasExited != false && state == StormState.Stopped ? stoppedCount + 1 : 0;
            if (stoppedCount >= 2)
                throw new IOException(child == null ? "CupperStorm が起動の途中で終了しました。理由は `cupper log tail` で確認できます。"
                    : $"CupperStorm が終了しました（終了コード {child.ExitCode}）。理由は `cupper log tail` で確認できます。");
        }
        throw new TimeoutException("CupperStorm の起動を確認できませんでした。");
    }

    private static Process Launch()
    {
        var exe = StormInstallation.Resolve() ?? throw new FileNotFoundException("CupperStorm.exe が見つかりません。");
        return Process.Start(new ProcessStartInfo(exe)
        {
            // false だと標準入出力のハンドルが常駐する Storm へ渡り、`cupper start` の出力を受け取る
            // スクリプトや CI が Storm の終了まで戻らなくなる。
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
            WorkingDirectory = Path.GetDirectoryName(exe)!
        }) ?? throw new IOException("CupperStorm の起動に失敗しました。");
    }

    /// <summary>停止応答を返した PID が終了するまで待つ。強制終了はしない。</summary>
    public static async Task StopAsync()
    {
        var id = await RequestAsync("stop");
        if (id == null)
        {
            if (StartingOrBusy()) throw new TimeoutException("CupperStorm が応答しません。");
            return;
        }
        try
        {
            using var process = Process.GetProcessById(id.Value);
            await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(45));
        }
        catch (ArgumentException) { /* 応答後に終了済み */ }
    }
}
