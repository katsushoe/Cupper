using Cupper.Core.Ipc;
using Microsoft.Win32;

namespace CupperTray;

internal static class Program
{
    [STAThread]
    private static void Main()
    {
        try
        {
            ApplicationConfiguration.Initialize();
            Application.ThreadException += (_, e) => Log(e.Exception);
            AppDomain.CurrentDomain.UnhandledException += (_, e) => Log((Exception)e.ExceptionObject);
            TaskScheduler.UnobservedTaskException += (_, e) => { Log(e.Exception); e.SetObserved(); };
            using var guard = new Mutex(false, CupperSingleInstance.ForPipe(CupperPipe.ReceiveServicePipeName + ".tray"), out var first);
            if (!first) return;
            using var tray = new TrayContext();
            Application.Run(tray);
        }
        catch (Exception ex) { Log(ex); Environment.ExitCode = 1; }
    }

    internal static void Log(Exception ex)
    {
        try
        {
            var folder = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(
                Environment.SpecialFolder.LocalApplicationData), "Akatsukisoft", "Cupper", "logs"));
            File.AppendAllText(Path.Combine(folder.FullName, "tray.log"), $"{DateTimeOffset.Now:O} {ex}\n");
        }
        catch (IOException) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
        catch (UnauthorizedAccessException) { System.Diagnostics.Trace.TraceError(ex.ToString()); }
    }
}

internal sealed class TrayContext : ApplicationContext
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private readonly ContextMenuStrip _menu = new();
    private readonly NotifyIcon _icon = new();
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 10000 };
    private readonly ToolStripMenuItem _status = new("メール受信サーバー　確認中") { Enabled = false };
    private readonly ToolStripMenuItem _start = new("起動");
    private readonly ToolStripMenuItem _stop = new("停止");
    private readonly ToolStripMenuItem _restart = new("再起動");
    private readonly ToolStripMenuItem _login = new("サインイン時にトレイと受信サーバーを起動");
    private bool _busy;
    private static string Server => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "service", "CupperService.exe"));

    internal TrayContext()
    {
        _menu.Items.Add(_status);
        _menu.Items.Add("状態を更新", null, async (_, _) => await RunAsync());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.AddRange(new ToolStripItem[] { _start, _stop, _restart, new ToolStripSeparator(), _login });
        _menu.Items.Add("トレイのみ終了", null, (_, _) => { if (!_busy) ExitThread(); });
        _start.Click += async (_, _) => await RunAsync("起動");
        _stop.Click += async (_, _) => await RunAsync("停止");
        _restart.Click += async (_, _) => await RunAsync("再起動");
        _login.Checked = Registry.GetValue(@"HKEY_CURRENT_USER\" + RunKey, "CupperTray", null) is string;
        _login.Click += (_, _) =>
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(RunKey);
                if (_login.Checked) key.DeleteValue("CupperTray", false);
                else key.SetValue("CupperTray", $"\"{Application.ExecutablePath}\"");
                _login.Checked = !_login.Checked;
            }
            catch (Exception ex) { NotifyError(ex); }
        };
        _icon.Icon = SystemIcons.Application;
        _icon.Text = "Cupper";
        _icon.ContextMenuStrip = _menu;
        _icon.Visible = true;
        _timer.Tick += async (_, _) => await RunAsync();
        _timer.Start();
        _ = RunAsync("起動");
    }

    private async Task RunAsync(string? action = null)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            if (action != null)
            {
                _start.Enabled = _stop.Enabled = _restart.Enabled = false;
                _status.Text = $"メール受信サーバー　{action}中";
                if (action is "停止" or "再起動") await Receiver.StopAsync();
                if (action is "起動" or "再起動") await Receiver.StartAsync(Server);
            }
            var state = await Receiver.StateAsync();
            _start.Enabled = state == ReceiverState.Stopped;
            _stop.Enabled = _restart.Enabled = !_start.Enabled;
            var label = state switch { ReceiverState.Running => "稼働中", ReceiverState.Stopped => "停止中", _ => "応答なし" };
            _status.Text = $"メール受信サーバー　{label}";
            _icon.Text = $"Cupper | {_status.Text}";
            _icon.Icon = state == ReceiverState.Unresponsive ? SystemIcons.Warning : SystemIcons.Application;
        }
        catch (Exception ex)
        {
            _status.Text = "メール受信サーバー　操作失敗";
            if (action != null) NotifyError(ex);
            else Program.Log(ex);
        }
        finally { _busy = false; }
    }

    private void NotifyError(Exception ex)
    {
        Program.Log(ex);
        _icon.ShowBalloonTip(5000, "Cupper", "操作に失敗しました。tray.log を確認してください。", ToolTipIcon.Error);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }
}
