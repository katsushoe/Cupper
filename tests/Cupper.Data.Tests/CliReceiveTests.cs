using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Core.Ipc;
using Cupper.Core.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Smtp;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <c>cupper receive</c>（<c>--full</c> を含む）の検証。一時 DB と、ローカルの簡易メールサーバーを使う。
	/// </summary>
	public sealed class CliReceiveTests : IAsyncLifetime
	{
		private static readonly TimeSpan DefaultBudget = CliReceive.TimeBudget;

		private string _root = string.Empty;
		private HeldMailDb _heldDb = null!;
		private ConnectionProvider _provider = null!;
		private DbWriterProcessor _dbWriter = null!;
		private PooledProcessorMap<string, DbReaderProcessor> _dbReaderPool = null!;
		private Pop3Service _pop3 = null!;
		private ImapService _imap = null!;

		public Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			_heldDb = new HeldMailDb();
			MailDbSchema.Initialize();
			CryptoUtil.Init(Path.Combine(_root, "key.dat"));

			_provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbWriter = new DbWriterProcessor("TestWriter", _provider);
			_dbReaderPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReader[{key}:{index}]", _provider));
			_pop3 = new Pop3Service();
			_imap = new ImapService();

			var smtp = Substitute.For<ISmtpService>();
			var dbMail = new DbMailService(_provider);
			var dbAttachment = new DbAttachmentService(_provider);
			var dbOptions = new DbAccountOptionsService(_provider);
			var dbField = new DbMailFieldService(_provider);
			var dbSyncLog = new DbSyncLogService(_provider);
			var dbFolder = new DbFolderService(_provider);
			var accounts = new AccountManager(
				new DbAccountService(_provider), dbOptions, dbFolder, _dbWriter, _pop3, _imap,
				dbMail, dbAttachment, dbField, dbSyncLog, _dbReaderPool);
			CliData.App = new CupperFacade(
				accounts, dbMail, dbAttachment, dbField, dbOptions, new DbAllowedDomainService(_provider),
				new NullDomainReputationService(), _pop3, _imap, dbFolder, new DbFolderRuleService(_provider),
				new DbMailAttributeService(_provider), _dbWriter, dbSyncLog, smtp, new SmtpSendProcessor(smtp));
			return Task.CompletedTask;
		}

		public async Task DisposeAsync()
		{
			CliReceive.TimeBudget = DefaultBudget;
			await _pop3.DisposeAsync();
			await _imap.DisposeAsync();
			await _dbWriter.DisposeAsync();
			await _dbReaderPool.DisposeAsync();
			_heldDb.Dispose();
			try
			{
				foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
					File.SetAttributes(f, FileAttributes.Normal); // 鍵ファイルは読み取り専用
				Directory.Delete(_root, recursive: true);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// 一時領域のため残っても支障はない
			}
		}

		private async Task<string> AddAccountAsync(EnumAccountType type, FakeMailServer server)
		{
			using var conn = new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));
			var id = await new DbAccountService(_provider).InsertAsync(conn, new AccountDTO
			{
				BaseAccount = new BaseAccountDTO
				{
					AccountType = type, AccountName = $"テスト{server.Port}", MailAddress = $"u{server.Port}@example.com", Password = "dummy",
				},
				Pop3Account = new Pop3AccountDTO { Pop3Host = "127.0.0.1", Pop3Port = server.Port, Pop3Ssl = EnumSslOption.None },
				ImapAccount = new ImapAccountDTO { ImapHost = "127.0.0.1", ImapPort = server.Port, ImapSsl = EnumSslOption.None },
			});
			return id.ToString();
		}

		private static Task<PipeResponse> RunAsync(params (string Key, string Value)[] args)
			=> CliData.HandleAsync("receive", args.ToDictionary(x => x.Key, x => (object)x.Value));

		private static JsonElement Data(PipeResponse r)
		{
			r.Ok.Should().BeTrue(r.Error);
			return JsonDocument.Parse(JsonSerializer.Serialize(r.Data)).RootElement;
		}

		private static (int Received, int Bodies, int Remaining, bool TimedOut) Counts(JsonElement e)
			=> (e.GetProperty("received").GetInt32(), e.GetProperty("bodies").GetInt32(),
				e.GetProperty("remaining").GetInt32(), e.GetProperty("timedOut").GetBoolean());

		private static List<string> Query(string sql)
		{
			using var conn = new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			using var reader = cmd.ExecuteReader();
			var list = new List<string>();
			while (reader.Read()) list.Add(reader.GetValue(0).ToString()!);
			return list;
		}

		[Fact]
		public async Task Full_Pop3_SavesBodiesAndAttachments_AndDoesNotFetchAgain()
		{
			using var server = new FakePop3Server(2);
			server.Mails[3] = "From: a@example.com\r\nTo: b@example.com\r\nSubject: s3\r\nMessage-Id: <m3@example.com>\r\nMIME-Version: 1.0\r\n"
				+ "Content-Type: multipart/mixed; boundary=X\r\n\r\n--X\r\nContent-Type: text/plain\r\n\r\nbody3\r\n"
				+ "--X\r\nContent-Type: text/plain; name=a.txt\r\nContent-Disposition: attachment; filename=a.txt\r\n\r\nAAA\r\n--X--\r\n";
			var id = await AddAccountAsync(EnumAccountType.POP3, server);

			var first = Data(await RunAsync(("account", id), ("full", "true")));
			var second = Data(await RunAsync(("account", id), ("full", "true")));

			Counts(first).Should().Be((3, 3, 0, false));
			first.GetProperty("note").GetString().Should().BeEmpty();
			Counts(second).Should().Be((0, 0, 0, false));
			server.CountOf("RETR").Should().Be(3, "取得済みの本文は取り直さない");
			Query("SELECT COUNT(*) FROM mails WHERE body_fetched = 1").Should().Equal("3");
			Query("SELECT a.file_name FROM attachments a").Should().Equal("a.txt");
		}

		[Fact]
		public async Task Full_AfterPlainReceive_FetchesBodiesOfEarlierMails()
		{
			using var server = new FakePop3Server(2);
			var id = await AddAccountAsync(EnumAccountType.POP3, server);

			Data(await RunAsync(("account", id))).GetProperty("received").GetInt32().Should().Be(2);
			server.CountOf("RETR").Should().Be(0);

			Counts(Data(await RunAsync(("account", id), ("full", "true")))).Should().Be((0, 2, 0, false));
		}

		[Fact]
		public async Task Full_MailGoneFromServer_IsReportedAsRemaining()
		{
			using var server = new FakePop3Server(2);
			var id = await AddAccountAsync(EnumAccountType.POP3, server);
			Data(await RunAsync(("account", id)));
			server.Mails.Remove(1);

			var data = Data(await RunAsync(("account", id), ("full", "true")));

			Counts(data).Should().Be((0, 1, 1, false));
			data.GetProperty("note").GetString().Should().Contain("取得できないメール");
		}

		[Fact]
		public async Task Full_TimeBudgetExceeded_KeepsFetchedBodies_AndContinuesNextTime()
		{
			using var server = new FakePop3Server(3);
			var id = await AddAccountAsync(EnumAccountType.POP3, server);
			Data(await RunAsync(("account", id)));

			using var release = new ManualResetEventSlim();
			int retr = 0;
			server.Cut = (cmd, _) =>
			{
				if (!cmd.StartsWith("RETR", StringComparison.Ordinal) || ++retr != 2) return false;
				release.Wait(TimeSpan.FromSeconds(30)); // 2通目の応答を止めて、時間切れにする
				return true;
			};
			CliReceive.TimeBudget = TimeSpan.FromSeconds(3);

			var data = Data(await RunAsync(("account", id), ("full", "true")).WaitAsync(TimeSpan.FromSeconds(25)));
			release.Set();

			Counts(data).Should().Be((0, 1, 2, true));
			data.GetProperty("note").GetString().Should().Contain("もう一度実行");

			CliReceive.TimeBudget = DefaultBudget;
			Counts(Data(await RunAsync(("account", id), ("full", "true")))).Should().Be((0, 2, 0, false));
		}

		[Fact]
		public async Task Full_LoginRejected_FailsWithoutTryingToLogInAgain()
		{
			using var server = new FakePop3Server(1) { RejectLoginFrom = 1 };
			var id = await AddAccountAsync(EnumAccountType.POP3, server);

			var r = await RunAsync(("account", id), ("full", "true"));

			r.Ok.Should().BeFalse();
			r.Error.Should().Contain("受信に失敗しました").And.NotContain("dummy");
			server.CountOf("PASS").Should().Be(1);
		}

		[Fact]
		public async Task Plain_LoginRejected_FailsWithReason()
		{
			using var server = new FakePop3Server(1) { RejectLoginFrom = 1 };
			var id = await AddAccountAsync(EnumAccountType.POP3, server);

			var r = await RunAsync(("account", id));

			r.Ok.Should().BeFalse("失敗を「新着0件」の成功として表示しない");
			r.Error.Should().Contain($"受信に失敗しました (ID={id})").And.NotContain("dummy");
		}

		[Fact]
		public async Task Plain_All_ContinuesAfterFailure_AndReportsFailedAccount()
		{
			using var bad = new FakePop3Server(1) { RejectLoginFrom = 1 };
			using var good = new FakePop3Server(2);
			var badId = await AddAccountAsync(EnumAccountType.POP3, bad);
			await AddAccountAsync(EnumAccountType.POP3, good);

			var r = await RunAsync(("all", "true"));

			r.Ok.Should().BeFalse();
			r.Error.Should().Contain("2 アカウント中 1 アカウント").And.Contain($"ID={badId}:").And.Contain("新着 2 件は保存済み");
			Query("SELECT COUNT(*) FROM mails").Should().Equal("2");
		}

		[Fact]
		public async Task Plain_All_Success_ReturnsTotal()
		{
			using var a = new FakePop3Server(1);
			using var b = new FakePop3Server(2);
			await AddAccountAsync(EnumAccountType.POP3, a);
			await AddAccountAsync(EnumAccountType.POP3, b);

			var data = Data(await RunAsync(("all", "true")));

			data.GetProperty("scope").GetString().Should().Be("all");
			data.GetProperty("received").GetInt32().Should().Be(3);
			(a.CountOf("RETR") + b.CountOf("RETR")).Should().Be(0);
		}

		[Fact]
		public async Task Plain_UnknownAccount_Fails()
			=> (await RunAsync(("account", "999"))).Error.Should().StartWith("アカウントが見つかりません");

		[Fact]
		public async Task Full_All_ContinuesAfterFailure_AndReportsFailedAccount()
		{
			using var bad = new FakePop3Server(1) { RejectLoginFrom = 1 };
			using var good = new FakePop3Server(2);
			var badId = await AddAccountAsync(EnumAccountType.POP3, bad);
			await AddAccountAsync(EnumAccountType.POP3, good);

			var r = await RunAsync(("all", "true"), ("full", "true"));

			r.Ok.Should().BeFalse();
			r.Error.Should().Contain("2 アカウント中 1 アカウント").And.Contain($"ID={badId}:").And.Contain("本文の取得 2 件");
			Query("SELECT COUNT(*) FROM mails WHERE body_fetched = 1").Should().Equal("2");
		}

		[Fact]
		public async Task Full_All_ReturnsResultPerAccount()
		{
			using var a = new FakePop3Server(1);
			using var b = new FakePop3Server(2);
			await AddAccountAsync(EnumAccountType.POP3, a);
			await AddAccountAsync(EnumAccountType.POP3, b);

			Data(await RunAsync(("all", "true"), ("full", "true"))).EnumerateArray().Select(Counts)
				.Should().BeEquivalentTo(new[] { (1, 1, 0, false), (2, 2, 0, false) });
		}

		[Fact]
		public async Task Full_Imap_FetchesInbox_AndReportsOtherFoldersAsRemaining()
		{
			using var server = new FakeImapServer(1);
			var id = await AddAccountAsync(EnumAccountType.IMAP, server);

			var data = Data(await RunAsync(("account", id), ("full", "true")));

			// 簡易サーバーは INBOX と Sent に同じ1通を持つ。Sent の本文取得は未対応のため残る。
			Counts(data).Should().Be((2, 1, 1, false));
			data.GetProperty("note").GetString().Should().Contain("受信トレイ以外");
			Query("SELECT pop3_uid FROM mails WHERE body_fetched = 1").Should().Equal("INBOX:7:1");
		}

		// ───────── 完全削除したメールを再び取り込まない ─────────

		private static async Task PurgeAsync(string mailId)
			=> Data(await CliData.HandleAsync("mail.delete", new Dictionary<string, object> { ["id"] = mailId, ["hard"] = "true", ["yes"] = "true" }));

		[Theory]
		[InlineData(EnumAccountType.POP3)]
		[InlineData(EnumAccountType.IMAP)]
		public async Task PurgedMail_IsNotReceivedAgain_WhileNewMailStillArrives(EnumAccountType type)
		{
			using FakeMailServer server = type == EnumAccountType.POP3 ? new FakePop3Server(2) : new FakeImapServer(2);
			var id = await AddAccountAsync(type, server);
			Data(await RunAsync(("account", id)));
			var before = Query("SELECT pop3_uid FROM mails ORDER BY ID");
			await PurgeAsync(Query("SELECT ID FROM mails ORDER BY ID")[0]);

			Data(await RunAsync(("account", id))).GetProperty("received").GetInt32().Should().Be(0);
			Query("SELECT pop3_uid FROM mails ORDER BY ID").Should().Equal(before.Skip(1));

			server.Mails[9] = server.Mails[2].Replace("m2", "m9");
			Data(await RunAsync(("account", id))).GetProperty("received").GetInt32().Should().BeGreaterThan(0);
			Query("SELECT pop3_uid FROM mails").Should().NotContain(before[0]);
		}

		[Fact]
		public async Task PurgedMail_IsStillDeletedFromServer_BySavingOption()
		{
			using var server = new FakePop3Server(2);
			var id = await AddAccountAsync(EnumAccountType.POP3, server);
			Data(await RunAsync(("account", id)));
			await PurgeAsync(Query("SELECT ID FROM mails WHERE pop3_uid = 'U1'")[0]);
			using (var conn = new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString)))
				await new DbAccountOptionsService(_provider).InsertAsync(conn, new AccountOptionsDTO
				{
					AccountId = long.Parse(id), SavingOption = (int)EnumSavingOption.NoSave,
				});

			Data(await RunAsync(("account", id)));

			server.Mails.Should().BeEmpty("完全削除したメールも、保存設定に従ってサーバーから消える");
			Query("SELECT pop3_uid FROM mails").Should().Equal("U2");
			Query("SELECT COUNT(*) FROM attachments WHERE mail_id = 0").Should().Equal("0");
		}

		[Theory]
		[InlineData(null, null, "どちらか一方")]
		[InlineData("1", "true", "どちらか一方")]
		[InlineData("999", null, "見つかりません")]
		public async Task Full_InvalidTarget_Fails(string? account, string? all, string expected)
		{
			var args = new List<(string, string)> { ("full", "true") };
			if (account != null) args.Add(("account", account));
			if (all != null) args.Add(("all", all));

			var r = await RunAsync(args.ToArray());

			r.Ok.Should().BeFalse();
			r.Error.Should().Contain(expected);
		}

		[Fact]
		public async Task Full_UnknownOption_Fails()
			=> (await RunAsync(("account", "1"), ("full", "true"), ("fol", "x"))).Error.Should().Contain("--fol");
	}
}
