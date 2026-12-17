using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Core.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Commands.Db;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// アカウントの表示順（<c>accounts.sort_order</c>）の検証（CupperPro `CR-2026-08-13-account-sort-order.md`）。
	///
	/// 守る契約：
	/// ・新規アカウントは常に末尾へ入る（呼び出し側の <see cref="AccountDTO.SortOrder"/> は使わない）
	/// ・読み取りは <c>sort_order</c> 昇順・同値は <c>ID</c> 昇順（マイグレーション直後は従来の ID 順のまま）
	/// ・通常の更新は <c>sort_order</c> を書き換えない（並べ替えは <see cref="ReorderAccountsCommand"/> だけ）
	/// ・並べ替えは「全部反映されるか、何も変わらないか」（存在しない ID／重複 ID は不成立で DB 不変）
	///
	/// 方式は <see cref="AuthErrorBackoffTests"/> と同じ（一時DB上の実プロセッサ・外部通信だけ代役）。
	/// </summary>
	public sealed class AccountSortOrderTests : IAsyncLifetime
	{
		private string _root = string.Empty;
		private ConnectionProvider _provider = null!;
		private DbWriterProcessor _writer = null!;
		private DbAccountService _dbAccount = null!;
		private AccountManager _manager = null!;

		public async Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			CryptoUtil.Init(Path.Combine(_root, "key.dat"));

			_provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_writer = new DbWriterProcessor("TestWriter", _provider);
			_dbAccount = new DbAccountService(_provider);

			var readerPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReader[{key}:{index}]", _provider));
			_manager = new AccountManager(
				_dbAccount, new DbAccountOptionsService(_provider), new DbFolderService(_provider), _writer,
				Substitute.For<IPop3Service>(), Substitute.For<IImapService>(),
				new DbMailService(_provider), new DbAttachmentService(_provider), new DbMailFieldService(_provider),
				new DbSyncLogService(_provider), readerPool);

			using var conn = new OpenedConnection(_provider.GetConnection());
			await _manager.ReloadAsync(conn);
		}

		public async Task DisposeAsync()
		{
			await _writer.DisposeAsync();
			SqliteConnection.ClearAllPools();
			try
			{
				// 鍵ファイルには ReadOnly|Hidden が付くため、属性を外してから削除する（DbAccountServiceTests と同じ）
				foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
					File.SetAttributes(f, FileAttributes.Normal);
				Directory.Delete(_root, recursive: true);
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				// 一時領域のため無視
			}
		}

		// ───────── ヘルパー ─────────

		private static AccountDTO NewAccount(string mailAddress, int sortOrder = 0) => new()
		{
			SortOrder = sortOrder,
			BaseAccount = new BaseAccountDTO
			{
				AccountType = EnumAccountType.POP3,
				AccountName = mailAddress,
				MailAddress = mailAddress,
				Password = "pw",
			},
			Pop3Account = new Pop3AccountDTO { Pop3Host = "pop.example.com", Pop3Port = 995, Pop3Ssl = EnumSslOption.SslOnConnect },
			SmtpAccount = new SmtpAccountDTO { SmtpHost = "smtp.example.com", SmtpPort = 587, SmtpSsl = EnumSslOption.StartTls },
		};

		private OpenedConnection Open() => new(_provider.GetConnection());

		/// <summary>DB へ直接 3 件入れる（サービス層の採番を通す）。戻り値は採番された ID（作成順）。</summary>
		private async Task<List<long>> InsertAsync(params string[] mailAddresses)
		{
			var ids = new List<long>();
			using var conn = Open();
			foreach (var m in mailAddresses)
				ids.Add(await _dbAccount.InsertAsync(conn, NewAccount(m)));
			return ids;
		}

		/// <summary>DB の生の <c>sort_order</c>（ID 昇順）。</summary>
		private static Dictionary<long, long> RawSortOrders()
		{
			using var conn = new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT ""ID"", ""sort_order"" FROM ""accounts"" ORDER BY ""ID"";";
			var map = new Dictionary<long, long>();
			using var r = cmd.ExecuteReader();
			while (r.Read()) map[r.GetInt64(0)] = r.GetInt64(1);
			return map;
		}

		private static void Exec(string sql)
		{
			using var conn = new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		private async Task<List<long>> GetAllIdsAsync()
		{
			using var conn = Open();
			return (await _dbAccount.GetAllAsync(conn)).Select(a => a.ID).ToList();
		}

		// ───────── 追加は常に末尾 ─────────

		[Fact]
		public async Task Insert_AppendsToEnd_WithConsecutiveSortOrders()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com", "c@example.com");

			RawSortOrders().Should().Equal(new Dictionary<long, long>
			{
				[ids[0]] = 0,
				[ids[1]] = 1,
				[ids[2]] = 2,
			}, "1件も無い状態からの最初の追加は 0、以後は最大値+1");
		}

		[Fact]
		public async Task Insert_IgnoresCallerSuppliedSortOrder()
		{
			using var conn = Open();
			await _dbAccount.InsertAsync(conn, NewAccount("a@example.com"));
			var id = await _dbAccount.InsertAsync(conn, NewAccount("b@example.com", sortOrder: -50));

			(await _dbAccount.GetByIdAsync(conn, id))!.SortOrder.Should().Be(1, "新規が先頭へ紛れ込まない");
		}

		[Fact]
		public async Task Insert_AfterReorder_StillGoesToTheEnd()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com");
			await _writer.Enqueue(new ReorderAccountsCommand(new[] { ids[1], ids[0] }));

			var newId = await InsertAsync("c@example.com");

			(await GetAllIdsAsync()).Should().Equal(ids[1], ids[0], newId[0]);
		}

		// ───────── 読み取りの並び ─────────

		[Fact]
		public async Task GetAll_OrdersBySortOrderThenById()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com", "c@example.com");
			// a=2, b=0, c=0 → b と c は同値なので ID 昇順で安定する
			Exec($@"UPDATE ""accounts"" SET ""sort_order"" = 2 WHERE ""ID"" = {ids[0]};");
			Exec($@"UPDATE ""accounts"" SET ""sort_order"" = 0 WHERE ""ID"" IN ({ids[1]}, {ids[2]});");

			(await GetAllIdsAsync()).Should().Equal(ids[1], ids[2], ids[0]);
		}

		[Fact]
		public async Task GetById_AndGetByMailAddress_ReturnSortOrder()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com");

			using var conn = Open();
			(await _dbAccount.GetByIdAsync(conn, ids[1]))!.SortOrder.Should().Be(1);
			(await _dbAccount.GetByMailAddressAsync(conn, "b@example.com"))!.SortOrder.Should().Be(1);
		}

		// ───────── 通常の更新は並びを変えない ─────────

		[Fact]
		public async Task Update_DoesNotChangeSortOrder()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com");
			await _writer.Enqueue(new ReorderAccountsCommand(new[] { ids[1], ids[0] }));

			using var conn = Open();
			var dto = (await _dbAccount.GetByIdAsync(conn, ids[0]))!;
			dto.SortOrder = 99; // 呼び出し側が古い値・不正な値を持っていても書かれない
			dto.BaseAccount.AccountName = "改名";
			await _dbAccount.UpdateAsync(conn, dto);

			var after = (await _dbAccount.GetByIdAsync(conn, ids[0]))!;
			after.BaseAccount.AccountName.Should().Be("改名");
			after.SortOrder.Should().Be(1, "並べ替え後の値のまま");
		}

		// ───────── マイグレーション ─────────

		[Fact]
		public async Task Migration_OnDbWithoutColumn_AddsItAndKeepsIdOrder()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com", "c@example.com");
			SqliteConnection.ClearAllPools();
			// 列追加前の DB を再現する（SQLite 3.35+ は DROP COLUMN 可。インデックス・トリガは sort_order を参照しない）
			Exec(@"ALTER TABLE ""accounts"" DROP COLUMN ""sort_order"";");

			MailDbSchema.Initialize();

			RawSortOrders().Values.Should().OnlyContain(v => v == 0, "既存行は全行 DEFAULT 0");
			(await GetAllIdsAsync()).Should().Equal(ids, "マイグレーション直後は従来の表示順（ID 順）のまま");
		}

		// ───────── 並べ替えコマンド ─────────

		[Fact]
		public async Task Reorder_AssignsZeroBasedSequenceInGivenOrder()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com", "c@example.com");

			var ok = await _writer.Enqueue(new ReorderAccountsCommand(new[] { ids[2], ids[0], ids[1] }));

			ok.Should().BeTrue();
			RawSortOrders().Should().Equal(new Dictionary<long, long>
			{
				[ids[0]] = 1,
				[ids[1]] = 2,
				[ids[2]] = 0,
			});
			(await GetAllIdsAsync()).Should().Equal(ids[2], ids[0], ids[1]);
		}

		[Fact]
		public async Task Reorder_WithUnknownId_ReturnsFalse_AndChangesNothing()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com", "c@example.com");
			await _writer.Enqueue(new ReorderAccountsCommand(new[] { ids[1], ids[0], ids[2] }));
			var before = RawSortOrders();

			// 存在しない ID が末尾にあるので、先頭2件の更新が済んだ後で不成立になる（ロールバックの確認）
			var ok = await _writer.Enqueue(new ReorderAccountsCommand(new[] { ids[2], ids[1], ids[0], 9999 }));

			ok.Should().BeFalse();
			RawSortOrders().Should().Equal(before, "1件でも失敗したら全体を取り消す");
		}

		[Fact]
		public async Task Reorder_WithDuplicateId_ReturnsFalse_AndChangesNothing()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com");
			var before = RawSortOrders();

			var ok = await _writer.Enqueue(new ReorderAccountsCommand(new[] { ids[0], ids[0], ids[1] }));

			ok.Should().BeFalse("連番が一意に決まらない");
			RawSortOrders().Should().Equal(before);
		}

		[Fact]
		public async Task Reorder_WithNullOrEmpty_ReturnsTrue_AndChangesNothing()
		{
			await InsertAsync("a@example.com", "b@example.com");
			var before = RawSortOrders();

			(await _writer.Enqueue(new ReorderAccountsCommand(null))).Should().BeTrue();
			(await _writer.Enqueue(new ReorderAccountsCommand(Array.Empty<long>()))).Should().BeTrue();

			RawSortOrders().Should().Equal(before);
		}

		// ───────── AccountManager ─────────

		[Fact]
		public async Task Manager_ReorderAccountsAsync_UpdatesAccountsOrder_AndRaisesEventOnce()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com", "c@example.com");
			using (var conn = Open()) await _manager.ReloadAsync(conn);
			var raised = 0;
			_manager.AccountsReordered += (_, _) => raised++;

			var ok = await _manager.ReorderAccountsAsync(new[] { ids[1], ids[2], ids[0] });

			ok.Should().BeTrue();
			raised.Should().Be(1);
			_manager.Accounts.Select(a => a.ID).Should().Equal(ids[1], ids[2], ids[0]);
			_manager.Accounts.Select(a => a.SortOrder).Should().Equal(new[] { 0, 1, 2 }, "内部保持は DB を読み直さずに更新される");
		}

		[Fact]
		public async Task Manager_ReorderAccountsAsync_WhenRejected_KeepsOrderAndRaisesNoEvent()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com");
			using (var conn = Open()) await _manager.ReloadAsync(conn);
			var raised = 0;
			_manager.AccountsReordered += (_, _) => raised++;

			var ok = await _manager.ReorderAccountsAsync(new[] { ids[1], ids[0], 9999 });

			ok.Should().BeFalse();
			raised.Should().Be(0);
			_manager.Accounts.Select(a => a.ID).Should().Equal(ids);
		}

		[Fact]
		public async Task Manager_ReorderAccountsAsync_WithEmpty_ReturnsTrue_WithoutEvent()
		{
			await InsertAsync("a@example.com");
			var raised = 0;
			_manager.AccountsReordered += (_, _) => raised++;

			(await _manager.ReorderAccountsAsync(Array.Empty<long>())).Should().BeTrue();
			raised.Should().Be(0);
		}

		[Fact]
		public async Task Manager_Accounts_OrdersBySortOrderThenById()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com", "c@example.com");
			Exec($@"UPDATE ""accounts"" SET ""sort_order"" = 5 WHERE ""ID"" = {ids[0]};");
			using (var conn = Open()) await _manager.ReloadAsync(conn);

			_manager.Accounts.Select(a => a.ID).Should().Equal(ids[1], ids[2], ids[0]);
		}

		[Fact]
		public async Task Manager_SaveAccountWithOptions_NewAccountGoesToEnd_ExistingKeepsPosition()
		{
			var ids = await InsertAsync("a@example.com", "b@example.com");
			await _writer.Enqueue(new ReorderAccountsCommand(new[] { ids[1], ids[0] }));
			using (var conn = Open()) await _manager.ReloadAsync(conn);

			// 新規：末尾へ（DB と内部保持が同じ値になる）
			await _manager.SaveAccountWithOptionsAsync(NewAccount("c@example.com"), null);
			var newest = _manager.Accounts.Last();
			newest.BaseAccount.MailAddress.Should().Be("c@example.com");
			newest.SortOrder.Should().Be(2);
			RawSortOrders()[newest.ID].Should().Be(2, "内部保持の値は DB の採番結果と一致する");

			// 既存：古い SortOrder を持つ DTO で保存しても並びは動かない
			var stale = _manager.Accounts.First(a => a.ID == ids[0]);
			stale.SortOrder = 0;
			stale.BaseAccount.AccountName = "改名";
			await _manager.SaveAccountWithOptionsAsync(stale, null);

			_manager.Accounts.Select(a => a.ID).Should().Equal(ids[1], ids[0], newest.ID);
			RawSortOrders()[ids[0]].Should().Be(1);
		}
	}
}
