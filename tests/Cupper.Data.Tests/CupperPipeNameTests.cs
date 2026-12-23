using System;
using Cupper.Core.Ipc;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// パイプ名の環境変数オーバーライド（CUPPER_PIPE_SUFFIX）の検証。
	/// 環境変数はプロセス共有のため、1テスト内で直列に検証し、終了時に必ず復元する。
	/// </summary>
	public sealed class CupperPipeNameTests
	{
		[Fact]
		public void PipeNames_ReflectSuffixEnvVar()
		{
			var expected = CupperPipe.ReceiveServicePipe;
			if (OperatingSystem.IsWindows())
			{
				using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
				expected += "." + identity.User!.Value;
			}
			var original = Environment.GetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar);
			try
			{
				// 未設定 → 旧サービスは既定名、Storm は配置先ごとの名前
				Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, null);
				CupperPipe.ReceiveServicePipeName.Should().Be(expected);
				CupperPipe.StormCommandPipeName.Should().MatchRegex(@"^cupper\.storm\.cmd\.[0-9a-f]{32}$");
				CupperPipe.TrayGuardName.Should().Be("cupper.storm.cmd.tray");

				// 設定 → 「基本名.サフィックス」（前後空白は無視）
				Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, " smoke1 ");
				CupperPipe.ReceiveServicePipeName.Should().Be(expected + ".smoke1");
				CupperPipe.StormCommandPipeName.Should().Be("cupper.storm.cmd.smoke1");
				CupperPipe.TrayGuardName.Should().Be("cupper.storm.cmd.smoke1.tray");

				// 空白のみ → 既定名のまま（誤設定で名前が壊れない）
				Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, "   ");
				CupperPipe.ReceiveServicePipeName.Should().Be(expected);
			}
			finally
			{
				Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, original);
			}
		}
	}
}
