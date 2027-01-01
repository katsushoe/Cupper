using System.IO.Pipes;
using System.Text.Json;
using Cupper.Core.Ipc;
using CupperCommand;
using FluentAssertions;

namespace Cupper.Data.Tests;

/// <summary>
/// CLI が CupperStorm の応答を待つ時間の検証。
/// DB 全体を書き直すコマンドを途中で打ち切ると、成功しているのに失敗と表示してしまう。
/// </summary>
public class CliResponseTimeoutTests
{
	[Theory]
	[InlineData("db backup --out a.db")]
	[InlineData("db vacuum")]
	public void ResponseTimeout_WhenCommandRewritesWholeDb_IsUnlimited(string commandLine)
	{
		var words = commandLine.Split(' ');

		var request = Program.BuildDataRequest(words[0], words);

		Program.ResponseTimeout(request.Cmd).Should().Be(Timeout.InfiniteTimeSpan);
	}

	[Theory]
	[InlineData("ping")]
	[InlineData("receive")]
	[InlineData("db.stats")]
	public void ResponseTimeout_WhenOtherCommand_IsFiveMinutes(string command)
		=> Program.ResponseTimeout(command).Should().Be(TimeSpan.FromMinutes(5));

	[Fact]
	public async Task SendAsync_WhenServerExitsBeforeResponse_FailsWithoutWaiting()
	{
		// 切断に気付く時点は毎回変わり、以前はまれに説明の代わりに例外となったため、繰り返して確かめる。
		for (var i = 0; i < 200; i++)
		{
			var pipeName = $"cupper.test.{Guid.NewGuid():N}";
			var server = ServeAsync(pipeName, response: null);

			var response = await Program.SendAsync(new PipeRequest { Cmd = "db.backup" }, 10_000, pipeName)
				.WaitAsync(TimeSpan.FromSeconds(30));

			await server;
			response.Ok.Should().BeFalse();
			response.Error.Should().Contain("接続が切れました");
		}
	}

	[Fact]
	public async Task SendAsync_WhenLongCommandCompletes_ReturnsResponse()
	{
		var pipeName = $"cupper.test.{Guid.NewGuid():N}";
		var server = ServeAsync(pipeName, PipeResponse.Success(new { bytes = 1 }));

		var response = await Program.SendAsync(new PipeRequest { Cmd = "db.backup" }, 10_000, pipeName)
			.WaitAsync(TimeSpan.FromSeconds(30));

		await server;
		response.Ok.Should().BeTrue();
	}

	/// <summary>要求を1つ読み、応答を返す。<paramref name="response"/> が null なら応答せずに接続を切る。</summary>
	private static async Task ServeAsync(string pipeName, PipeResponse? response)
	{
		await using var pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1,
			PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
		await pipe.WaitForConnectionAsync();
		using var reader = new StreamReader(pipe, leaveOpen: true);
		await reader.ReadLineAsync();
		if (response == null) return;

		await using var writer = new StreamWriter(pipe, leaveOpen: true) { AutoFlush = true };
		await writer.WriteLineAsync(JsonSerializer.Serialize(response));
		if (OperatingSystem.IsWindows()) pipe.WaitForPipeDrain();
	}
}
