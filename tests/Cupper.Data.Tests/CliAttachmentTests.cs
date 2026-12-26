using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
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
	/// <c>cupper attachment list / save / scan</c> の検証。一時 DB と一時フォルダを使い、
	/// サーバーからの本文取得とスキャナだけを代役にする。
	/// </summary>
	public sealed class CliAttachmentTests : IAsyncLifetime
	{
		private string _root = string.Empty;
		private string _out = string.Empty;
		private HeldMailDb _heldDb = null!;
		private ConnectionProvider _provider = null!;
		private DbWriterProcessor _dbWriter = null!;
		private PooledProcessorMap<string, DbReaderProcessor> _dbReaderPool = null!;
		private IPop3Service _pop3 = null!;
		private DbMailService _dbMail = null!;
		private DbAttachmentService _dbAttachment = null!;
		private long _accountId;

		public async Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			_out = Path.Combine(_root, "保存先", "sub");
			CupperHome.SetRoot(_root);
			_heldDb = new HeldMailDb();
			MailDbSchema.Initialize();
			CryptoUtil.Init(Path.Combine(_root, "key.dat"));

			_provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbWriter = new DbWriterProcessor("TestWriter", _provider);
			_dbReaderPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReader[{key}:{index}]", _provider));
			_dbMail = new DbMailService(_provider);
			_dbAttachment = new DbAttachmentService(_provider);
			_pop3 = Substitute.For<IPop3Service>();
			_pop3.GetProcessors().Returns(Array.Empty<CupperTask>());

			using (var conn = Open())
			{
				_accountId = await new DbAccountService(_provider).InsertAsync(conn, new AccountDTO
				{
					BaseAccount = new BaseAccountDTO
					{
						AccountType = EnumAccountType.POP3, AccountName = "テスト", MailAddress = "a@example.com", Password = "p@ssw0rd",
					},
				});
			}
			UseScanner(null);
		}

		public async Task DisposeAsync()
		{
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

		/// <summary>内容に "virus" を含めば検出、"broken" なら判定不能、それ以外は脅威なしとする代役。</summary>
		private sealed class FakeScanner : IAttachmentScanner
		{
			public List<string> Scanned { get; } = new();
			public bool IsAvailable => true;

			public Task<EnumAttachmentScanStatus> ScanAsync(string fileName, byte[] content, CancellationToken cancellationToken = default)
			{
				Scanned.Add(fileName);
				return Encoding.UTF8.GetString(content) switch
				{
					"virus" => Task.FromResult(EnumAttachmentScanStatus.Detected),
					"broken" => throw new IOException("test"),
					"unknown" => Task.FromResult(EnumAttachmentScanStatus.NotScanned),
					_ => Task.FromResult(EnumAttachmentScanStatus.Clean),
				};
			}
		}

		private void UseScanner(IAttachmentScanner? scanner)
		{
			var imap = Substitute.For<IImapService>();
			imap.GetProcessors().Returns(Array.Empty<CupperTask>());
			var smtp = Substitute.For<ISmtpService>();
			var dbOptions = new DbAccountOptionsService(_provider);
			var dbField = new DbMailFieldService(_provider);
			var dbSyncLog = new DbSyncLogService(_provider);
			var dbFolder = new DbFolderService(_provider);
			var accounts = new AccountManager(
				new DbAccountService(_provider), dbOptions, dbFolder, _dbWriter, _pop3, imap,
				_dbMail, _dbAttachment, dbField, dbSyncLog, _dbReaderPool);
			CliData.App = new CupperFacade(
				accounts, _dbMail, _dbAttachment, dbField, dbOptions, new DbAllowedDomainService(_provider),
				new NullDomainReputationService(), _pop3, imap, dbFolder, new DbFolderRuleService(_provider),
				new DbMailAttributeService(_provider), _dbWriter, dbSyncLog, smtp, new SmtpSendProcessor(smtp), scanner);
		}

		private static OpenedConnection Open() => new(new SqliteConnection(MailDbConnection.ConnectionString));

		private static AttachmentDto Attachment(string name, string content, long tick = 0) => new()
		{
			FileName = name, ContentType = "text/plain", FileSize = Encoding.UTF8.GetByteCount(content), CreatedDateTick = tick,
			Base64Content = Convert.ToBase64String(Encoding.UTF8.GetBytes(content)),
		};

		private async Task<string> AddMailAsync(bool bodyFetched, params AttachmentDto[] attachments)
		{
			using var conn = Open();
			var mailId = await _dbMail.InsertAsync(conn, new EmailDTO
			{
				AccountType = EnumAccountType.POP3, AccountID = _accountId, Subject = "件名", Pop3Uid = "U1", BodyFetched = bodyFetched,
			});
			foreach (var a in attachments)
				await _dbAttachment.InsertAsync(conn, a with { MailId = mailId });
			return mailId.ToString();
		}

		private static Dictionary<string, object> Args(string mailId, params (string Key, string Value)[] items)
		{
			var args = items.ToDictionary(x => x.Key, x => (object)x.Value);
			args["_1"] = mailId;
			return args;
		}

		private static async Task<List<JsonElement>> OkAsync(string cmd, Dictionary<string, object> args)
		{
			var r = await CliData.HandleAsync(cmd, args);
			r.Ok.Should().BeTrue(r.Error);
			return JsonDocument.Parse(JsonSerializer.Serialize(r.Data)).RootElement.EnumerateArray().ToList();
		}

		private static async Task<string> NgAsync(string cmd, Dictionary<string, object>? args)
		{
			var r = await CliData.HandleAsync(cmd, args);
			r.Ok.Should().BeFalse();
			return r.Error!;
		}

		private string[] SavedNames() => Directory.Exists(_out)
			? Directory.GetFiles(_out).Select(f => Path.GetFileName(f)).OrderBy(x => x, StringComparer.Ordinal).ToArray()
			: Array.Empty<string>();

		[Fact]
		public async Task List_ReturnsAttachmentsInSavedOrder_WithoutContent()
		{
			var id = await AddMailAsync(true, Attachment("a.txt", "AAA", tick: 1), Attachment("b.txt", "BB", tick: 9));

			var rows = await OkAsync("attachment.list", Args(id));

			rows.Select(r => (r.GetProperty("index").GetInt32(), r.GetProperty("name").GetString(), r.GetProperty("size").GetInt64()))
				.Should().Equal((1, "a.txt", 3L), (2, "b.txt", 2L));
			rows[0].GetProperty("type").GetString().Should().Be("text/plain");
			rows[0].GetProperty("scanStatus").GetString().Should().Be("NotScanned");
			rows[0].EnumerateObject().Should().HaveCount(5, "添付の内容は一覧に含めない");
		}

		[Fact]
		public async Task List_WithoutAttachments_ReturnsEmpty()
			=> (await OkAsync("attachment.list", Args(await AddMailAsync(true)))).Should().BeEmpty();

		[Fact]
		public async Task List_BodyNotFetched_FetchesAndSavesBeforeListing()
		{
			var id = await AddMailAsync(false);
			_pop3.FetchMailBodyAsync(default, default!, default!, default!, default).ReturnsForAnyArgs(
				new EmailDTO { TextBody = "本文", BodyFetched = true, Attachments = new List<AttachmentDto> { Attachment("s.txt", "S") } });

			(await OkAsync("attachment.list", Args(id))).Should().ContainSingle()
				.Which.GetProperty("name").GetString().Should().Be("s.txt");
			await OkAsync("attachment.list", Args(id));

			await _pop3.ReceivedWithAnyArgs(1).FetchMailBodyAsync(default, default!, default!, default!, default);
			using var conn = Open();
			(await _dbMail.GetByIdAsync(conn, int.Parse(id)))!.TextBody.Should().Be("本文");
		}

		[Fact]
		public async Task List_BodyCannotBeFetched_FailsInsteadOfReportingNoAttachments()
		{
			var id = await AddMailAsync(false);
			_pop3.FetchMailBodyAsync(default, default!, default!, default!, default)
				.ReturnsForAnyArgs(Task.FromException<EmailDTO?>(new IOException("test")));

			(await NgAsync("attachment.list", Args(id))).Should().Contain("取得できない");
		}

		[Theory]
		[InlineData("attachment.list")]
		[InlineData("attachment.save")]
		[InlineData("attachment.scan")]
		public async Task MissingMail_Fails(string cmd)
		{
			var extra = cmd == "attachment.save" ? new[] { ("all", "true"), ("out", _out) } : Array.Empty<(string, string)>();
			(await NgAsync(cmd, Args("999", extra))).Should().Contain("メールが見つかりません");
			(await NgAsync(cmd, Args("abc", extra))).Should().Contain("メールIDが必要です");
		}

		[Fact]
		public async Task Save_All_WritesContentsAndNumbersDuplicateNames()
		{
			var id = await AddMailAsync(true, Attachment("a.txt", "1つ目"), Attachment("a.txt", "2つ目"), Attachment("b.txt", "B"));

			var rows = await OkAsync("attachment.save", Args(id, ("all", "true"), ("out", _out)));

			SavedNames().Should().Equal("a (2).txt", "a.txt", "b.txt");
			File.ReadAllText(Path.Combine(_out, "a.txt")).Should().Be("1つ目");
			File.ReadAllText(Path.Combine(_out, "a (2).txt")).Should().Be("2つ目");
			rows[1].GetProperty("path").GetString().Should().Be(Path.Combine(_out, "a (2).txt"));
			rows[0].GetProperty("scanStatus").GetString().Should().Be("NotScanned", "スキャナが無い構成でも保存でき、未スキャンと分かる");
		}

		[Fact]
		public async Task Save_Index_WritesOnlyThatOne_AndKeepsExistingFile()
		{
			var id = await AddMailAsync(true, Attachment("a.txt", "A"), Attachment("b.txt", "新"));
			Directory.CreateDirectory(_out);
			File.WriteAllText(Path.Combine(_out, "b.txt"), "既存");

			await OkAsync("attachment.save", Args(id, ("index", "2"), ("out", _out)));

			SavedNames().Should().Equal("b (2).txt", "b.txt");
			File.ReadAllText(Path.Combine(_out, "b.txt")).Should().Be("既存");
			File.ReadAllText(Path.Combine(_out, "b (2).txt")).Should().Be("新");
		}

		[Fact]
		public async Task Save_NameWithPath_StaysInsideOutputFolder()
		{
			var id = await AddMailAsync(true, Attachment(@"..\..\evil.txt", "x"), Attachment("../up.txt", "y"));

			await OkAsync("attachment.save", Args(id, ("all", "true"), ("out", _out)));

			SavedNames().Should().HaveCount(2);
			Directory.GetFiles(_root, "*.txt", SearchOption.AllDirectories)
				.Should().OnlyContain(f => Path.GetDirectoryName(f) == _out);
		}

		[Fact]
		public async Task Save_InvalidOptions_FailWithoutWriting()
		{
			var id = await AddMailAsync(true, Attachment("a.txt", "A"));

			(await NgAsync("attachment.save", Args(id, ("out", _out)))).Should().Contain("どちらか一方");
			(await NgAsync("attachment.save", Args(id, ("index", "1"), ("all", "true"), ("out", _out)))).Should().Contain("どちらか一方");
			(await NgAsync("attachment.save", Args(id, ("all", "true")))).Should().Contain("--out");
			(await NgAsync("attachment.save", Args(id, ("all", "true"), ("out", "true")))).Should().Contain("--out の値");
			(await NgAsync("attachment.save", Args(id, ("all", "true"), ("out", "relative")))).Should().Contain("絶対パス");
			(await NgAsync("attachment.save", Args(id, ("all", "true"), ("output", _out)))).Should().Contain("--output");
			foreach (var index in new[] { "0", "2", "x" })
				(await NgAsync("attachment.save", Args(id, ("index", index), ("out", _out)))).Should().Contain("1 から 1 まで");
			(await NgAsync("attachment.save", Args(await AddMailAsync(true), ("all", "true"), ("out", _out)))).Should().Contain("ありません");
			Directory.Exists(_out).Should().BeFalse();
		}

		[Fact]
		public async Task Save_BrokenContent_FailsWithoutWriting()
		{
			var broken = Attachment("b.txt", "B");
			broken.Base64Content = "%%%";
			var id = await AddMailAsync(true, Attachment("a.txt", "A"), broken);

			(await NgAsync("attachment.save", Args(id, ("all", "true"), ("out", _out)))).Should().Contain("2: b.txt");
			SavedNames().Should().BeEmpty();
		}

		[Fact]
		public async Task Save_WithScanner_ScansFirst_AndRefusesDetected()
		{
			UseScanner(new FakeScanner());
			var id = await AddMailAsync(true, Attachment("ok.txt", "OK"), Attachment("bad.txt", "virus"));

			(await NgAsync("attachment.save", Args(id, ("all", "true"), ("out", _out)))).Should().Contain("2: bad.txt");
			SavedNames().Should().BeEmpty("検出された添付が含まれるときは1件も保存しない");

			var rows = await OkAsync("attachment.save", Args(id, ("index", "1"), ("out", _out)));
			rows[0].GetProperty("scanStatus").GetString().Should().Be("Clean");
			SavedNames().Should().Equal("ok.txt");

			// スキャナが無い構成でも、保存済みの検出結果に従う
			UseScanner(null);
			(await NgAsync("attachment.save", Args(id, ("index", "2"), ("out", _out)))).Should().Contain("検出");
		}

		[Fact]
		public async Task Scan_StoresResults_AndDoesNotScanAgain()
		{
			var scanner = new FakeScanner();
			UseScanner(scanner);
			var id = await AddMailAsync(true, Attachment("ok.txt", "OK"), Attachment("bad.txt", "virus"));

			(await OkAsync("attachment.scan", Args(id, ("index", "2")))).Should().ContainSingle();
			scanner.Scanned.Should().Equal("bad.txt");
			var rows = await OkAsync("attachment.scan", Args(id));

			rows.Select(r => r.GetProperty("scanStatus").GetString()).Should().Equal("Clean", "Detected");
			scanner.Scanned.Should().Equal("bad.txt", "ok.txt");
			(await OkAsync("attachment.list", Args(id))).Select(r => r.GetProperty("scanStatus").GetString()).Should().Equal("Clean", "Detected");
		}

		[Fact]
		public async Task Scan_WhenUndetermined_FailsAndStaysNotScanned()
		{
			UseScanner(new FakeScanner());
			var id = await AddMailAsync(true, Attachment("e.txt", "broken"), Attachment("u.txt", "unknown"), Attachment("ok.txt", "OK"));

			var error = await NgAsync("attachment.scan", Args(id));

			error.Should().Contain("1: e.txt").And.Contain("2: u.txt").And.NotContain("ok.txt");
			(await OkAsync("attachment.list", Args(id))).Select(r => r.GetProperty("scanStatus").GetString())
				.Should().Equal("NotScanned", "NotScanned", "Clean");
		}

		[Fact]
		public async Task Scan_WithoutScanner_Fails()
		{
			var id = await AddMailAsync(true, Attachment("a.txt", "A"));
			(await NgAsync("attachment.scan", Args(id))).Should().Contain("スキャナ未登録");
		}

		[Theory]
		[InlineData("報告書.pdf", "報告書.pdf")]
		[InlineData(@"..\a/b:c.txt", ".._a_b_c.txt")]
		[InlineData("a\r\n.txt", "a__.txt")]
		[InlineData("name. . ", "name")]
		[InlineData("..", "unknown")]
		[InlineData("", "unknown")]
		[InlineData(null, "unknown")]
		[InlineData("con.txt", "_con.txt")]
		[InlineData("LPT1", "_LPT1")]
		[InlineData("COMPANY.txt", "COMPANY.txt")]
		public void SafeFileName_RemovesDangerousParts(string? name, string expected)
			=> CliAttachment.SafeFileName(name).Should().Be(expected);

		[Fact]
		public void SafeFileName_ShortensLongName_KeepingExtension()
			=> CliAttachment.SafeFileName(new string('あ', 300) + ".pdf").Should().HaveLength(200).And.EndWith(".pdf");
	}
}
