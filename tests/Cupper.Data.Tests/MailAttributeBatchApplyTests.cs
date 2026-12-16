using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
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
	/// 拡張属性の定義編集をまとめて1トランザクションで適用する経路（<see cref="ApplyMailAttributeBatchCommand"/>）の検証。
	///
	/// 主眼は<b>ロールバック</b>である。削除・更新・追加を1件ずつ流すと 1件＝1トランザクションになり、
	/// 途中で削除が拒否されても手前の削除は確定してしまう。定義削除は付与値を道連れにするため、
	/// その部分適用は復元できないデータ損失を含む。
	/// 完全オフラインで確認する。
	/// </summary>
	public sealed class MailAttributeBatchApplyTests : IDisposable
	{
		private readonly string _root;
		private readonly ConnectionProvider _provider;
		private readonly DbFolderService _dbFolder;
		private readonly DbFolderRuleService _dbRule;
		private readonly DbMailAttributeService _dbAttr;

		public MailAttributeBatchApplyTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbFolder = new DbFolderService(_provider);
			_dbRule = new DbFolderRuleService(_provider);
			_dbAttr = new DbMailAttributeService(_provider);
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

		private static string Text(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return Convert.ToString(cmd.ExecuteScalar()) ?? string.Empty;
		}

		private static void Exec(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		private static MailAttributeDTO Dto(string name, long id = 0) => new()
		{
			ID = id,
			Name = name,
			Type = AttributeTypeNames.Text,
			Options = string.Empty,
			SortOrder = 0,
			CreatedAtTick = 1,
		};

		private Task<long> InsertAttributeAsync(OpenedConnection conn, string name)
			=> _dbAttr.InsertAsync(conn, Dto(name));

		private Task<long> InsertInboxFolderAsync(OpenedConnection conn)
			=> _dbFolder.InsertAsync(conn, new FolderDTO
			{
				AccountId = 1,
				ParentId = 0,
				FolderType = FolderTypeNames.Inbox,
				Name = "受信トレイ",
				SortOrder = 0,
				IsSystem = true,
				CreatedAtTick = 1,
			});

		/// <summary>指定属性を等値条件に持つビューフォルダを作成する。</summary>
		private async Task CreateViewReferencingAttrAsync(OpenedConnection conn, long parentId, string name, long attributeId)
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
				new FolderRuleDTO
				{
					Field = RuleFieldNames.ForAttribute(attributeId),
					Operator = RuleOperatorNames.Equal,
					Value = "x",
					SortOrder = 0,
				},
			};
			var cmd = new CreateViewFolderCommand(folder, rules, _dbFolder, _dbRule);
			await cmd.ExecuteAsync(conn, default);
			await cmd.Completion;
		}

		private async Task<MailAttributeBatchResult> ApplyAsync(OpenedConnection conn, MailAttributeBatch batch)
		{
			var cmd = new ApplyMailAttributeBatchCommand(batch, _dbAttr);
			await cmd.ExecuteAsync(conn, default);
			return await cmd.Completion;
		}

		[Fact]
		public async Task Apply_WithDeleteUpdateAndInsert_AppliesAllThree()
		{
			using var conn = Open();
			var toDelete = await InsertAttributeAsync(conn, "削除対象");
			var toUpdate = await InsertAttributeAsync(conn, "更新前");

			var batch = new MailAttributeBatch(
				new[] { toDelete },
				new[] { Dto("更新後", toUpdate) },
				new[] { Dto("追加1"), Dto("追加2") });

			var result = await ApplyAsync(conn, batch);

			result.Applied.Should().BeTrue();
			result.RejectedDeleteIds.Should().BeEmpty();
			result.Message.Should().BeNull();

			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""ID""={toDelete}")
				.Should().Be(0, "削除が反映されていなければならない");
			Text(conn, $@"SELECT ""name"" FROM ""mail_attributes"" WHERE ""ID""={toUpdate}")
				.Should().Be("更新後", "更新が反映されていなければならない");
			result.InsertedIds.Should().HaveCount(2);
			Text(conn, $@"SELECT ""name"" FROM ""mail_attributes"" WHERE ""ID""={result.InsertedIds[0]}")
				.Should().Be("追加1", "InsertedIds は Inserts と同じ並びで返す（Pro が画面の行と対応付ける）");
			Text(conn, $@"SELECT ""name"" FROM ""mail_attributes"" WHERE ""ID""={result.InsertedIds[1]}")
				.Should().Be("追加2");
		}

		[Fact]
		public async Task Apply_WhenOneDeleteIsRejected_RollsBackTheWholeBatch()
		{
			// 本 CR の主眼。拒否された削除の手前・後ろにある編集も含めて、DB が一切変わっていないこと。
			using var conn = Open();
			var referenced = await InsertAttributeAsync(conn, "参照されている属性");
			var deletableBefore = await InsertAttributeAsync(conn, "先に消える予定の属性");
			var toUpdate = await InsertAttributeAsync(conn, "更新前");
			var inboxId = await InsertInboxFolderAsync(conn);
			await CreateViewReferencingAttrAsync(conn, inboxId, "重要のみ", referenced);
			Exec(conn, $@"INSERT INTO ""mail_attribute_values"" (""mail_id"",""attribute_id"",""value"") VALUES (1,{deletableBefore},'x');");

			var batch = new MailAttributeBatch(
				new[] { deletableBefore, referenced },
				new[] { Dto("更新後", toUpdate) },
				new[] { Dto("追加される予定の属性") });

			var result = await ApplyAsync(conn, batch);

			result.Applied.Should().BeFalse();
			result.RejectedByReference.Should().BeTrue();
			result.RejectedDeleteIds.Should().Equal(referenced);
			result.InsertedIds.Should().BeEmpty();
			result.Message.Should().Contain("重要のみ", "どのビューを直せばよいか利用者が分かる必要がある");

			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""ID""={deletableBefore}")
				.Should().Be(1, "拒否より前に並んだ削除も確定してはならない");
			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attribute_values"" WHERE ""attribute_id""={deletableBefore}")
				.Should().Be(1, "道連れの付与値も失われてはならない（復元できないため）");
			Text(conn, $@"SELECT ""name"" FROM ""mail_attributes"" WHERE ""ID""={toUpdate}")
				.Should().Be("更新前", "同じバッチの更新も反映されてはならない");
			Scalar(conn, @"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""name""='追加される予定の属性'")
				.Should().Be(0, "同じバッチの追加も反映されてはならない");
		}

		[Fact]
		public async Task Apply_WhenMultipleDeletesAreRejected_ReportsAllOfThemAtOnce()
		{
			// 1件ずつ試し直させないため、拒否は全件まとめて返す。
			using var conn = Open();
			var first = await InsertAttributeAsync(conn, "属性A");
			var second = await InsertAttributeAsync(conn, "属性B");
			var inboxId = await InsertInboxFolderAsync(conn);
			await CreateViewReferencingAttrAsync(conn, inboxId, "ビューA", first);
			await CreateViewReferencingAttrAsync(conn, inboxId, "ビューB", second);

			var result = await ApplyAsync(conn, new MailAttributeBatch(
				new[] { first, second }, Array.Empty<MailAttributeDTO>(), Array.Empty<MailAttributeDTO>()));

			result.Applied.Should().BeFalse();
			result.RejectedDeleteIds.Should().Equal(first, second);
			result.Message.Should().Contain("ビューA").And.Contain("ビューB");
		}

		[Fact]
		public async Task Apply_WhenSingleDeleteIsRejected_UsesTheSameMessageAsTheSingleDeletePath()
		{
			// 1件だけ拒否されたときは、1件削除の経路（TryDeleteMailAttributeAsync）と文言をそろえる。
			using var conn = Open();
			var attrId = await InsertAttributeAsync(conn, "重要度");
			var inboxId = await InsertInboxFolderAsync(conn);
			await CreateViewReferencingAttrAsync(conn, inboxId, "重要のみ", attrId);

			var result = await ApplyAsync(conn, new MailAttributeBatch(
				new[] { attrId }, Array.Empty<MailAttributeDTO>(), Array.Empty<MailAttributeDTO>()));

			var names = await _dbAttr.GetReferencingViewNamesAsync(conn, attrId);
			result.Message.Should().Be(MailAttributeDeleteResult.BuildRejectionMessage(names));
		}

		[Fact]
		public async Task Apply_EmptyBatch_SucceedsAndChangesNothing()
		{
			using var conn = Open();
			await InsertAttributeAsync(conn, "既存");
			var before = Scalar(conn, @"SELECT COUNT(*) FROM ""mail_attributes""");

			var result = await ApplyAsync(conn, MailAttributeBatch.Empty);

			result.Applied.Should().BeTrue();
			result.InsertedIds.Should().BeEmpty();
			result.RejectedDeleteIds.Should().BeEmpty();
			Scalar(conn, @"SELECT COUNT(*) FROM ""mail_attributes""").Should().Be(before);
		}

		[Fact]
		public async Task Apply_Delete_AlsoRemovesAttributeValuesInsideTheTransaction()
		{
			// 既存 DeleteAsync の道連れ削除が、まとめ反映のトランザクション内でも保たれること。
			using var conn = Open();
			var target = await InsertAttributeAsync(conn, "削除対象");
			var other = await InsertAttributeAsync(conn, "残る属性");
			Exec(conn, $@"INSERT INTO ""mail_attribute_values"" (""mail_id"",""attribute_id"",""value"") VALUES (1,{target},'x');");
			Exec(conn, $@"INSERT INTO ""mail_attribute_values"" (""mail_id"",""attribute_id"",""value"") VALUES (2,{target},'y');");
			Exec(conn, $@"INSERT INTO ""mail_attribute_values"" (""mail_id"",""attribute_id"",""value"") VALUES (1,{other},'z');");

			var result = await ApplyAsync(conn, new MailAttributeBatch(
				new[] { target }, Array.Empty<MailAttributeDTO>(), Array.Empty<MailAttributeDTO>()));

			result.Applied.Should().BeTrue();
			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attribute_values"" WHERE ""attribute_id""={target}")
				.Should().Be(0, "定義を消したら付与値も消える（孤児 EAV を残さない）");
			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attribute_values"" WHERE ""attribute_id""={other}")
				.Should().Be(1, "他の属性の付与値は影響を受けない");
		}

		[Fact]
		public async Task Apply_DeleteThenInsertSameName_IsAppliedInDeleteFirstOrder()
		{
			// 「消してから同名で作り直す」編集が1回の OK で成立すること（適用順が 削除 → 更新 → 追加 であること）。
			using var conn = Open();
			var old = await InsertAttributeAsync(conn, "得意先");

			var result = await ApplyAsync(conn, new MailAttributeBatch(
				new[] { old }, Array.Empty<MailAttributeDTO>(), new[] { Dto("得意先") }));

			result.Applied.Should().BeTrue();
			Scalar(conn, @"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""name""='得意先'").Should().Be(1);
			result.InsertedIds.Should().HaveCount(1);
			result.InsertedIds[0].Should().NotBe(old, "作り直しなので別 ID になる");
		}

		/// <summary>
		/// 書き込み途中で例外が出た場合に <c>catch { trans.Rollback(); throw; }</c> が効くこと。
		///
		/// 既存のロールバック検証は「参照による拒否」経路だけで、あちらは書き込みを 1 件も始めない。
		/// こちらは削除と更新を実行した<b>後</b>に追加で失敗させるため、道連れ削除された付与値が
		/// 確定していないことまで確認できる。部分適用の排除がこのコマンドの主眼であり、
		/// 復元できないのは削除された付与値なので、この経路の証跡が要る。
		/// </summary>
		[Fact]
		public async Task Apply_WhenInsertFailsAfterDeletes_RollsBackTheWholeBatch()
		{
			using var conn = Open();
			var toDelete = await InsertAttributeAsync(conn, "削除対象");
			var toUpdate = await InsertAttributeAsync(conn, "更新前");
			Exec(conn, $@"INSERT INTO ""mail_attribute_values"" (""mail_id"",""attribute_id"",""value"") VALUES (1,{toDelete},'x');");
			Exec(conn, $@"INSERT INTO ""mail_attribute_values"" (""mail_id"",""attribute_id"",""value"") VALUES (2,{toDelete},'y');");

			var failing = new FailingInsertAttributeService(_dbAttr);
			var batch = new MailAttributeBatch(
				new[] { toDelete },
				new[] { Dto("更新後", toUpdate) },
				new[] { Dto("追加1") });

			Func<Task> act = async () =>
			{
				var cmd = new ApplyMailAttributeBatchCommand(batch, failing);
				await cmd.ExecuteAsync(conn, default);
				await cmd.Completion;
			};

			(await act.Should().ThrowAsync<InvalidOperationException>())
				.WithMessage("*追加で失敗*", "呼び出し元へ握りつぶさず伝播しなければならない");

			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""ID""={toDelete}")
				.Should().Be(1, "追加で失敗したなら手前の削除も確定してはならない");
			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attribute_values"" WHERE ""attribute_id""={toDelete}")
				.Should().Be(2, "道連れ削除された付与値も戻っていなければならない（復元できないため）");
			Text(conn, $@"SELECT ""name"" FROM ""mail_attributes"" WHERE ""ID""={toUpdate}")
				.Should().Be("更新前", "手前の更新も確定してはならない");
			Scalar(conn, @"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""name""='追加1'")
				.Should().Be(0, "失敗した追加が残っていてはならない");
		}

		/// <summary>
		/// 追加だけを失敗させる <see cref="IDbMailAttributeService"/>。ほかは本物へ委譲する。
		/// 削除・更新を実際に DB へ書いたうえで失敗させたいため、モックではなく委譲にしている。
		/// </summary>
		private sealed class FailingInsertAttributeService : IDbMailAttributeService
		{
			private readonly IDbMailAttributeService _inner;

			public FailingInsertAttributeService(IDbMailAttributeService inner) => _inner = inner;

			public Task<long> InsertAsync(OpenedConnection conn, MailAttributeDTO dto, CancellationToken cancellationToken = default)
				=> throw new InvalidOperationException("追加で失敗させる（テスト用）");

			public Task<List<MailAttributeDTO>> GetAllAsync(OpenedConnection conn, CancellationToken cancellationToken = default)
				=> _inner.GetAllAsync(conn, cancellationToken);

			public Task<bool> UpdateAsync(OpenedConnection conn, MailAttributeDTO dto, CancellationToken cancellationToken = default)
				=> _inner.UpdateAsync(conn, dto, cancellationToken);

			public Task<bool> DeleteAsync(OpenedConnection conn, long attributeId, CancellationToken cancellationToken = default)
				=> _inner.DeleteAsync(conn, attributeId, cancellationToken);

			public Task<Dictionary<long, string>> GetTypeMapAsync(OpenedConnection conn, CancellationToken cancellationToken = default)
				=> _inner.GetTypeMapAsync(conn, cancellationToken);

			public Task<List<MailAttributeValueDTO>> GetValuesByMailAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default)
				=> _inner.GetValuesByMailAsync(conn, mailId, cancellationToken);

			public Task SetValueAsync(OpenedConnection conn, long mailId, long attributeId, string value, CancellationToken cancellationToken = default)
				=> _inner.SetValueAsync(conn, mailId, attributeId, value, cancellationToken);

			public Task<List<string>> GetReferencingViewNamesAsync(OpenedConnection conn, long attributeId, CancellationToken cancellationToken = default)
				=> _inner.GetReferencingViewNamesAsync(conn, attributeId, cancellationToken);

			public Task DeleteByMailAsync(OpenedConnection conn, long mailId, CancellationToken cancellationToken = default)
				=> _inner.DeleteByMailAsync(conn, mailId, cancellationToken);
		}

		[Fact]
		public void BatchResult_RejectedByReference_IsFalseForSuccess()
		{
			var success = MailAttributeBatchResult.Success(new long[] { 1, 2 });

			success.Applied.Should().BeTrue();
			success.RejectedByReference.Should().BeFalse();
			success.Message.Should().BeNull();
			success.InsertedIds.Should().Equal(1L, 2L);
		}

		[Fact]
		public void Batch_Empty_IsEmpty()
		{
			MailAttributeBatch.Empty.IsEmpty.Should().BeTrue();
			new MailAttributeBatch(new long[] { 1 }, Array.Empty<MailAttributeDTO>(), Array.Empty<MailAttributeDTO>())
				.IsEmpty.Should().BeFalse();
		}
	}
}
