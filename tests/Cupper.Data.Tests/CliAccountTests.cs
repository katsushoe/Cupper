using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Core.Ipc;
using Cupper.Core.Tasks;
using Cupper.Data;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Smtp;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <c>cupper account add / edit / remove / test</c> の検証。一時 DB と、この PC 内だけで待ち受ける
	/// 簡易メールサーバーを使い、実際のアカウントや外部ネットワークには触れない。
	/// </summary>
	public sealed class CliAccountTests : IAsyncLifetime
	{
		private const string Password = "s3cret-Pa55";

		private string _root = string.Empty;
		private HeldMailDb _heldDb = null!;
		private DbWriterProcessor _dbWriter = null!;
		private PooledProcessorMap<string, DbReaderProcessor> _dbReaderPool = null!;
		private Pop3Service _pop3 = null!;
		private ImapService _imap = null!;
		private DbAccountService _dbAccount = null!;

		public Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			_heldDb = new HeldMailDb();
			MailDbSchema.Initialize();
			CryptoUtil.Init(Path.Combine(_root, "key.dat"));

			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbWriter = new DbWriterProcessor("TestWriter", provider);
			_dbReaderPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReader[{key}:{index}]", provider));
			_pop3 = new Pop3Service();
			_imap = new ImapService();
			_dbAccount = new DbAccountService(provider);

			var dbMail = new DbMailService(provider);
			var dbAttachment = new DbAttachmentService(provider);
			var dbOptions = new DbAccountOptionsService(provider);
			var dbField = new DbMailFieldService(provider);
			var dbSyncLog = new DbSyncLogService(provider);
			var dbFolder = new DbFolderService(provider);
			var smtp = new SmtpService();

			var accounts = new Cupper.App.AccountManager(
				_dbAccount, dbOptions, dbFolder, _dbWriter, _pop3, _imap,
				dbMail, dbAttachment, dbField, dbSyncLog, _dbReaderPool);
			CliData.App = new CupperFacade(
				accounts, dbMail, dbAttachment, dbField, dbOptions, new DbAllowedDomainService(provider),
				new NullDomainReputationService(), _pop3, _imap, dbFolder, new DbFolderRuleService(provider),
				new DbMailAttributeService(provider), _dbWriter, dbSyncLog, smtp, new SmtpSendProcessor(smtp));
			return Task.CompletedTask;
		}

		public async Task DisposeAsync()
		{
			await _pop3.DisposeAsync();
			await _imap.DisposeAsync();
			await _dbWriter.DisposeAsync();
			await _dbReaderPool.DisposeAsync();
			_heldDb.Dispose();
			try
			{
				foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
					File.SetAttributes(f, FileAttributes.Normal);
				Directory.Delete(_root, recursive: true);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// 一時領域のため残っても支障はない
			}
		}

		private static Dictionary<string, object> AddArgs(string recv = "imap") => new()
		{
			["name"] = "営業", ["email"] = "sales@example.com", ["recv"] = recv, ["password"] = Password,
			["recv-host"] = "recv.example.com", ["smtp-host"] = "smtp.example.com",
		};

		private static Dictionary<string, object> Args(params (string Key, object Value)[] items)
			=> items.ToDictionary(x => x.Key, x => x.Value);

		private static async Task<JsonElement> OkAsync(string cmd, Dictionary<string, object>? args = null)
		{
			var r = await CliData.HandleAsync(cmd, args);
			r.Ok.Should().BeTrue(r.Error);
			var json = JsonSerializer.Serialize(r.Data);
			json.Should().NotContain(Password);
			return JsonDocument.Parse(json).RootElement;
		}

		private static async Task<string> NgAsync(string cmd, Dictionary<string, object>? args = null)
		{
			var r = await CliData.HandleAsync(cmd, args);
			r.Ok.Should().BeFalse();
			r.Error.Should().NotContain(Password);
			return r.Error!;
		}

		private async Task<AccountDTO?> FromDbAsync(long id)
		{
			using var conn = MailDbConnection.OpenConnection();
			return await _dbAccount.GetByIdAsync(conn, id);
		}

		// ───────── add ─────────

		[Fact]
		public async Task Add_SavesAccountWithSafeDefaults_AndCreatesSystemFolders()
		{
			var row = await OkAsync("account.add", AddArgs());

			var id = row.GetProperty("id").GetInt64();
			var saved = await FromDbAsync(id);
			saved!.BaseAccount.AccountType.Should().Be(EnumAccountType.IMAP);
			saved.BaseAccount.Password.Should().Be(Password);
			saved.ImapAccount.Should().BeEquivalentTo(new ImapAccountDTO { ImapHost = "recv.example.com", ImapPort = 993, ImapSsl = EnumSslOption.SslOnConnect });
			saved.SmtpAccount.Should().BeEquivalentTo(new SmtpAccountDTO { SmtpHost = "smtp.example.com", SmtpPort = 587, SmtpSsl = EnumSslOption.StartTls });

			var folders = await OkAsync("folder.list", Args(("account", id)));
			folders.EnumerateArray().Select(f => f.GetProperty("type").GetString())
				.Should().Contain(new[] { FolderTypeNames.Inbox, FolderTypeNames.Sent, FolderTypeNames.Trash });
			(await OkAsync("account.show", Args(("_1", id)))).GetProperty("recvHost").GetString().Should().Be("recv.example.com");
		}

		[Fact]
		public async Task Add_AppliesPortAndSslOptions()
		{
			var args = AddArgs("pop3");
			args["recv-ssl"] = "none";
			args["smtp-ssl"] = "true"; // 値なしの --smtp-ssl
			args["recv-port"] = "1110";

			var row = await OkAsync("account.add", args);

			row.GetProperty("type").GetString().Should().Be("POP3");
			row.GetProperty("recvPort").GetInt32().Should().Be(1110);
			row.GetProperty("recvSsl").GetString().Should().Be("None");
			row.GetProperty("smtpPort").GetInt32().Should().Be(465, "方式だけを指定したら標準のポートに合わせるため");
			row.GetProperty("smtpSsl").GetString().Should().Be("SslOnConnect");
		}

		[Theory]
		[InlineData("recv", "exchange", "--recv")]
		[InlineData("email", "not-an-address", "メールアドレス")]
		[InlineData("recv-port", "70000", "--recv-port")]
		[InlineData("smtp-port", "abc", "--smtp-port")]
		[InlineData("recv-ssl", "tls13", "--recv-ssl")]
		[InlineData("user", "sales", "--user")]
		[InlineData("name", "true", "--name")]
		[InlineData("password", "", "--password")]
		[InlineData("smtp-password", "other", "--smtp-password")]
		[InlineData("recv-hots", "typo.example.com", "--recv-hots")]
		public async Task Add_RejectsInvalidInput_WithoutSaving(string key, string value, string expected)
		{
			var args = AddArgs();
			args[key] = value;

			(await NgAsync("account.add", args)).Should().Contain(expected);

			(await OkAsync("account.list")).GetArrayLength().Should().Be(0);
		}

		[Fact]
		public async Task Add_ListsAllMissingOptions()
			=> (await NgAsync("account.add")).Should().ContainAll("--name", "--email", "--recv", "--recv-host", "--password", "--smtp-host");

		// ───────── edit ─────────

		[Fact]
		public async Task Edit_ChangesOnlyGivenItems()
		{
			var id = (await OkAsync("account.add", AddArgs())).GetProperty("id").GetInt64();

			await OkAsync("account.edit", Args(("_1", id), ("name", "総務"), ("recv-port", "1993")));

			var saved = await FromDbAsync(id);
			saved!.BaseAccount.AccountName.Should().Be("総務");
			saved.BaseAccount.Password.Should().Be(Password);
			saved.ImapAccount.ImapPort.Should().Be(1993);
			saved.ImapAccount.ImapHost.Should().Be("recv.example.com");
		}

		[Fact]
		public async Task Edit_KeepsChangesMadeByAnotherProcess()
		{
			var id = (await OkAsync("account.add", AddArgs())).GetProperty("id").GetInt64();
			var other = await FromDbAsync(id);
			other!.ImapAccount.ImapHost = "changed.example.com";
			using (var conn = MailDbConnection.OpenConnection())
				await _dbAccount.SaveAccountAsync(conn, other);

			await OkAsync("account.edit", Args(("_1", id), ("name", "総務")));

			(await FromDbAsync(id))!.ImapAccount.ImapHost.Should().Be("changed.example.com");
		}

		[Fact]
		public async Task Edit_RefusesToOverwriteUnreadablePassword()
		{
			var id = (await OkAsync("account.add", AddArgs())).GetProperty("id").GetInt64();
			await SetStoredPasswordAsync(id, Convert.ToBase64String(new byte[64])); // 形式は暗号文だが復号できない

			(await NgAsync("account.edit", Args(("_1", id), ("name", "総務")))).Should().Contain("--password");
			(await OkAsync("account.edit", Args(("_1", id), ("password", "new-one")))).GetProperty("id").GetInt64().Should().Be(id);

			(await FromDbAsync(id))!.BaseAccount.Password.Should().Be("new-one");
		}

		[Fact]
		public async Task Edit_RejectsMissingTargetOrItems()
		{
			var id = (await OkAsync("account.add", AddArgs())).GetProperty("id").GetInt64();

			(await NgAsync("account.edit", Args(("_1", id)))).Should().Contain("変更する項目");
			(await NgAsync("account.edit", Args(("name", "x")))).Should().Contain("アカウントID");
			(await NgAsync("account.edit", Args(("_1", 999), ("name", "x")))).Should().Contain("見つかりません");
			(await NgAsync("account.edit", Args(("_1", id), ("recv", "pop3")))).Should().Contain("変更できません");
		}

		// ───────── remove ─────────

		[Fact]
		public async Task Remove_RequiresConfirmation()
		{
			var id = (await OkAsync("account.add", AddArgs())).GetProperty("id").GetInt64();

			(await NgAsync("account.remove", Args(("_1", id)))).Should().Contain("--yes");
			(await FromDbAsync(id)).Should().NotBeNull();

			await OkAsync("account.remove", Args(("_1", id), ("yes", "true")));
			(await FromDbAsync(id)).Should().BeNull();
			(await NgAsync("account.remove", Args(("_1", id), ("yes", "true")))).Should().Contain("見つかりません");
		}

		// ───────── test ─────────

		[Theory]
		[InlineData("pop3")]
		[InlineData("imap")]
		public async Task Test_ConnectsAndAuthenticates_WithoutTouchingMails(string recv)
		{
			using FakeMailServer server = recv == "pop3" ? new FakePop3Server(2) : new FakeImapServer(2);
			using var smtp = new FakeSmtpServer();
			var id = await AddForAsync(recv, server.Port, smtp.Port);

			var row = await OkAsync("account.test", Args(("_1", id)));

			row.GetProperty("receive").GetString().Should().Be("OK");
			row.GetProperty("send").GetString().Should().Be("OK");
			server.CountOf(recv == "pop3" ? "PASS" : "LOGIN").Should().Be(1);
			server.CountOf(recv == "pop3" ? "QUIT" : "LOGOUT").Should().Be(1);
			server.CountOf("RETR").Should().Be(0);
			server.CountOf("FETCH").Should().Be(0);
			smtp.CountOf("AUTH").Should().Be(1);
			smtp.CountOf("MAIL FROM").Should().Be(0);
		}

		[Fact]
		public async Task Test_ReportsWhichSideFailed()
		{
			using var server = new FakePop3Server(0) { RejectLoginFrom = 1 };
			using var smtp = new FakeSmtpServer();
			var id = await AddForAsync("pop3", server.Port, smtp.Port);

			(await NgAsync("account.test", Args(("_1", id)))).Should().Contain("受信: 失敗").And.Contain("送信: 成功");

			server.RejectLoginFrom = int.MaxValue;
			smtp.RejectLoginFrom = 1;
			(await NgAsync("account.test", Args(("_1", id)))).Should().Contain("受信: 成功").And.Contain("送信: 失敗");
		}

		private static async Task<long> AddForAsync(string recv, int recvPort, int smtpPort)
		{
			var args = AddArgs(recv);
			args["recv-host"] = args["smtp-host"] = "127.0.0.1";
			args["recv-ssl"] = args["smtp-ssl"] = "none";
			args["recv-port"] = recvPort;
			args["smtp-port"] = smtpPort;
			return (await OkAsync("account.add", args)).GetProperty("id").GetInt64();
		}

		private static async Task SetStoredPasswordAsync(long id, string stored)
		{
			using var conn = MailDbConnection.OpenConnection();
			await using var cmd = conn.CreateCommand();
			cmd.CommandText = "UPDATE accounts SET password = @p WHERE ID = @id;";
			foreach (var (name, value) in new (string, object)[] { ("@p", stored), ("@id", id) })
			{
				var p = cmd.CreateParameter();
				p.ParameterName = name;
				p.Value = value;
				cmd.Parameters.Add(p);
			}
			(await cmd.ExecuteNonQueryAsync()).Should().Be(1);
		}
	}
}
