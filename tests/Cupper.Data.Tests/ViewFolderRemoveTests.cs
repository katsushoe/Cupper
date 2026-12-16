using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Commands.Db;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// ビューフォルダ削除（cupper view remove）の検証。
	/// 本体＋条件（folder_rules）の削除、子を持つビューの削除拒否、
	/// システムフォルダ／存在しない ID の保護を、完全オフラインで確認する。
	/// </summary>
	public sealed class ViewFolderRemoveTests : IDisposable
	{
		private readonly string _root;
		private readonly ConnectionProvider _provider;
		private readonly DbFolderService _dbFolder;
		private readonly DbFolderRuleService _dbRule;

		public ViewFolderRemoveTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbFolder = new DbFolderService(_provider);
			_dbRule = new DbFolderRuleService(_provider);
		}

		public void Dispose()
		{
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

		/// <summary>親システムフォルダ（受信トレイ）を1件挿入し ID を返す。</summary>
		private async Task<long> InsertInboxFolderAsync(OpenedConnection conn)
			=> await _dbFolder.InsertAsync(conn, new FolderDTO
			{
				AccountId = 1,
				ParentId = 0,
				FolderType = FolderTypeNames.Inbox,
				Name = "受信トレイ",
				SortOrder = 0,
				IsSystem = true,
				CreatedAtTick = 1,
			});

		/// <summary>ビューフォルダ（条件1件付き）を作成し ID を返す。</summary>
		private async Task<long> CreateViewAsync(OpenedConnection conn, long parentId, string name)
		{
			var folder = new FolderDTO
			{
				AccountId = 1,
				ParentId = parentId,
				FolderType = FolderTypeNames.View,
				Name = name,
				SortOrder = 0,
				IsSystem = false,
				CreatedAtTick = 1,
			};
			var rules = new List<FolderRuleDTO>
			{
				new FolderRuleDTO { Field = "is_read", Operator = RuleOperatorNames.Equal, Value = "false", SortOrder = 0 },
			};
			var cmd = new CreateViewFolderCommand(folder, rules, _dbFolder, _dbRule);
			await cmd.ExecuteAsync(conn, default);
			return await cmd.Completion;
		}

		private async Task<bool> RemoveAsync(OpenedConnection conn, long folderId)
		{
			var cmd = new DeleteViewFolderCommand(folderId, _dbFolder, _dbRule);
			await cmd.ExecuteAsync(conn, default);
			return await cmd.Completion;
		}

		// ───────── 正常系: 本体＋条件の削除 ─────────

		[Fact]
		public async Task DeleteViewFolder_RemovesFolderAndRules()
		{
			using var conn = Open();
			var inboxId = await InsertInboxFolderAsync(conn);
			var viewId = await CreateViewAsync(conn, inboxId, "未読");
			Scalar(conn, @"SELECT COUNT(*) FROM ""folder_rules"" WHERE ""folder_id""=" + viewId).Should().Be(1);

			(await RemoveAsync(conn, viewId)).Should().BeTrue();

			Scalar(conn, @"SELECT COUNT(*) FROM ""folders"" WHERE ""ID""=" + viewId).Should().Be(0);
			Scalar(conn, @"SELECT COUNT(*) FROM ""folder_rules"" WHERE ""folder_id""=" + viewId).Should().Be(0);
			// 親システムフォルダは残る
			Scalar(conn, @"SELECT COUNT(*) FROM ""folders"" WHERE ""ID""=" + inboxId).Should().Be(1);
		}

		// ───────── 子を持つビューは削除拒否 ─────────

		[Fact]
		public async Task DeleteViewFolder_WithChild_Throws_AndKeepsAll()
		{
			using var conn = Open();
			var inboxId = await InsertInboxFolderAsync(conn);
			var parentView = await CreateViewAsync(conn, inboxId, "親ビュー");
			var childView = await CreateViewAsync(conn, parentView, "子ビュー");

			Func<Task> act = () => RemoveAsync(conn, parentView);
			await act.Should().ThrowAsync<InvalidOperationException>();

			Scalar(conn, @"SELECT COUNT(*) FROM ""folders"" WHERE ""ID"" IN (" + parentView + "," + childView + ")").Should().Be(2);
			Scalar(conn, @"SELECT COUNT(*) FROM ""folder_rules"" WHERE ""folder_id""=" + parentView).Should().Be(1);

			// 子 → 親の順なら削除できる
			(await RemoveAsync(conn, childView)).Should().BeTrue();
			(await RemoveAsync(conn, parentView)).Should().BeTrue();
		}

		// ───────── システムフォルダ・存在しない ID の保護 ─────────

		[Fact]
		public async Task DeleteViewFolder_SystemFolder_ReturnsFalse_AndKeepsRow()
		{
			using var conn = Open();
			var inboxId = await InsertInboxFolderAsync(conn);

			(await RemoveAsync(conn, inboxId)).Should().BeFalse("システムフォルダは削除対象外");
			Scalar(conn, @"SELECT COUNT(*) FROM ""folders"" WHERE ""ID""=" + inboxId).Should().Be(1);
		}

		[Fact]
		public async Task DeleteViewFolder_UnknownId_ReturnsFalse()
		{
			using var conn = Open();
			(await RemoveAsync(conn, 9999)).Should().BeFalse();
		}

		// ───────── サービス単体: 子判定 ─────────

		[Fact]
		public async Task HasChildren_ReflectsChildExistence()
		{
			using var conn = Open();
			var inboxId = await InsertInboxFolderAsync(conn);
			(await _dbFolder.HasChildrenAsync(conn, inboxId)).Should().BeFalse();

			var viewId = await CreateViewAsync(conn, inboxId, "未読");
			(await _dbFolder.HasChildrenAsync(conn, inboxId)).Should().BeTrue();
			(await _dbFolder.HasChildrenAsync(conn, viewId)).Should().BeFalse();
		}
	}
}
