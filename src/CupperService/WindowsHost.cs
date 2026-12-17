using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.ServiceProcess;
using Cupper.Core;

namespace CupperService;

[SupportedOSPlatform("windows")]
internal sealed class WindowsHost : ServiceBase
{
    private readonly ServiceRuntime _runtime = new();

    internal WindowsHost()
    {
        ServiceName = "CupperService";
        CanPauseAndContinue = CanShutdown = true;
        AutoLog = false;
    }

    protected override void OnStart(string[] args) => Execute(async () =>
    {
        var data = new DirectoryInfo(Path.Combine(CupperHome.Root, "data"));
        var acl = new DirectorySecurity();
        acl.SetAccessRuleProtection(true, false);
        foreach (var sid in new[] { WellKnownSidType.LocalSystemSid, WellKnownSidType.BuiltinAdministratorsSid })
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(sid, null),
                FileSystemRights.FullControl, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        data.Create(acl);
        data.SetAccessControl(acl);
        CupperHome.SetRoot(data.FullName);
        Environment.CurrentDirectory = data.FullName;
        await _runtime.StartAsync(null);
    });

    protected override void OnPause() => Execute(_runtime.PauseAsync);
    protected override void OnContinue() => Execute(_runtime.ResumeAsync);
    protected override void OnStop() => Execute(() => _runtime.DisposeAsync().AsTask());
    protected override void OnShutdown() => OnStop();

    // SCM の同期コールバックが成功するまで状態遷移を完了させない。
    private void Execute(Func<Task> operation)
    {
        try
        {
            RequestAdditionalTime(45000);
            operation().WaitAsync(TimeSpan.FromSeconds(40)).GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            ExitCode = 1064;
            Program.Report(ex);
            throw;
        }
    }
}
