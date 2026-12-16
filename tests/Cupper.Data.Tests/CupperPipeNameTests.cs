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
			var original = Environment.GetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar);
			try
			{
				// 未設定 → 既定名（Pro と共有の契約値）のまま
				Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, null);
				CupperPipe.ReceiveServicePipeName.Should().Be(CupperPipe.ReceiveServicePipe);
				CupperPipe.StormCommandPipeName.Should().Be(CupperPipe.StormCommandPipe);

				// 設定 → 「基本名.サフィックス」（前後空白は無視）
				Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, " smoke1 ");
				CupperPipe.ReceiveServicePipeName.Should().Be("cupper.service.cmd.smoke1");
				CupperPipe.StormCommandPipeName.Should().Be("cupper.storm.cmd.smoke1");

				// 空白のみ → 既定名のまま（誤設定で名前が壊れない）
				Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, "   ");
				CupperPipe.ReceiveServicePipeName.Should().Be(CupperPipe.ReceiveServicePipe);
			}
			finally
			{
				Environment.SetEnvironmentVariable(CupperPipe.PipeSuffixEnvVar, original);
			}
		}
	}
}
