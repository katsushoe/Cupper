using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Security.Principal;
using System.Threading.Tasks;
using WixToolset.Dtf.WindowsInstaller;

namespace CupperActions
{
    /// <summary>MSI custom actions. They run on .NET Framework so that uninstall works without the .NET runtime.</summary>
    public static class StopActions
    {
        private static readonly TimeSpan GracefulTimeout = TimeSpan.FromSeconds(40);

        /// <summary>
        /// Stops the tray and the receiver started from INSTALLFOLDER. Restart Manager reports success for these
        /// windowless processes but leaves them running, so an old version would keep receiving mail.
        /// Sets CUPPER_RESTART when the receiver was running.
        /// </summary>
        [CustomAction]
        public static ActionResult StopCupper(Session session)
        {
            try
            {
                var root = Path.GetFullPath(session["INSTALLFOLDER"]).TrimEnd('\\') + "\\";

                // The tray goes first so that it cannot start the receiver again. It owns no data.
                var trays = Find("CupperTray", root);
                if (trays.Length > 0) session["CUPPER_RESTART"] = "1";
                foreach (var tray in trays) Kill(session, tray);

                // Only 2.x upgrades have an in-package receiver. Never stop external Storm.

                var servers = Find("CupperService", root);
                if (servers.Length == 0) return ActionResult.Success;
                session["CUPPER_RESTART"] = "1";

                RequestStop(session);
                var clock = Stopwatch.StartNew();
                foreach (var server in servers)
                {
                    var left = GracefulTimeout - clock.Elapsed;
                    if (server.WaitForExit((int)Math.Max(0, left.TotalMilliseconds)))
                        session.Log("StopCupper: the receiver stopped normally.");
                    else
                        Kill(session, server);
                }
            }
            catch (Exception ex)
            {
                // Never block an uninstall because of this step.
                session.Log("StopCupper: " + ex);
            }
            return ActionResult.Success;
        }

        /// <summary>Only processes running from this installation; other editions and copies are left alone.</summary>
        private static Process[] Find(string name, string root)
        {
            return Process.GetProcessesByName(name).Where(p =>
            {
                try { return p.MainModule.FileName.StartsWith(root, StringComparison.OrdinalIgnoreCase); }
                catch (System.ComponentModel.Win32Exception) { return false; } // another user's process
                catch (InvalidOperationException) { return false; }            // already exited
            }).ToArray();
        }

        /// <summary>Same request as "cupper service stop" (property names are case-sensitive). The pipe name must match CupperPipe.ReceiveServicePipeName.</summary>
        private static void RequestStop(Session session)
        {
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var name = "cupper.service.cmd." + identity.User!.Value;
                var suffix = session["CUPPER_PIPE_SUFFIX"]; // isolated tests only
                if (!string.IsNullOrWhiteSpace(suffix)) name += "." + suffix.Trim();

                using var pipe = new NamedPipeClientStream(".", name, PipeDirection.InOut, PipeOptions.Asynchronous);
                pipe.Connect(3000);
                var writer = new StreamWriter(pipe) { AutoFlush = true };
                var reader = new StreamReader(pipe);
                writer.WriteLine("{\"Cmd\":\"stop\"}");
                Task.Run(() => reader.ReadLine()).Wait(5000);
            }
            catch (Exception ex) when (ex is IOException or TimeoutException or UnauthorizedAccessException or AggregateException)
            {
                session.Log("StopCupper: stop request failed: " + ex.Message);
            }
        }

        private static void Kill(Session session, Process process)
        {
            try
            {
                process.Kill();
                process.WaitForExit(5000);
                session.Log("StopCupper: terminated " + process.ProcessName + ".");
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                session.Log("StopCupper: " + ex.Message);
            }
        }
    }
}
