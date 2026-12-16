using System;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="DbAccountOptionsService"/> の読み書き経路の検証（Phase 3「テスト拡充」）。
	///
	/// 主眼は2つ。①<c>SaveAsync</c> の3分岐（ID 一致 → account_id 一致 → 新規）が
	/// アカウントあたり1行を保つこと。②読み取り時の既定値フォールバック
	/// （<c>view_format</c> / <c>detail_header_fields</c> / <c>list_columns</c> が空文字のとき）。
	/// 一時DB上で完結し、ネットワークには出ない。
	/// </summary>
	public sealed class DbAccountOptionsServiceTests : IDisposable
	{
		private readonly string _root;
		private readonly DbAccountOptionsService _svc;

		public DbAccountOptionsServiceTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_svc = new DbAccountOptionsService(new ConnectionProvider(MailDbConnection.ConnectionString));
		}

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static long Scalar(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		private static void Exec(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		private static AccountOptionsDTO Options(long accountId, string signature = "署名", long id = 0) => new()
		{
			ID = id,
			AccountId = accountId,
			SavingOption = 1,
			MailSavingDays = 30,
			MailSavingMails = 500,
			MailFormat = "html",
			Signature = signature,
			ViewFormat = "html",
			DetailHeaderFields = "subject,from",
			ListColumns = "subject,date",
			JunkRetentionDays = 14,
		};

		// ───────── 保存と読み取りの往復 ─────────

		[Fact]
		public async Task Insert_ThenGetById_RoundTripsEveryField()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Options(accountId: 7));

			var got = await _svc.GetByIdAsync(conn, id);

			got.Should().NotBeNull();
			got!.ID.Should().Be(id);
			got.AccountId.Should().Be(7);
			got.SavingOption.Should().Be(1);
			got.MailSavingDays.Should().Be(30);
			got.MailSavingMails.Should().Be(500);
			got.MailFormat.Should().Be("html");
			got.Signature.Should().Be("署名");
			got.ViewFormat.Should().Be("html");
			got.DetailHeaderFields.Should().Be("subject,from");
			got.ListColumns.Should().Be("subject,date");
			got.JunkRetentionDays.Should().Be(14);
		}

		[Fact]
		public async Task GetByAccountId_ReturnsThatAccountsRow_AndNullWhenMissing()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Options(accountId: 1, signature: "A の署名"));
			await _svc.InsertAsync(conn, Options(accountId: 2, signature: "B の署名"));

			(await _svc.GetByAccountIdAsync(conn, 2))!.Signature.Should().Be("B の署名");
			(await _svc.GetByAccountIdAsync(conn, 3)).Should().BeNull();
		}

		[Fact]
		public async Task GetAll_OrdersById()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Options(accountId: 9, signature: "1番目"));
			await _svc.InsertAsync(conn, Options(accountId: 2, signature: "2番目"));

			var all = await _svc.GetAllAsync(conn);

			all.Should().HaveCount(2);
			all[0].Signature.Should().Be("1番目", "account_id 順ではなく ID 順");
			all[1].Signature.Should().Be("2番目");
		}

		// ───────── 既定値フォールバック ─────────

		[Fact]
		public async Task Get_WhenDisplaySettingsAreEmpty_FallsBackToDefaults()
		{
			using var conn = Open();
			var dto = Options(accountId: 1);
			dto.ViewFormat = string.Empty;
			dto.DetailHeaderFields = string.Empty;
			dto.ListColumns = string.Empty;
			var id = await _svc.InsertAsync(conn, dto);

			var got = await _svc.GetByIdAsync(conn, id);

			got!.ViewFormat.Should().Be("text");
			got.DetailHeaderFields.Should().Be("subject,from,to,date");
			got.ListColumns.Should().Be("starred,subject,from,to,date");
		}

		[Fact]
		public async Task Get_WhenListColumnsCameFromTheSchemaDefault_MatchesTheCodeDefault()
		{
			using var conn = Open();
			// 列を省いて INSERT すると SQLite の DEFAULT が入る。かつてスキーマ既定だけが ID 列を
			// 含んでおり、列追加より前からあった行だけ一覧に ID 列が出ていた。両者を揃えたので、
			// 「行の作られ方によって既定が変わらない」ことをここで固定する。
			Exec(conn, @"INSERT INTO ""account_options"" (""account_id"") VALUES (1);");

			var got = await _svc.GetByAccountIdAsync(conn, 1);

			got!.ListColumns.Should().Be("starred,subject,from,to,date",
				"スキーマ既定と、空文字のときのコード側既定は同じでなければならない（ID 列は既定で非表示）");
			got.ListColumns.Should().Be(new AccountOptionsDTO().ListColumns, "DTO の初期値とも一致すること");
			got.ViewFormat.Should().Be("text");
			got.MailSavingDays.Should().Be(7, "スキーマ既定");
			got.MailSavingMails.Should().Be(100, "スキーマ既定");
		}

		// ───────── 更新・削除 ─────────

		[Fact]
		public async Task Update_ChangesEveryField()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Options(accountId: 1));

			var updated = Options(accountId: 2, signature: "更新後", id: id);
			updated.SavingOption = 0;
			updated.MailSavingDays = 1;
			updated.MailSavingMails = 2;
			updated.MailFormat = "text";
			updated.ViewFormat = "text";
			updated.DetailHeaderFields = "date";
			updated.ListColumns = "id";
			updated.JunkRetentionDays = 0;

			(await _svc.UpdateAsync(conn, updated)).Should().BeTrue();

			var got = await _svc.GetByIdAsync(conn, id);
			got!.AccountId.Should().Be(2, "account_id も更新対象である");
			got.Signature.Should().Be("更新後");
			got.MailSavingDays.Should().Be(1);
			got.MailSavingMails.Should().Be(2);
			got.MailFormat.Should().Be("text");
			got.DetailHeaderFields.Should().Be("date");
			got.ListColumns.Should().Be("id");
			got.JunkRetentionDays.Should().Be(0);
		}

		[Fact]
		public async Task UpdateById_WhenIdDoesNotExist_ReturnsFalse()
		{
			using var conn = Open();
			(await _svc.UpdateByIdAsync(conn, 999, Options(accountId: 1))).Should().BeFalse();
			Scalar(conn, @"SELECT COUNT(*) FROM ""account_options""").Should().Be(0, "空振りの更新で行を作ってはならない");
		}

		[Fact]
		public async Task Delete_RemovesTheRow_AndReturnsFalseWhenNothingMatched()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Options(accountId: 1));

			(await _svc.DeleteAsync(conn, id)).Should().BeTrue();
			(await _svc.GetByIdAsync(conn, id)).Should().BeNull();
			(await _svc.DeleteAsync(conn, id)).Should().BeFalse();
		}

		[Fact]
		public async Task DeleteByAccountId_RemovesEveryRowForThatAccountOnly()
		{
			using var conn = Open();
			await _svc.InsertAsync(conn, Options(accountId: 1));
			await _svc.InsertAsync(conn, Options(accountId: 1)); // 重複行があっても取りこぼさない
			await _svc.InsertAsync(conn, Options(accountId: 2));

			(await _svc.DeleteByAccountIdAsync(conn, 1)).Should().BeTrue();

			Scalar(conn, @"SELECT COUNT(*) FROM ""account_options"" WHERE ""account_id""=1").Should().Be(0);
			Scalar(conn, @"SELECT COUNT(*) FROM ""account_options"" WHERE ""account_id""=2").Should().Be(1, "他アカウントは巻き込まない");
		}

		[Fact]
		public async Task DeleteByAccountId_WhenNothingMatched_ReturnsFalse()
		{
			using var conn = Open();
			(await _svc.DeleteByAccountIdAsync(conn, 1)).Should().BeFalse();
		}

		// ───────── SaveAsync の3分岐 ─────────

		[Fact]
		public async Task Save_WithExistingId_UpdatesInPlace()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Options(accountId: 1, signature: "保存前"));

			var savedId = await _svc.SaveAsync(conn, Options(accountId: 1, signature: "保存後", id: id));

			savedId.Should().Be(id);
			Scalar(conn, @"SELECT COUNT(*) FROM ""account_options""").Should().Be(1);
			(await _svc.GetByIdAsync(conn, id))!.Signature.Should().Be("保存後");
		}

		[Fact]
		public async Task Save_WithZeroId_ButExistingAccountId_UpdatesThatRowInsteadOfAddingOne()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Options(accountId: 1, signature: "保存前"));

			var savedId = await _svc.SaveAsync(conn, Options(accountId: 1, signature: "保存後"));

			savedId.Should().Be(id, "ID 未指定でも account_id で既存行を引き当てる");
			Scalar(conn, @"SELECT COUNT(*) FROM ""account_options""").Should().Be(1, "アカウントあたり1行を保つ");
			(await _svc.GetByAccountIdAsync(conn, 1))!.Signature.Should().Be("保存後");
		}

		[Fact]
		public async Task Save_WithUnknownId_ButExistingAccountId_UpdatesTheAccountRow()
		{
			using var conn = Open();
			var id = await _svc.InsertAsync(conn, Options(accountId: 1, signature: "保存前"));

			var savedId = await _svc.SaveAsync(conn, Options(accountId: 1, signature: "保存後", id: 999));

			savedId.Should().Be(id, "存在しない ID は account_id での引き当てへ落ちる");
			Scalar(conn, @"SELECT COUNT(*) FROM ""account_options""").Should().Be(1);
		}

		[Fact]
		public async Task Save_WhenAccountHasNoRowYet_Inserts()
		{
			using var conn = Open();
			var savedId = await _svc.SaveAsync(conn, Options(accountId: 1));

			savedId.Should().BeGreaterThan(0);
			(await _svc.GetByAccountIdAsync(conn, 1)).Should().NotBeNull();
		}

		[Fact]
		public async Task Save_WithAccountIdZero_AlwaysInserts()
		{
			using var conn = Open();
			await _svc.SaveAsync(conn, Options(accountId: 0));
			await _svc.SaveAsync(conn, Options(accountId: 0));

			// account_id=0 は引き当ての対象外（dto.AccountId > 0 のときだけ検索する）ため、
			// 呼ぶたびに行が増える。アカウント未確定のまま保存しない前提を現行挙動として固定する。
			Scalar(conn, @"SELECT COUNT(*) FROM ""account_options""").Should().Be(2);
		}
	}
}
