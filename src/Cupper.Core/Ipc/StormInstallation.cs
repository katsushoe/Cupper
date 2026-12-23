using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace Cupper.Core.Ipc;

/// <summary>トレイと CLI で共通の Storm 配置を解決する。</summary>
public static class StormInstallation
{
    /// <summary>Storm の実行ファイル。明示指定時は他の版へフォールバックしない。</summary>
    public static string? Resolve()
    {
        var file = OperatingSystem.IsWindows() ? "CupperStorm.exe" : "CupperStorm";
        var root = Environment.GetEnvironmentVariable(CupperHome.RootEnvVar);
        if (!string.IsNullOrWhiteSpace(root))
        {
            var path = Path.Combine(root, "bin", "storm", file);
            return Path.IsPathFullyQualified(path) && File.Exists(path) ? path : null;
        }

        foreach (var folder in new[] { ".", "storm", "../storm" })
        {
            var path = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, folder, file));
            if (File.Exists(path)) return path;
        }
        if (OperatingSystem.IsWindows() && AgentShortcut() is string link)
            return FromShortcut(link);
        return null;
    }

    /// <summary>現在のユーザーを優先して Agent のスタートメニュー項目を探す。</summary>
    public static string? AgentShortcut()
    {
        foreach (var folder in new[] { Environment.SpecialFolder.Programs, Environment.SpecialFolder.CommonPrograms })
        {
            var programs = Environment.GetFolderPath(folder);
            if (string.IsNullOrEmpty(programs)) continue;
            var link = Path.Combine(programs, "CupperAgent.lnk");
            if (File.Exists(link)) return link;
        }
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static string? FromShortcut(string link)
    {
        dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true)!)!;
        try
        {
            dynamic shortcut = shell.CreateShortcut(link);
            try
            {
                string agent = shortcut.TargetPath;
                if (!Path.IsPathFullyQualified(agent) ||
                    !string.Equals(Path.GetFileName(agent), "CupperAgent.exe", StringComparison.OrdinalIgnoreCase))
                    return null;
                var path = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(agent)!, "..", "storm", "CupperStorm.exe"));
                return File.Exists(path) ? path : null;
            }
            finally { Marshal.ReleaseComObject(shortcut); }
        }
        finally { Marshal.ReleaseComObject(shell); }
    }
}
