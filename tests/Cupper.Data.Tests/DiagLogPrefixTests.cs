using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Imap;
using Cupper.Mail.Services.Pop3;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 受信系の失敗ログの先頭にプロトコルのプレフィックス（<c>[POP3]</c> / <c>[IMAP4]</c>）が付くことの検証
	/// （CupperPro `CR-2026-08-10-imap-diag-log-prefix.md`）。Pro の種別別診断ログはメッセージ先頭の
	/// プレフィックス（<c>StartsWith</c>）で振り分けるため、付いていない失敗は受信状況ダイアログの「ログ」タブに残らない。
	///
	/// プロセッサは空のホスト名で接続前に失敗させる（ネットワークには出ない）。
	/// <see cref="CpLog"/> はプロセス全体で共有されるため、捕捉用のロガーをテストごとに登録・解除する
	/// （アセンブリ単位で並列実行は無効）。
	/// </summary>
	public sealed class DiagLogPrefixTests : IAsyncLifetime
	{
		private readonly List<(CpLog.Level Level, string Message)> _lines = new();
		private readonly Action<CpLog.Level, ConsoleColor, ConsoleColor, string, object?, string, int> _capture;
		private string _root = string.Empty;

		public DiagLogPrefixTests()
		{
			_capture = (level, fore, back, message, data, file, line) =>
			{
				lock (_lines) _lines.Add((level, message));
			};
		}

		public Task InitializeAsync()
		{
			CpLog.AddLogger(_capture, "IWDE");
			return Task.CompletedTask;
		}

		public Task DisposeAsync()
		{
			CpLog.RemoveLogger(_capture);
			SqliteConnection.ClearAllPools();
			if (!string.IsNullOrEmpty(_root))
			{
				try { Directory.Delete(_root, recursive: true); }
				catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* 一時領域のため無視 */ }
			}
			return Task.CompletedTask;
		}

		// ───────── プロセッサ（コマンド失敗） ─────────

		[Fact]
		public async Task Pop3Processor_WhenCommandFails_LogsErrorWithPop3Prefix()
		{
			await using var proc = new Pop3Processor(41, new BaseAccountDTO { MailAddress = "a@example.com" },
				new Pop3AccountDTO { Pop3Host = "" });

			var act = async () => await proc.ReceiveHeadersAsync(
				new HashSet<string>(), new HashSet<string>(), _ => Task.CompletedTask, "acct");

			await act.Should().ThrowAsync<InvalidOperationException>();
			ErrorsContaining("POP3 ホスト名が指定されていません").Should().ContainSingle()
				.Which.Should().StartWith("[POP3][POP3[41]] コマンド ");
		}

		[Fact]
		public async Task ImapProcessor_WhenCommandFails_LogsErrorWithImap4Prefix()
		{
			await using var proc = new ImapProcessor(42, new BaseAccountDTO { MailAddress = "a@example.com" },
				new ImapAccountDTO { ImapHost = "" });

			var act = async () => await proc.ReceiveHeadersAsync(new HashSet<string>(), _ => Task.CompletedTask, "acct");

			await act.Should().ThrowAsync<InvalidOperationException>();
			ErrorsContaining("IMAP ホスト名が指定されていません").Should().ContainSingle()
				.Which.Should().StartWith("[IMAP4][IMAP[42]] コマンド ");
		}

		[Fact]
		public async Task ImapIdleWatcher_WhenConnectFails_LogsErrorWithImap4Prefix()
		{
			var watcher = new ImapIdleWatcher(43, new BaseAccountDTO { MailAddress = "a@example.com" },
				new ImapAccountDTO { ImapHost = "" }, () => { });
			try
			{
				watcher.Start();
				var deadline = DateTime.UtcNow.AddSeconds(10);
				while (DateTime.UtcNow < deadline && ErrorsContaining("IMAP ホスト名が指定されていません").Count == 0)
					await Task.Delay(50);
			}
			finally
			{
				await watcher.DisposeAsync();
			}

			ErrorsContaining("IMAP ホスト名が指定されていません").Should().NotBeEmpty()
				.And.OnlyContain(m => m.StartsWith("[IMAP4][ImapIdle[43]] コマンド ", StringComparison.Ordinal));
		}

		// ───────── 受信タスク（Receive の失敗） ─────────

		[Theory]
		[InlineData(EnumAccountType.POP3, "[POP3]")]
		[InlineData(EnumAccountType.IMAP, "[IMAP4]")]
		public async Task MailReader_WhenReceiveFails_LogsErrorWithProtocolPrefix(EnumAccountType type, string prefix)
		{
			NetworkUtil.IsAvailable().Should().BeTrue("この検証はオンライン環境を前提とする（オフラインでは受信がスキップされる）");
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			await using var writer = new DbWriterProcessor("TestWriter", provider);
			await using var reader = new DbReaderProcessor("TestReader", provider);

			var pop3 = Substitute.For<IPop3Service>();
			var imap = Substitute.For<IImapService>();
			const string reason = "受信に失敗する理由（テスト）";
			pop3.ReceiveMailListAsync(default, default!, default!, default!, default!, default!)
				.ReturnsForAnyArgs(Task.FromException<int>(new IOException(reason)));
			imap.ReceiveMailListAsync(default, default!, default!, default!, default!)
				.ReturnsForAnyArgs(Task.FromException<int>(new IOException(reason)));

			var account = new AccountDTO
			{
				ID = 7,
				BaseAccount = new BaseAccountDTO { AccountType = type, AccountName = "診断", MailAddress = "a@example.com" },
			};
			await using var mr = new MailReader(account, pop3, imap,
				new DbMailService(provider), new DbAttachmentService(provider), new DbAccountOptionsService(provider),
				new DbMailFieldService(provider), new DbSyncLogService(provider), writer, reader);

			await mr.ReceiveOnceAsync();

			ErrorsContaining(reason).Should().ContainSingle()
				.Which.Should().StartWith($"{prefix}[Receiver[7:診断]] コマンド 'Receive' が失敗しました: ");
		}

		// ───────── ヘルパ ─────────

		/// <summary>エラーレベルのうち、指定文字列を含むメッセージ（バッファを吐き出してから集計する）。</summary>
		private List<string> ErrorsContaining(string text)
		{
			CpLog.Flush();
			lock (_lines)
				return _lines.Where(l => l.Level == CpLog.Level.Error && l.Message.Contains(text, StringComparison.Ordinal))
					.Select(l => l.Message).ToList();
		}
	}
}
