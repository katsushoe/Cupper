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
            using var guard = new Mutex(false, CupperSingleInstance.ForPipe(CupperPipe.TrayGuardName), out var first);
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
    private readonly Icon _appIcon = Icon.ExtractIcon(Application.ExecutablePath, 0, SystemInformation.SmallIconSize.Width)
        ?? throw new InvalidOperationException("Cupper のアイコンを読み込めません。");
    private readonly System.Windows.Forms.Timer _timer = new() { Interval = 10000 };
    private readonly ToolStripMenuItem _status = new("CupperStorm　確認中") { Enabled = false };
    private readonly ToolStripMenuItem _start = new("起動");
    private readonly ToolStripMenuItem _stop = new("停止");
    private readonly ToolStripMenuItem _restart = new("再起動");
    private readonly ToolStripMenuItem _login = new("サインイン時にトレイと CupperStorm を起動");
    private bool _busy;
    private bool _starting;
    private bool _openAfterRefresh;

    internal TrayContext()
    {
        _menu.Items.Add(_status);
        _menu.Items.Add("状態を更新", null, async (_, _) => await RunAsync());
        _menu.Items.Add(new ToolStripSeparator());
        _menu.Items.AddRange(new ToolStripItem[] { _start, _stop, _restart, new ToolStripSeparator(), _login });
        _menu.Items.Add("トレイのみ終了", null, (_, _) => { if (!_busy || _starting) ExitThread(); });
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
        _icon.Icon = _appIcon;
        _icon.Text = "Cupper";
        _icon.ContextMenuStrip = _menu;
        _icon.MouseDoubleClick += OpenAgent;
        _icon.Visible = true;
        _timer.Tick += async (_, _) => await RunAsync();
        _timer.Start();
        _ = RunAsync("起動");
    }

    private void OpenAgent(object? sender, MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Left) LaunchAgent();
    }

    private async void LaunchAgent()
    {
        if (_busy)
        {
            _openAfterRefresh = true;
            return;
        }

        try
        {
            _busy = true;
            var shortcut = StormInstallation.AgentShortcut();
            if (shortcut == null)
            {
                _icon.ShowBalloonTip(5000, "Cupper", "スタートメニューに CupperAgent が見つかりません。", ToolTipIcon.Warning);
                return;
            }
            StormInstallation.SelectRoot();
            await StartStormAsync();
            using var process = System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(shortcut) { UseShellExecute = true });
        }
        catch (Exception ex) { NotifyError(ex); }
        finally { FinishOperation(); }
    }

    private async Task RunAsync(string? action = null)
    {
        if (_busy) return;
        _busy = true;
        try
        {
            // トレイの起動後に Agent が導入・移動されても追従する。
            StormInstallation.SelectRoot();
            if (action != null)
            {
                _start.Enabled = _stop.Enabled = _restart.Enabled = false;
                SetStatus($"{action}中");
                if (action is "停止" or "再起動") await StormControl.StopAsync();
                if (action is "起動" or "再起動") await StartStormAsync();
            }
            var state = await StormControl.StateAsync();
            _start.Enabled = state == StormState.Stopped;
            _stop.Enabled = _restart.Enabled = !_start.Enabled;
            var label = state switch { StormState.Running => "稼働中", StormState.Stopped => "停止中", _ => "応答なし" };
            SetStatus(label);
            _icon.Icon = state == StormState.Unresponsive ? SystemIcons.Warning : _appIcon;
        }
        catch (Exception ex)
        {
            SetStatus("操作失敗");
            if (action != null) NotifyError(ex);
            else Program.Log(ex);
        }
        finally { FinishOperation(); }
    }

    /// <summary>
    /// サインイン直後は起動に数分かかることがあるため、Storm が動いている間は待ち続ける。
    /// Storm が固まっても抜けられるよう、待っている間も「トレイのみ終了」は受け付ける。
    /// </summary>
    private async Task StartStormAsync()
    {
        SetStatus("起動中");
        _starting = true;
        try
        {
            await StormControl.StartAsync(Timeout.InfiniteTimeSpan);
            SetStatus("稼働中");
        }
        finally { _starting = false; }
    }

    private void SetStatus(string label)
    {
        _status.Text = $"CupperStorm　{label}";
        _icon.Text = $"Cupper | {_status.Text}";
    }

    private void FinishOperation()
    {
        _busy = false;
        if (!_openAfterRefresh) return;
        _openAfterRefresh = false;
        LaunchAgent();
    }

    private void NotifyError(Exception ex)
    {
        Program.Log(ex);
        _icon.ShowBalloonTip(5000, "Cupper", ex is FileNotFoundException ? "CupperStorm.exe が見つかりません。CupperAgent の配置を確認してください。" : "操作に失敗しました。tray.log を確認してください。", ToolTipIcon.Error);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _timer.Dispose();
            _icon.Visible = false;
            _icon.Dispose();
            _appIcon.Dispose();
            _menu.Dispose();
        }
        base.Dispose(disposing);
    }
}
