using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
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
using Microsoft.Data.Sqlite;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="CliCompose"/>（`cupper newmail` のステートフル作成＋`cupper send`）の検証
	/// （Phase 3 テスト拡充の延長。「newmail/send は未検証」の解消。`.local\TODO.md` 参照）。
	///
	/// 方式②（<see cref="MailReceiveOutcomeTests"/> と同じ。本番コードは変えず、テスト側で
	/// <see cref="CliCompose"/>／<see cref="CliData"/> を直接叩き、実 DB・実 DbWriterProcessor/
	/// DbReaderProcessor を組み立てる）。外部通信（POP3/IMAP/SMTP）だけ NSubstitute の代役。
	/// 作成中メールの状態ファイル（<c>cupper_compose.json</c>）は一時 <c>CupperHome</c> 配下に作られる。
	/// ネットワークには一切出ない。
	/// </summary>
	public sealed class CliComposeTests : IAsyncLifetime
	{
		private string _root = string.Empty;
		private DbWriterProcessor _dbWriter = null!;
		private PooledProcessorMap<string, DbReaderProcessor> _dbReaderPool = null!;
		private ISmtpService _smtp = null!;
		private CupperFacade _facade = null!;
		private int _accountId;

		public async Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			CryptoUtil.Init(Path.Combine(_root, "key.dat"));

			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbWriter = new DbWriterProcessor("TestWriter", provider);
			_dbReaderPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReader[{key}:{index}]", provider));

			var dbAccount = new DbAccountService(provider);
			var dbMail = new DbMailService(provider);
			var dbAttachment = new DbAttachmentService(provider);
			var dbAccountOptions = new DbAccountOptionsService(provider);
			var dbMailField = new DbMailFieldService(provider);
			var dbAllowedDomain = new DbAllowedDomainService(provider);
			var dbSyncLog = new DbSyncLogService(provider);
			var dbFolder = new DbFolderService(provider);
			var dbFolderRule = new DbFolderRuleService(provider);
			var dbMailAttribute = new DbMailAttributeService(provider);

			var pop3 = Substitute.For<IPop3Service>();
			var imap = Substitute.For<IImapService>();
			pop3.GetProcessors().Returns(Array.Empty<CupperTask>());
			imap.GetProcessors().Returns(Array.Empty<CupperTask>());
			_smtp = Substitute.For<ISmtpService>();
			var domainReputation = new NullDomainReputationService();
			var smtpSender = new SmtpSendProcessor(_smtp); // Start() は呼ばない（EnqueueSend 経由の送信は本検証の対象外）

			var accountManager = new AccountManager(
				dbAccount, dbAccountOptions, dbFolder, _dbWriter, pop3, imap,
				dbMail, dbAttachment, dbMailField, dbSyncLog, _dbReaderPool);

			_facade = new CupperFacade(
				accountManager, dbMail, dbAttachment, dbMailField, dbAccountOptions, dbAllowedDomain,
				domainReputation, pop3, imap, dbFolder, dbFolderRule, dbMailAttribute, _dbWriter,
				dbSyncLog, _smtp, smtpSender);

			CliData.App = _facade;

			// アカウントを1件用意し、CupperStorm 起動時と同じ経路（StartBackgroundReceiveAsync 相当）で
			// AccountManager へロードする。
			var account = new AccountDTO
			{
				BaseAccount = new BaseAccountDTO
				{
					AccountType = EnumAccountType.POP3,
					AccountName = "テスト送信元",
					MailAddress = "from@example.com",
					Password = "p@ssw0rd",
				},
				SmtpAccount = new SmtpAccountDTO { SmtpHost = "smtp.example.com", SmtpPort = 587, SmtpSsl = EnumSslOption.StartTls },
			};
			using (var conn = Open())
				_accountId = (int)await dbAccount.InsertAsync(conn, account);
			using (var conn = Open())
				await accountManager.ReloadAsync(conn);
		}

		public async Task DisposeAsync()
		{
			await _dbWriter.DisposeAsync();
			await _dbReaderPool.DisposeAsync();
			SqliteConnection.ClearAllPools();
			try
			{
				foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
					File.SetAttributes(f, FileAttributes.Normal);
				if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
			}
			catch
			{
				// 一時領域のため無視
			}
		}

		private static OpenedConnection Open() => new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static Dictionary<string, object> Args(params (string Key, string Value)[] kv)
			=> kv.ToDictionary(x => x.Key, x => (object)x.Value);

		/// <summary>
		/// <see cref="CliCompose.HandleAsync"/> を、実運用と同じ経路（<c>ServicePipeServer.HandleAsync</c>
		/// の catch-all）で包んで呼ぶ。一部の検証（<c>ResolveBody</c> の <see cref="FormatException"/> 等）は
		/// <see cref="CliCompose"/> 内では捕捉されず、パイプ層の catch-all で初めて <see cref="PipeResponse"/>
		/// 化される。実運用は必ずこの経路を通るため、ここでも同じ変換を再現する。
		/// </summary>
		private static async Task<PipeResponse> Cmd(string cmd, Dictionary<string, object>? args = null)
		{
			try { return await CliCompose.HandleAsync(cmd, args); }
			catch (Exception ex) { return PipeResponse.Failure($"要求の解釈に失敗しました: {ex.Message}"); }
		}

		// ───────── newmail init ─────────

		[Fact]
		public async Task Init_WithoutAccountArg_UsesFirstAccount()
		{
			var res = await Cmd("newmail.init");

			res.Ok.Should().BeTrue();
		}

		[Fact]
		public async Task Init_WhenDraftAlreadyOpen_WithoutYes_Fails()
		{
			await Cmd("newmail.init");

			var res = await Cmd("newmail.init");

			res.Ok.Should().BeFalse();
			res.Error.Should().Contain("--yes");
		}

		[Fact]
		public async Task Init_WithYes_DeletesPriorDbDraft()
		{
			await Cmd("newmail.init");
			await Cmd("newmail.to", Args(("_1", "to@example.com")));
			await Cmd("newmail.subject", Args(("_1", "旧下書き")));
			var saved = await Cmd("newmail.save");
			saved.Ok.Should().BeTrue();

			var res = await Cmd("newmail.init", Args(("yes", "true")));

			res.Ok.Should().BeTrue();
			(await CountDraftsAsync()).Should().Be(0, "init --yes は破棄する下書きの DB 行も削除する");
		}

		// ───────── mutate（draft 未作成時のガード共通） ─────────

		[Fact]
		public async Task MutateWithoutDraft_ReturnsNoDraftFailure()
		{
			var res = await Cmd("newmail.subject", Args(("_1", "件名")));

			res.Ok.Should().BeFalse();
			res.Error.Should().Contain("newmail init");
		}

		// ───────── mutate: to/cc/bcc ─────────

		[Fact]
		public async Task To_DefaultReplacesList_AddFlagAppends()
		{
			await Cmd("newmail.init");
			await Cmd("newmail.to", Args(("_1", "a@example.com,b@example.com")));

			await Cmd("newmail.to", Args(("_1", "c@example.com")));
			var show1 = await Show();
			show1["to"].Should().BeEquivalentTo(new[] { "c@example.com" }, "既定は置換");

			await Cmd("newmail.to", Args(("_1", "d@example.com"), ("add", "true")));
			var show2 = await Show();
			show2["to"].Should().BeEquivalentTo(new[] { "c@example.com", "d@example.com" }, "--add は追加");
		}

		// ───────── mutate: subject ─────────

		[Fact]
		public async Task Subject_JoinsPositionalTokens()
		{
			await Cmd("newmail.init");

			await Cmd("newmail.subject", Args(("_1", "こんにちは"), ("_2", "世界")));

			(await Show())["subject"].Should().Be("こんにちは 世界");
		}

		// ───────── mutate: body ─────────

		[Fact]
		public async Task Body_FromTextArg_SetsBodyAndHtmlFlag()
		{
			await Cmd("newmail.init");

			var res = await Cmd("newmail.body", Args(("text", "本文です"), ("html", "true")));

			res.Ok.Should().BeTrue();
			var show = await Show();
			show["body"].Should().Be("本文です");
			show["isHtml"].Should().Be(true);
		}

		[Fact]
		public async Task Body_FromFileArg_ReadsFileContent()
		{
			await Cmd("newmail.init");
			var path = Path.Combine(_root, "body.txt");
			File.WriteAllText(path, "ファイル本文");

			var res = await Cmd("newmail.body", Args(("file", path)));

			res.Ok.Should().BeTrue();
			(await Show())["body"].Should().Be("ファイル本文");
		}

		[Fact]
		public async Task Body_WithoutTextOrFile_Fails()
		{
			await Cmd("newmail.init");

			var res = await Cmd("newmail.body");

			res.Ok.Should().BeFalse();
			res.Error.Should().Contain("本文が指定されていません");
		}

		// ───────── mutate: attach ─────────

		[Fact]
		public async Task Attach_AddsFile_ThenListsIt()
		{
			await Cmd("newmail.init");
			var path = Path.Combine(_root, "a.png");
			File.WriteAllBytes(path, new byte[] { 1, 2, 3 });

			var add = await Cmd("newmail.attach", Args(("_1", path)));
			add.Ok.Should().BeTrue();

			var list = await Cmd("newmail.attach", Args(("list", "true")));
			list.Ok.Should().BeTrue();
		}

		[Fact]
		public async Task Attach_Remove_DropsNamedAttachment()
		{
			await Cmd("newmail.init");
			var path = Path.Combine(_root, "a.png");
			File.WriteAllBytes(path, new byte[] { 1, 2, 3 });
			await Cmd("newmail.attach", Args(("_1", path)));

			await Cmd("newmail.attach", Args(("remove", "a.png")));

			var attachments = (List<object>)(await Show())["attachments"]!;
			attachments.Should().BeEmpty();
		}

		[Fact]
		public async Task Attach_MissingFile_Fails()
		{
			await Cmd("newmail.init");

			var res = await Cmd("newmail.attach", Args(("_1", Path.Combine(_root, "no-such-file.png"))));

			res.Ok.Should().BeFalse();
			res.Error.Should().Contain("見つかりません");
		}

		// ───────── save / clear ─────────

		[Fact]
		public async Task Save_ThenResave_UpdatesSameDbRow()
		{
			await Cmd("newmail.init");
			await Cmd("newmail.to", Args(("_1", "to@example.com")));
			await Cmd("newmail.subject", Args(("_1", "件名1")));

			var first = await Cmd("newmail.save");
			first.Ok.Should().BeTrue();
			(await CountDraftsAsync()).Should().Be(1);

			await Cmd("newmail.subject", Args(("_1", "件名2")));
			var second = await Cmd("newmail.save");

			second.Ok.Should().BeTrue();
			(await CountDraftsAsync()).Should().Be(1, "再保存は行を増やさず同じ下書きを更新する");
			(await ReadDraftSubjectAsync()).Should().Be("件名2");
		}

		[Fact]
		public async Task Clear_DeletesDbDraftAndStateFile()
		{
			await Cmd("newmail.init");
			await Cmd("newmail.to", Args(("_1", "to@example.com")));
			await Cmd("newmail.subject", Args(("_1", "件名")));
			await Cmd("newmail.save");

			var res = await Cmd("newmail.clear");

			res.Ok.Should().BeTrue();
			(await CountDraftsAsync()).Should().Be(0);

			// クリア後は draft が無いので mutate はガードで拒否される。
			var after = await Cmd("newmail.show");
			after.Ok.Should().BeFalse();
		}

		// ───────── send.newmail ─────────

		[Fact]
		public async Task SendNewmail_MissingRecipient_FailsValidationWithoutCallingSmtp()
		{
			await Cmd("newmail.init");
			await Cmd("newmail.subject", Args(("_1", "件名")));
			// To 未設定のまま送信

			var res = await Cmd("send.newmail");

			res.Ok.Should().BeFalse();
			await _smtp.DidNotReceive().SendAsync(
				Arg.Any<BaseAccountDTO>(), Arg.Any<SmtpAccountDTO>(), Arg.Any<SendMessageDTO>(),
				Arg.Any<Action<SmtpSendStage>?>(), Arg.Any<CancellationToken>());
		}

		[Fact]
		public async Task SendNewmail_DryRun_DoesNotSendOrDeleteDraft()
		{
			await Cmd("newmail.init");
			await Cmd("newmail.to", Args(("_1", "to@example.com")));
			await Cmd("newmail.subject", Args(("_1", "件名")));
			await Cmd("newmail.save");

			var res = await Cmd("send.newmail", Args(("dry-run", "true")));

			res.Ok.Should().BeTrue();
			await _smtp.DidNotReceive().SendAsync(
				Arg.Any<BaseAccountDTO>(), Arg.Any<SmtpAccountDTO>(), Arg.Any<SendMessageDTO>(),
				Arg.Any<Action<SmtpSendStage>?>(), Arg.Any<CancellationToken>());
			(await CountDraftsAsync()).Should().Be(1, "dry-run は下書きを消さない");
		}

		[Fact]
		public async Task SendNewmail_Success_SendsSavesSentCopyAndClearsDraft()
		{
			SmtpSucceeds();
			await Cmd("newmail.init");
			await Cmd("newmail.to", Args(("_1", "to@example.com")));
			await Cmd("newmail.subject", Args(("_1", "件名です")));
			await Cmd("newmail.body", Args(("text", "本文です")));
			await Cmd("newmail.save");

			var res = await Cmd("send.newmail");

			res.Ok.Should().BeTrue();
			await FlushWriterAsync();
			(await CountDraftsAsync()).Should().Be(0, "送信成功で DB 下書きを削除する");
			var sent = await ReadSentMailAsync();
			sent.Should().NotBeNull();
			sent!.Value.Subject.Should().Be("件名です");
			sent.Value.IsSent.Should().BeTrue();
		}

		[Fact]
		public async Task SendNewmail_WhenSmtpThrows_ReturnsFailureAndPreservesDraft()
		{
			_smtp.SendAsync(Arg.Any<BaseAccountDTO>(), Arg.Any<SmtpAccountDTO>(), Arg.Any<SendMessageDTO>(),
					Arg.Any<Action<SmtpSendStage>?>(), Arg.Any<CancellationToken>())
				.ThrowsAsync(new InvalidOperationException("接続できません"));
			await Cmd("newmail.init");
			await Cmd("newmail.to", Args(("_1", "to@example.com")));
			await Cmd("newmail.subject", Args(("_1", "件名")));
			await Cmd("newmail.save");

			var res = await Cmd("send.newmail");

			res.Ok.Should().BeFalse();
			res.Error.Should().Contain("接続できません");
			(await CountDraftsAsync()).Should().Be(1, "送信失敗時は下書きを消してはならない");
		}

		// ───────── send（ワンショット） ─────────

		[Fact]
		public async Task SendOneShot_Success_SendsWithoutNeedingNewmailInit()
		{
			SmtpSucceeds();

			var res = await Cmd("send", Args(
				("account", _accountId.ToString()),
				("to", "to@example.com"),
				("subject", "ワンショット件名"),
				("body", "本文")));

			res.Ok.Should().BeTrue();
			await FlushWriterAsync();
			var sent = await ReadSentMailAsync();
			sent!.Value.Subject.Should().Be("ワンショット件名");
		}

		[Fact]
		public async Task SendOneShot_BodyFile_ReadsFromFile()
		{
			SmtpSucceeds();
			var path = Path.Combine(_root, "body.txt");
			File.WriteAllText(path, "ファイルの本文");

			var res = await Cmd("send", Args(
				("account", _accountId.ToString()),
				("to", "to@example.com"),
				("subject", "件名"),
				("body-file", path)));

			res.Ok.Should().BeTrue();
			await _smtp.Received(1).SendAsync(
				Arg.Any<BaseAccountDTO>(), Arg.Any<SmtpAccountDTO>(),
				Arg.Is<SendMessageDTO>(m => m.Body == "ファイルの本文"),
				Arg.Any<Action<SmtpSendStage>?>(), Arg.Any<CancellationToken>());
		}

		[Fact]
		public async Task SendOneShot_BodyIsExistingFilePath_RejectsForSafety()
		{
			var path = Path.Combine(_root, "looks-like-a-path.txt");
			File.WriteAllText(path, "秘密のファイル内容");

			var res = await Cmd("send", Args(
				("account", _accountId.ToString()),
				("to", "to@example.com"),
				("subject", "件名"),
				("body", path)));

			res.Ok.Should().BeFalse();
			res.Error.Should().Contain("--body-file");
			await _smtp.DidNotReceive().SendAsync(
				Arg.Any<BaseAccountDTO>(), Arg.Any<SmtpAccountDTO>(), Arg.Any<SendMessageDTO>(),
				Arg.Any<Action<SmtpSendStage>?>(), Arg.Any<CancellationToken>());
		}

		[Fact]
		public async Task SendOneShot_DryRun_DoesNotSend()
		{
			var res = await Cmd("send", Args(
				("account", _accountId.ToString()), ("to", "to@example.com"), ("subject", "件名"), ("body", "本文"), ("dry-run", "true")));

			res.Ok.Should().BeTrue();
			_smtp.ReceivedCalls().Should().BeEmpty();
		}

		// ───────── send --eml ─────────

		private const string Eml =
			"From: =?utf-8?B?5Za25qWt?= <FROM@example.com>\r\n" +
			"To: A <a@example.com>, group: b@example.com;\r\nCc: c@example.com, a@example.com\r\nBcc: secret@example.com\r\n" +
			"Resent-From: other@example.com\r\nResent-To: wrong@example.com\r\n" +
			"Subject: =?utf-8?B?6KaL56mN?=\r\nMessage-ID: <keep-me@example.com>\r\nIn-Reply-To: <parent@example.com>\r\n" +
			"Date: Tue, 01 Dec 2026 10:00:00 +0900\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=B\r\n\r\n" +
			"--B\r\nContent-Type: text/plain; charset=us-ascii\r\n\r\nhello eml\r\n" +
			"--B\r\nContent-Type: text/csv; name=x.csv\r\nContent-Disposition: attachment; filename=x.csv\r\n\r\n1,2\r\n--B--\r\n";

		private string WriteEml(string text)
		{
			var path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".eml");
			File.WriteAllText(path, text);
			return path;
		}

		/// <summary>実物の送信処理を、この PC 内だけで待ち受ける簡易サーバーへ向ける。</summary>
		private void SmtpGoesTo(FakeSmtpServer server)
			=> _smtp.SendEmlAsync(Arg.Any<BaseAccountDTO>(), Arg.Any<SmtpAccountDTO>(), Arg.Any<OutgoingEml>(), Arg.Any<CancellationToken>())
				.Returns(c => new SmtpService().SendEmlAsync(c.Arg<BaseAccountDTO>(),
					new SmtpAccountDTO { SmtpHost = "127.0.0.1", SmtpPort = server.Port, SmtpSsl = EnumSslOption.None },
					c.Arg<OutgoingEml>(), c.Arg<CancellationToken>()));

		private Task<PipeResponse> SendEml(string path, params (string Key, string Value)[] more)
			=> Cmd("send", Args(more.Append(("account", _accountId.ToString())).Append(("eml", path)).ToArray()));

		[Fact]
		public async Task SendEml_SendsFileAsIs_ToHeaderRecipients_AndSavesSentCopy()
		{
			using var server = new FakeSmtpServer();
			SmtpGoesTo(server);

			var res = await SendEml(WriteEml(Eml));

			res.Ok.Should().BeTrue(res.Error);
			server.Commands.Where(c => c.StartsWith("RCPT")).Select(c => c.Split('<', '>')[1]).Should()
				.BeEquivalentTo("a@example.com", "b@example.com", "c@example.com", "secret@example.com");
			server.Commands.Single(c => c.StartsWith("MAIL")).Should().Contain("<from@example.com>");
			var data = server.Data.Should().ContainSingle().Subject;
			data.Should().Contain("Message-ID: <keep-me@example.com>").And.Contain("hello eml").And.Contain("filename=x.csv")
				.And.Contain("Tue, 01 Dec 2026 10:00:00 +0900").And.NotContain("secret@example.com");

			await FlushWriterAsync();
			using var conn = Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT m.""ID"", m.""subject"", m.""message_id"", m.""origin_hash"",
				(SELECT COUNT(*) FROM ""attachments"" a WHERE a.""mail_id"" = m.""ID"") FROM ""mails"" m WHERE m.""is_sent"" = 1;";
			using var r = await cmd.ExecuteReaderAsync();
			(await r.ReadAsync()).Should().BeTrue();
			r.GetString(1).Should().Be("見積");
			r.GetString(2).Should().Be("keep-me@example.com");
			r.GetString(3).Should().NotBeEmpty();
			r.GetInt64(4).Should().Be(1);
			(await r.ReadAsync()).Should().BeFalse();
		}

		[Fact]
		public async Task SendEml_WithoutFromDateMessageId_FillsThem()
		{
			using var server = new FakeSmtpServer();
			SmtpGoesTo(server);

			(await SendEml(WriteEml("To: a@example.com\r\nSubject: s\r\n\r\nbody\r\n"))).Ok.Should().BeTrue();

			server.Data.Single().Should().Contain("from@example.com").And.Contain("Date: ").And.MatchRegex("Message-I[dD]: <.+@.+>");
		}

		[Fact]
		public async Task SendEml_DryRun_ShowsContent_WithoutSendingOrSaving()
		{
			var res = await SendEml(WriteEml(Eml), ("dry-run", "true"));

			res.Ok.Should().BeTrue(res.Error);
			var data = System.Text.Json.JsonSerializer.SerializeToElement(res.Data);
			data.GetProperty("sent").GetBoolean().Should().BeFalse();
			data.GetProperty("bcc")[0].GetString().Should().Be("secret@example.com");
			data.GetProperty("attachments")[0].GetString().Should().Be("x.csv");
			_smtp.ReceivedCalls().Should().BeEmpty();
			await FlushWriterAsync();
			(await ReadSentMailAsync()).Should().BeNull();
		}

		[Theory]
		[InlineData("From: other@example.com\r\nTo: a@example.com\r\nSubject: s\r\n\r\nx", "差出人")]
		[InlineData("From: from@example.com, other@example.com\r\nTo: a@example.com\r\nSubject: s\r\n\r\nx", "差出人")]
		[InlineData("From: from@example.com\r\nSubject: s\r\n\r\nx", "宛先")]
		[InlineData("To: nobody\r\nSubject: s\r\n\r\nx", "宛先の形式")]
		[InlineData("To: a@example.com\r\n\r\nx", "件名")]
		[InlineData("ただの文章です。", "読み取れない")]
		[InlineData("", "読み取れない")]
		public async Task SendEml_UnsendableContent_IsRejected(string text, string expected)
		{
			var res = await SendEml(WriteEml(text));

			res.Ok.Should().BeFalse();
			res.Error.Should().Contain(expected);
			_smtp.ReceivedCalls().Should().BeEmpty();
		}

		[Fact]
		public async Task SendEml_BadArguments_AreRejected()
		{
			var path = WriteEml(Eml);
			(await SendEml(path, ("to", "x@example.com"))).Error.Should().Contain("--to");
			(await SendEml(path, ("_1", "extra"))).Error.Should().Contain("extra");
			(await SendEml("true")).Error.Should().Contain("パス");
			(await SendEml(path + ".missing")).Error.Should().Contain("見つかりません");
			(await Cmd("send", Args(("account", "9999"), ("eml", path)))).Error.Should().Contain("アカウントが見つかりません");

			var big = Path.Combine(_root, "big.eml");
			using (var f = File.Create(big)) f.SetLength(OutgoingEml.MaxFileSize + 1);
			(await SendEml(big)).Error.Should().Contain("大きすぎます");
			_smtp.ReceivedCalls().Should().BeEmpty();
		}

		[Fact]
		public async Task SendEml_WhenServerRejects_FailsWithoutSentCopy()
		{
			using var server = new FakeSmtpServer { RejectLoginFrom = 0 };
			SmtpGoesTo(server);

			(await SendEml(WriteEml(Eml))).Error.Should().Contain("送信に失敗しました");

			server.Data.Should().BeEmpty();
			await FlushWriterAsync();
			(await ReadSentMailAsync()).Should().BeNull();
		}

		// ───────── ヘルパ ─────────

		private void SmtpSucceeds()
			=> _smtp.SendAsync(Arg.Any<BaseAccountDTO>(), Arg.Any<SmtpAccountDTO>(), Arg.Any<SendMessageDTO>(),
					Arg.Any<Action<SmtpSendStage>?>(), Arg.Any<CancellationToken>())
				.Returns(new SmtpSendResult("origin-hash-1", "msg-id-1@example.com"));

		private async Task<Dictionary<string, object?>> Show()
		{
			var res = await Cmd("newmail.show");
			res.Ok.Should().BeTrue();
			var node = System.Text.Json.JsonSerializer.SerializeToElement(res.Data);
			var dict = new Dictionary<string, object?>();
			foreach (var prop in node.EnumerateObject())
			{
				dict[prop.Name] = prop.Value.ValueKind switch
				{
					System.Text.Json.JsonValueKind.String => prop.Value.GetString(),
					System.Text.Json.JsonValueKind.True => true,
					System.Text.Json.JsonValueKind.False => false,
					System.Text.Json.JsonValueKind.Array => prop.Value.EnumerateArray().Select(e => (object)(e.GetString() ?? string.Empty)).ToList(),
					_ => null,
				};
			}
			return dict;
		}

		private async Task<int> CountDraftsAsync()
		{
			using var conn = Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT COUNT(*) FROM ""mails"" WHERE ""is_draft"" = 1;";
			return Convert.ToInt32(await cmd.ExecuteScalarAsync());
		}

		private async Task<string?> ReadDraftSubjectAsync()
		{
			using var conn = Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT ""subject"" FROM ""mails"" WHERE ""is_draft"" = 1 LIMIT 1;";
			return (string?)await cmd.ExecuteScalarAsync();
		}

		private async Task<(string Subject, bool IsSent)?> ReadSentMailAsync()
		{
			using var conn = Open();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT ""subject"", ""is_sent"" FROM ""mails"" WHERE ""is_sent"" = 1 LIMIT 1;";
			using var r = await cmd.ExecuteReaderAsync();
			if (!await r.ReadAsync()) return null;
			return (r.GetString(0), r.GetInt64(1) != 0);
		}

		/// <summary>writer は投げっぱなし（Post）なので、書き込み結果を読む前にバリア同期する。</summary>
		private Task<bool> FlushWriterAsync()
			=> _dbWriter.Enqueue("TestFlushBarrier", (res, ct) => Task.FromResult(true));
	}
}
