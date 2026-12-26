using System;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Cupper.Core;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary><c>cupper config</c>（<see cref="StormSettings"/>）と <c>cupper log tail</c>（<see cref="StormLogReader"/>）の検証。</summary>
	public sealed class CliConfigAndLogTests : IDisposable
	{
		private readonly string _root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
		private readonly string _config;
		private readonly string _logs;

		public CliConfigAndLogTests()
		{
			_config = Path.Combine(_root, "Storm", "config", "cupperstorm.json");
			_logs = Path.Combine(_root, "Storm", "logs");
			Directory.CreateDirectory(_logs);
		}

		public void Dispose() => Directory.Delete(_root, recursive: true);

		private void WriteConfig(string json, string? path = null)
		{
			path ??= _config;
			Directory.CreateDirectory(Path.GetDirectoryName(path)!);
			File.WriteAllText(path, json);
		}

		private string Log(string name, string text)
		{
			var path = Path.Combine(_logs, name);
			File.AppendAllText(path, text);
			return path;
		}

		[Fact]
		public void Config_WithoutFile_ReturnsDefaultsAndCreatesNothing()
		{
			var all = new StormSettings(_root).GetAll();

			all.Should().OnlyContain(s => s.IsDefault).And.HaveCount(4);
			all.Single(s => s.Key == "Server.Ports.AsCommand").Value.Should().Be("65498");
			all.Single(s => s.Key == "LogDirectory").Value.Should().Be(_logs);
			File.Exists(_config).Should().BeFalse();
		}

		[Fact]
		public void Config_Set_KeepsOtherSettings_AndDefaultRemovesOnlyThatKey()
		{
			WriteConfig("""{"Server":{"Ports":{"AsService":65000,"AsCommand":"45441"}},"独自":[1,2]}""");

			new StormSettings(_root).Set("server.ports.ascommand", "49500-49599,50000")
				.Should().Be(new StormSetting("Server.Ports.AsCommand", "49500-49599,50000", false));
			new StormSettings(_root).Set("Logging.LogLevel.Default", "warning").Value.Should().Be("Warning");

			var json = JsonNode.Parse(File.ReadAllText(_config))!;
			json["Server"]!["Ports"]!["AsCommand"]!.GetValue<string>().Should().Be("49500-49599,50000");
			json["Server"]!["Ports"]!["AsService"]!.GetValue<int>().Should().Be(65000);
			json["独自"]!.AsArray().Should().HaveCount(2);
			new StormSettings(_root).Get("Server.Ports.AsService").Value.Should().Be("65000");

			new StormSettings(_root).Set("Server.Ports.AsCommand", null).IsDefault.Should().BeTrue();
			new StormSettings(_root).Get("Server.Ports.AsService").IsDefault.Should().BeFalse();
			Directory.GetFiles(Path.GetDirectoryName(_config)!).Should().Equal(_config);
		}

		[Theory]
		[InlineData("Unknown", "1")]
		[InlineData("Server.Ports.AsCommand", "0")]
		[InlineData("Server.Ports.AsCommand", "65536")]
		[InlineData("Server.Ports.AsCommand", "1-2-3")]
		[InlineData("Server.Ports.AsCommand", "100,")]
		[InlineData("Server.Ports.AsCommand", "abc")]
		[InlineData("Logging.LogLevel.Default", "Verbose")]
		[InlineData("Logging.LogLevel.Default", " ")]
		[InlineData("LogDirectory", "relative")]
		public void Config_InvalidKeyOrValue_IsRejectedWithoutWriting(string key, string value)
		{
			((Action)(() => new StormSettings(_root).Set(key, value))).Should().Throw<ArgumentException>();
			File.Exists(_config).Should().BeFalse();
		}

		[Theory]
		[InlineData("{ // メモ\n}")]
		[InlineData("[]")]
		[InlineData("{")]
		[InlineData("""{"Server":"x"}""")]
		public void Config_UnreadableFile_IsNotOverwritten(string json)
		{
			WriteConfig(json);

			((Action)(() => new StormSettings(_root).Set("Server.Ports.AsCommand", "45441"))).Should().Throw<InvalidDataException>();

			File.ReadAllText(_config).Should().Be(json);
		}

		[Fact]
		public void Config_FileBesideExecutable_IsReadButNotChanged()
		{
			var beside = Path.Combine(_root, "bin", "storm", "cupperstorm.json");
			WriteConfig("""{"Server":{"Ports":{"AsCommand":"45441"}}}""", beside);
			var settings = new StormSettings(_root);

			settings.Get("Server.Ports.AsCommand").Value.Should().Be("45441");
			((Action)(() => settings.Set("Server.Ports.AsCommand", "1"))).Should().Throw<InvalidDataException>();
			File.Exists(_config).Should().BeFalse("作ると、隣の設定がすべて読まれなくなる");
		}

		[Fact]
		public void LogDirectory_UsesConfiguredFolder_OrFallsBackWhenMissing()
		{
			var custom = Path.Combine(_root, "別の ログ");
			new StormSettings(_root).Set("LogDirectory", custom);
			new StormSettings(_root).LogDirectory.Should().Be(_logs);

			Directory.CreateDirectory(custom);
			new StormSettings(_root).LogDirectory.Should().Be(custom);
		}

		[Fact]
		public void Log_SelectsLatestFileOfRequestedType()
		{
			Log("cupperstorm_20261225.log", "古い\n");
			Log("cupperstorm_20261226.log", "全体\n");
			Log("cupperstorm_imap4_20261227.log", "IMAP\n");
			Log("cupperstorm_pop3_20261227.log", "POP3\n");

			new StormLogReader(_logs, null).ReadTail(10).Should().Be("全体\n");
			new StormLogReader(_logs, "IMAP").ReadTail(10).Should().Be("IMAP\n");
			new StormLogReader(_logs, "smtp").ReadTail(10).Should().BeNull();
			new StormLogReader(Path.Combine(_root, "none"), null).ReadTail(10).Should().BeNull();
			((Action)(() => new StormLogReader(_logs, "../x"))).Should().Throw<ArgumentException>();
		}

		[Theory]
		[InlineData(1)]
		[InlineData(2)]
		[InlineData(4999)]
		[InlineData(5000)]
		[InlineData(9999)]
		public void Log_ReadsLastLines_AcrossBlocks(int lines)
		{
			var all = Enumerable.Range(1, 5000).Select(i => $"{i} 行目のログです\r\n").ToArray();
			Log("cupperstorm_20261227.log", string.Concat(all));

			new StormLogReader(_logs, null).ReadTail(lines).Should().Be(string.Concat(all.TakeLast(lines)));
		}

		[Fact]
		public void Log_ReadNew_ReturnsCompleteLines_AndMovesToNextDay()
		{
			var path = Log("cupperstorm_pop3_20261226.log", "一\n二\n書き");
			using var writer = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
			var reader = new StormLogReader(_logs, "pop3");

			reader.ReadTail(1).Should().Be("二\n");
			reader.ReadNew().Should().BeEmpty();
			writer.Write("かけ\n三\n"u8);
			writer.Flush();
			Log("cupperstorm_pop3_20261227.log", "翌日\n");

			reader.ReadNew().Should().Be("書きかけ\n三\n翌日\n");
			reader.ReadNew().Should().BeEmpty();
		}

		[Fact]
		public void Log_ReadNew_WhenLogAppearsLater_ReadsFromStart()
		{
			var reader = new StormLogReader(_logs, "smtp");
			reader.ReadTail(5).Should().BeNull();
			Log("cupperstorm_smtp_20261227.log", "最初\n");

			reader.ReadNew().Should().Be("最初\n");
		}
	}
}
