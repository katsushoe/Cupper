using System;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Core.Ipc;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>配置先（$ROOT）ごとに CupperStorm を区別し、別の配置先へ操作が届かないことの検証。</summary>
	public sealed class StormRootTests : IDisposable
	{
		private readonly string _root = Path.Combine(Path.GetTempPath(), "cupper-root-" + Guid.NewGuid().ToString("N"));
		private readonly string? _suffix = Environment.GetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar);
		private readonly string? _home = Environment.GetEnvironmentVariable(CupperHome.RootEnvVar);

		public StormRootTests() => Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, null);

		public void Dispose()
		{
			CupperPipe.StormRoot = null;
			Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, _suffix);
			Environment.SetEnvironmentVariable(CupperHome.RootEnvVar, _home);
			if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
		}

		private static string NameFor(string? root)
		{
			CupperPipe.StormRoot = root;
			return CupperPipe.StormCommandPipeName;
		}

		[Fact]
		public void PipeName_DependsOnlyOnTheRoot()
		{
			var name = NameFor(_root);
			NameFor(_root + Path.DirectorySeparatorChar).Should().Be(name);
			NameFor(_root.ToUpperInvariant()).Should().Be(name);
			NameFor(_root + "Free").Should().NotBe(name);
			NameFor(null).Should().Be(NameFor(CupperHome.Root));
		}

		[Fact]
		public void SelectRoot_UsesCupperHome()
		{
			Environment.SetEnvironmentVariable(CupperHome.RootEnvVar, _root);
			StormInstallation.SelectRoot();
			CupperPipe.StormRoot.Should().Be(_root);
		}

		[Fact]
		public void SelectRoot_WithoutCupperHome_UsesTheFoundStorm()
		{
			Environment.SetEnvironmentVariable(CupperHome.RootEnvVar, null);
			var folder = Path.Combine(AppContext.BaseDirectory, "storm");
			Directory.Exists(folder).Should().BeFalse();
			Directory.CreateDirectory(folder);
			try
			{
				File.WriteAllText(Path.Combine(folder, OperatingSystem.IsWindows() ? "CupperStorm.exe" : "CupperStorm"), string.Empty);
				StormInstallation.SelectRoot();
				CupperPipe.StormRoot.Should().Be(Path.GetFullPath(Path.Combine(folder, "..", "..")));
			}
			finally { Directory.Delete(folder, recursive: true); }
		}

		[Theory]
		[InlineData(false)]
		[InlineData(true)]
		public async Task StatusAndKill_WhileStormIsStarting_DoNotReportStopped(bool kill)
		{
			if (!OperatingSystem.IsWindows()) return;
			// STATUS-01: プロセスは起動しているが、まだコマンドを受け付けていない状態。
			var folder = Directory.CreateDirectory(Path.Combine(_root, "bin", "storm")).FullName;
			var exe = Path.Combine(folder, "CupperStorm.exe");
			File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
			using var process = Process.Start(new ProcessStartInfo(exe, "-n 300 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
			try
			{
				CupperPipe.StormRoot = _root;
				var output = new StringWriter();
				var code = kill
					? await CupperCommand.Program.KillCommandAsync(output)
					: await CupperCommand.Program.StatusCommandAsync(output);

				output.ToString().Should().Contain("\"Unresponsive\"").And.NotContain("Stopped");
				code.Should().Be(kill ? 6 : 0);
				process.HasExited.Should().BeFalse();
			}
			finally
			{
				process.Kill();
				await process.WaitForExitAsync();
			}
		}

		[Fact]
		public async Task State_IgnoresStormOfAnotherRoot()
		{
			if (!OperatingSystem.IsWindows()) return;
			// 起動中でまだ待ち受けていない Storm の代わりに、しばらく動き続ける実行ファイルを置く。
			var folder = Directory.CreateDirectory(Path.Combine(_root, "bin", "storm")).FullName;
			var exe = Path.Combine(folder, "CupperStorm.exe");
			File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), exe);
			using var process = Process.Start(new ProcessStartInfo(exe, "-n 300 127.0.0.1") { CreateNoWindow = true, UseShellExecute = false })!;
			try
			{
				CupperPipe.StormRoot = _root;
				(await StormControl.StateAsync()).Should().Be(StormState.Unresponsive);
				CupperPipe.StormRoot = _root + "Free";
				(await StormControl.StateAsync()).Should().Be(StormState.Stopped);
			}
			finally
			{
				process.Kill();
				await process.WaitForExitAsync();
			}
		}
	}
}
