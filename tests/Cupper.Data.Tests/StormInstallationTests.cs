using System;
using System.IO;
using Cupper.Core;
using Cupper.Core.Ipc;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// CUPPER_HOME 指定時の CupperStorm の解決。指定先に無いとき別の版へ切り替えると
	/// 意図しない DB を操作するため、見つからない扱いにすることを固定する。
	/// </summary>
	public sealed class StormInstallationTests
	{
		[Fact]
		public void Resolve_WithCupperHome_UsesOnlyThatRoot()
		{
			var original = Environment.GetEnvironmentVariable(CupperHome.RootEnvVar);
			var root = Path.Combine(Path.GetTempPath(), "cupper-storm-" + Guid.NewGuid().ToString("N"));
			try
			{
				Environment.SetEnvironmentVariable(CupperHome.RootEnvVar, root);
				StormInstallation.Resolve().Should().BeNull();

				var folder = Directory.CreateDirectory(Path.Combine(root, "bin", "storm")).FullName;
				var exe = Path.Combine(folder, OperatingSystem.IsWindows() ? "CupperStorm.exe" : "CupperStorm");
				File.WriteAllText(exe, string.Empty);
				StormInstallation.Resolve().Should().Be(exe);
			}
			finally
			{
				Environment.SetEnvironmentVariable(CupperHome.RootEnvVar, original);
				if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
			}
		}
	}
}
