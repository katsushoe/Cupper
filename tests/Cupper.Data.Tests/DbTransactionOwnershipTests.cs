using System;
using System.Data;
using System.IO;
using Cupper.Core;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// トランザクションの接続所有権（A-8 の修正）の検証。
	/// 借用トランザクション（<see cref="OpenedConnection.BeginTransaction"/>）は Commit/Rollback で
	/// 共有接続を閉じず、呼び出し側がそのまま再利用できる。所有トランザクションは閉じる。完全オフライン。
	/// </summary>
	public sealed class DbTransactionOwnershipTests : IDisposable
	{
		private readonly string _root;

		public DbTransactionOwnershipTests()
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

		private static void InsertMail(OpenedConnection conn, string mid)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"INSERT INTO ""mails"" (""account_type"",""account_id"",""headers"",""mail_from"",""mail_to"",""mail_cc"",""subject"",""text_body"",""html_body"",""sent_date_tick"",""received_date_tick"",""message_id"",""search_text"")
VALUES ('IMAP',1,'','a','b','','s','t','h',0,0,@mid,'');";
			var p = cmd.CreateParameter(); p.ParameterName = "@mid"; p.Value = mid; cmd.Parameters.Add(p);
			cmd.ExecuteNonQuery();
		}

		private static long CountMails(OpenedConnection conn)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT COUNT(*) FROM ""mails"";";
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		// 注: MailDbConnection.OpenConnection()/BeginTransaction() は静的 Lazy provider を使い、
		// テスト間で root が変わると最初の root をキャッシュしてしまう。ここでは他テストと同様に
		// ConnectionString プロパティ（現在の root を都度評価）から接続を組み立てて分離する。
		private static OpenedConnection OpenOwned() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		[Fact]
		public void OpenConnection_EnablesWalJournalMode()
		{
			// ApplyPragmas が WAL を実際に有効化していること（④の可視化修正の正常系・回帰ガード）。
			using var conn = OpenOwned();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = "PRAGMA journal_mode;";
			Convert.ToString(cmd.ExecuteScalar())!.ToLowerInvariant().Should().Be("wal");
		}

		[Fact]
		public void OpenConnection_SetsJournalSizeLimitTo64MB()
		{
			// ApplyPragmas が journal_size_limit を張っていること。未設定（既定 -1＝無制限）だと
			// チェックポイント後も WAL ファイルが縮まず、実機で 157MB まで肥大した（2026-07-29）。
			using var conn = OpenOwned();
			using var cmd = conn.CreateCommand();
			cmd.CommandText = "PRAGMA journal_size_limit;";
			Convert.ToInt64(cmd.ExecuteScalar()).Should().Be(64L * 1024 * 1024);
		}

		[Fact]
		public void RawConnection_WithoutApplyPragmas_HasUnlimitedJournalSizeLimit()
		{
			// 対比：接続文字列では設定されない（＝上限は ApplyPragmas が張っている）ことを固定する。
			// メールDB とは別ファイルを使う。同一ファイルだと接続プールから PRAGMA 適用済みの接続が
			// 再利用され、テストの実行順で結果が変わり得るため。
			var path = Path.Combine(_root, "raw-pragma-check.db");
			using var raw = new SqliteConnection($"Data Source={path};");
			raw.Open();
			using var cmd = raw.CreateCommand();
			cmd.CommandText = "PRAGMA journal_size_limit;";
			Convert.ToInt64(cmd.ExecuteScalar()).Should().Be(-1);
		}

		[Fact]
		public void BorrowedTransaction_Commit_KeepsSharedConnectionOpenAndReusable()
		{
			using var conn = OpenOwned();

			var tx1 = conn.BeginTransaction();
			InsertMail(conn, "m1");
			tx1.Commit();

			// 核心：Commit しても共有接続は閉じない（従来はここで閉じ、呼び出し側が開き直していた）。
			conn.IsOpen.Should().BeTrue();
			conn.Connection.State.Should().Be(ConnectionState.Open);

			// そのまま再利用して 2 回目のトランザクションも成功する。
			var tx2 = conn.BeginTransaction();
			InsertMail(conn, "m2");
			tx2.Commit();

			conn.IsOpen.Should().BeTrue();
			CountMails(conn).Should().Be(2);
		}

		[Fact]
		public void BorrowedTransaction_Rollback_RevertsButKeepsConnectionOpen()
		{
			using var conn = OpenOwned();

			var tx = conn.BeginTransaction();
			InsertMail(conn, "will-rollback");
			tx.Rollback();

			conn.IsOpen.Should().BeTrue();
			conn.Connection.State.Should().Be(ConnectionState.Open);
			CountMails(conn).Should().Be(0, "ロールバックで挿入は取り消される");
		}

		[Fact]
		public void OwningTransaction_Commit_ClosesItsOwnConnection()
		{
			// 新規接続を所有するトランザクション（Commit で閉じる）。
			var tx = new Transaction(new SqliteConnection(MailDbConnection.ConnectionString));
			using (var cmd = tx.CreateCommand())
			{
				cmd.CommandText = @"INSERT INTO ""mails"" (""account_type"",""account_id"",""headers"",""mail_from"",""mail_to"",""mail_cc"",""subject"",""text_body"",""html_body"",""sent_date_tick"",""received_date_tick"",""message_id"",""search_text"")
VALUES ('IMAP',1,'','a','b','','s','t','h',0,0,'own','');";
				cmd.ExecuteNonQuery();
			}
			tx.Commit();

			// 所有トランザクションは Commit で自分の接続を閉じる。
			tx.IsOpen.Should().BeFalse();

			// 別接続で永続化を確認。
			using var check = OpenOwned();
			CountMails(check).Should().Be(1);
		}

		[Fact]
		public void NestedTransaction_BorrowsParentConnection_AndReleasesSavepoint()
		{
			// 以前は基底 OpenedConnection ctor が共有接続を再 Open していた（潜在バグ②）。
			// 借用化により再 Open せず、SAVEPOINT の解放のみで動作する。
			var conn = new SqliteConnection(MailDbConnection.ConnectionString);
			using var outer = new Transaction(conn); // 所有・BEGIN

			var nested = outer.BeginNestedTransaction();
			using (var cmd = nested.CreateCommand())
			{
				cmd.CommandText = @"INSERT INTO ""mails"" (""account_type"",""account_id"",""headers"",""mail_from"",""mail_to"",""mail_cc"",""subject"",""text_body"",""html_body"",""sent_date_tick"",""received_date_tick"",""message_id"",""search_text"")
VALUES ('IMAP',1,'','a','b','','s','t','h',0,0,'nested','');";
				cmd.ExecuteNonQuery();
			}
			nested.Commit();  // RELEASE SAVEPOINT
			outer.Commit();   // COMMIT + 自接続クローズ

			using var check = OpenOwned();
			CountMails(check).Should().Be(1);
		}
	}
}
