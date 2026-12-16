using System;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// CR-2026-07-13-pop3-refetch-loop の回帰テスト。
	/// SaveEmailAsync の重複判定を「pop3_uid が正準・message_id は空UID時のみのフォールバック」に
	/// 限定したことで、① 同一 Message-ID の別メッセージが別行として保存されること、
	/// ② UIDL 欠落（空UID）の再受信では既存行を潰さず UPDATE すること、
	/// ③ GetExistingMessageIdsAsync が空UID再受信スキップ用の集合を返すこと、を検証する。完全オフライン。
	/// </summary>
	public sealed class Pop3RefetchLoopTests : IDisposable
	{
		private readonly string _root;

		public Pop3RefetchLoopTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static DbMailService Svc() =>
			new DbMailService(new ConnectionProvider(MailDbConnection.ConnectionString));

		private static EmailDTO Header(string uid, string messageId, string subject) => new EmailDTO
		{
			AccountType = EnumAccountType.POP3,
			AccountID = 1,
			Headers = new[] { "" },
			From = new[] { "alice@example.com" },
			To = new[] { "bob@example.com" },
			Cc = Array.Empty<string>(),
			Subject = subject,
			MessageId = messageId,
			Pop3Uid = uid,
			BodyFetched = false,
			SentDate = new DateTime(2026, 1, 1),
			ReceivedDate = new DateTime(2026, 1, 1),
		};

		private static async Task<long> CountRowsAsync()
		{
			using var c = new SqliteConnection(MailDbConnection.ConnectionString);
			await c.OpenAsync();
			using var cmd = c.CreateCommand();
			cmd.CommandText = @"SELECT COUNT(*) FROM ""mails"" WHERE ""account_id"" = 1;";
			return Convert.ToInt64(await cmd.ExecuteScalarAsync());
		}

		[Fact]
		public async Task SaveEmail_SameMessageIdDifferentNonEmptyUid_InsertsSeparateRows()
		{
			var svc = Svc();
			using var conn = Open();

			// 同一 Message-ID・異なる非空 UID の2通（UIDL 重複/不安定の再現）。
			var id1 = await svc.SaveEmailAsync(conn, Header("UID-A", "<dup@x>", "one"));
			var id2 = await svc.SaveEmailAsync(conn, Header("UID-B", "<dup@x>", "two"));

			// message_id だけで collapse せず、別行として保存される。
			id2.Should().NotBe(id1);
			(await CountRowsAsync()).Should().Be(2);
		}

		[Fact]
		public async Task SaveEmail_SameUid_UpdatesInPlace()
		{
			var svc = Svc();
			using var conn = Open();

			var id1 = await svc.SaveEmailAsync(conn, Header("UID-A", "<m1@x>", "first"));
			var id2 = await svc.SaveEmailAsync(conn, Header("UID-A", "<m1@x>", "first-again"));

			id2.Should().Be(id1);
			(await CountRowsAsync()).Should().Be(1);
		}

		[Fact]
		public async Task SaveEmail_EmptyUidReceivedThenMatchingMessageId_UpdatesExistingEmptyUidRow()
		{
			var svc = Svc();
			using var conn = Open();

			// 既存行が空UID（本文フェッチ済みだが UIDL 欠落で保存された想定）。
			var id1 = await svc.SaveEmailAsync(conn, Header(string.Empty, "<m2@x>", "body-fetched"));
			// 同じ空UID・同じ message_id の再受信は既存行を UPDATE（別行を作らない）。
			var id2 = await svc.SaveEmailAsync(conn, Header(string.Empty, "<m2@x>", "re-received"));

			id2.Should().Be(id1);
			(await CountRowsAsync()).Should().Be(1);
		}

		[Fact]
		public async Task SaveEmail_NonEmptyUidMatchingExistingEmptyUidRowByMessageId_UpdatesAndAdoptsUid()
		{
			var svc = Svc();
			using var conn = Open();

			// 既存が空UID行。あとから UID 付きで同じ message_id を再受信したら、
			// 既存行を UPDATE して uid を採用する（別行を作らない＝本文を潰さない従来意図を維持）。
			var id1 = await svc.SaveEmailAsync(conn, Header(string.Empty, "<m3@x>", "no-uid"));
			var id2 = await svc.SaveEmailAsync(conn, Header("UID-Z", "<m3@x>", "now-with-uid"));

			id2.Should().Be(id1);
			(await CountRowsAsync()).Should().Be(1);

			// 次サイクルでは uid が既知集合に入る。
			var uids = await svc.GetExistingUidsAsync(conn, 1);
			uids.Should().Contain("UID-Z");
		}

		[Fact]
		public async Task GetExistingMessageIds_ReturnsNonEmptyMessageIdsForAccount()
		{
			var svc = Svc();
			using var conn = Open();

			await svc.SaveEmailAsync(conn, Header("UID-A", "<a@x>", "a"));
			await svc.SaveEmailAsync(conn, Header(string.Empty, "<b@x>", "b")); // 空UID・message_id あり
			await svc.SaveEmailAsync(conn, Header("UID-C", string.Empty, "c")); // message_id なし → 集合に含めない

			var ids = await svc.GetExistingMessageIdsAsync(conn, 1);

			ids.Should().Contain("<a@x>");
			ids.Should().Contain("<b@x>");
			ids.Should().NotContain(string.Empty);
		}
	}
}
