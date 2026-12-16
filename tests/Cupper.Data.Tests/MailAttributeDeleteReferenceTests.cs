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
	/// 拡張属性の削除における参照整合性の検証。
	/// ビューの条件（folder_rules.field = 'attr:&lt;id&gt;'）から参照されている属性は削除できない。
	/// 削除を許すと、is_empty 条件のビューは全メールに一致（全件表示に化ける）、
	/// 等値条件のビューは無言で 0 件になり、ユーザーには原因が見えないため。
	/// 完全オフラインで確認する。
	/// </summary>
	public sealed class MailAttributeDeleteReferenceTests : IDisposable
	{
		private readonly string _root;
		private readonly ConnectionProvider _provider;
		private readonly DbFolderService _dbFolder;
		private readonly DbFolderRuleService _dbRule;
		private readonly DbMailAttributeService _dbAttr;

		public MailAttributeDeleteReferenceTests()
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

		private static void Exec(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			cmd.ExecuteNonQuery();
		}

		private Task<long> InsertAttributeAsync(OpenedConnection conn, string name)
			=> _dbAttr.InsertAsync(conn, new MailAttributeDTO
			{
				Name = name,
				Type = AttributeTypeNames.Text,
				Options = string.Empty,
				SortOrder = 0,
				CreatedAtTick = 1,
			});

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

		/// <summary>指定属性を条件に持つビューフォルダを作成し ID を返す。</summary>
		private async Task<long> CreateViewReferencingAttrAsync(OpenedConnection conn, long parentId, string name, long attributeId, string op)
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
					Operator = op,
					Value = op == RuleOperatorNames.IsEmpty ? string.Empty : "x",
					SortOrder = 0,
				},
			};
			var cmd = new CreateViewFolderCommand(folder, rules, _dbFolder, _dbRule);
			await cmd.ExecuteAsync(conn, default);
			return await cmd.Completion;
		}

		[Fact]
		public async Task Delete_WhenReferencedByView_IsRejectedAndNothingIsLost()
		{
			using var conn = Open();
			var attrId = await InsertAttributeAsync(conn, "重要度");
			var inboxId = await InsertInboxFolderAsync(conn);
			await CreateViewReferencingAttrAsync(conn, inboxId, "重要のみ", attrId, RuleOperatorNames.Equal);
			Exec(conn, $@"INSERT INTO ""mail_attribute_values"" (""mail_id"",""attribute_id"",""value"") VALUES (1,{attrId},'x');");

			var act = async () => await _dbAttr.DeleteAsync(conn, attrId);

			await act.Should().ThrowAsync<InvalidOperationException>();
			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""ID""={attrId}")
				.Should().Be(1, "拒否された削除で定義が消えてはならない");
			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attribute_values"" WHERE ""attribute_id""={attrId}")
				.Should().Be(1, "拒否された削除で付与値が消えてはならない");
			Scalar(conn, $@"SELECT COUNT(*) FROM ""folder_rules"" WHERE ""field""='attr:{attrId}'")
				.Should().Be(1, "拒否された削除でビューの条件が消えてはならない");
		}

		[Fact]
		public async Task Delete_WhenReferencedByIsEmptyRule_IsAlsoRejected()
		{
			// is_empty 条件は削除後に「全メールに一致」へ化けるため、等値条件と同様に拒否する。
			using var conn = Open();
			var attrId = await InsertAttributeAsync(conn, "分類");
			var inboxId = await InsertInboxFolderAsync(conn);
			await CreateViewReferencingAttrAsync(conn, inboxId, "未分類", attrId, RuleOperatorNames.IsEmpty);

			var act = async () => await _dbAttr.DeleteAsync(conn, attrId);

			await act.Should().ThrowAsync<InvalidOperationException>();
		}

		[Fact]
		public async Task Delete_ErrorMessage_ContainsReferencingViewNames()
		{
			using var conn = Open();
			var attrId = await InsertAttributeAsync(conn, "重要度");
			var inboxId = await InsertInboxFolderAsync(conn);
			await CreateViewReferencingAttrAsync(conn, inboxId, "重要のみ", attrId, RuleOperatorNames.Equal);
			await CreateViewReferencingAttrAsync(conn, inboxId, "重要以外", attrId, RuleOperatorNames.NotEqual);

			var act = async () => await _dbAttr.DeleteAsync(conn, attrId);

			(await act.Should().ThrowAsync<InvalidOperationException>())
				.Which.Message.Should().Contain("重要のみ").And.Contain("重要以外",
					"どのビューを直せばよいか利用者が分かる必要がある");
		}

		[Fact]
		public async Task Delete_WhenNotReferenced_RemovesDefinitionAndValues()
		{
			using var conn = Open();
			var target = await InsertAttributeAsync(conn, "削除対象");
			var other = await InsertAttributeAsync(conn, "残る属性");
			Exec(conn, $@"INSERT INTO ""mail_attribute_values"" (""mail_id"",""attribute_id"",""value"") VALUES (1,{target},'x');");
			Exec(conn, $@"INSERT INTO ""mail_attribute_values"" (""mail_id"",""attribute_id"",""value"") VALUES (1,{other},'y');");

			(await _dbAttr.DeleteAsync(conn, target)).Should().BeTrue();

			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""ID""={target}").Should().Be(0);
			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attribute_values"" WHERE ""attribute_id""={target}").Should().Be(0);
			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""ID""={other}")
				.Should().Be(1, "他の属性は影響を受けない");
			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attribute_values"" WHERE ""attribute_id""={other}")
				.Should().Be(1, "他の属性の付与値は影響を受けない");
		}

		[Fact]
		public async Task Delete_AfterReferencingViewIsRemoved_Succeeds()
		{
			using var conn = Open();
			var attrId = await InsertAttributeAsync(conn, "重要度");
			var inboxId = await InsertInboxFolderAsync(conn);
			var viewId = await CreateViewReferencingAttrAsync(conn, inboxId, "重要のみ", attrId, RuleOperatorNames.Equal);

			var remove = new DeleteViewFolderCommand(viewId, _dbFolder, _dbRule);
			await remove.ExecuteAsync(conn, default);
			(await remove.Completion).Should().BeTrue();

			(await _dbAttr.DeleteAsync(conn, attrId))
				.Should().BeTrue("参照が無くなれば削除できる");
		}

		[Fact]
		public async Task Delete_WhenReferencedByPaddedAttrField_IsAlsoRejected()
		{
			// RuleFieldNames.TryParseAttribute は NumberStyles.Integer で解析するため
			// attr:01 / attr:+1 / attr: 1 も同じ属性として評価される。
			// 参照チェックが完全一致だと、これらの表記が残っているのにすり抜けて削除できてしまう。
			using var conn = Open();
			var attrId = await InsertAttributeAsync(conn, "重要度");
			var inboxId = await InsertInboxFolderAsync(conn);
			var viewId = await CreateViewReferencingAttrAsync(conn, inboxId, "表記ゆれ", attrId, RuleOperatorNames.Equal);
			// 保存済みの field を表記ゆれへ書き換える（正規化を入れる前の DB に残り得る形。
			// 現在は DSL・JSON いずれの経路も FolderRuleParser.NormalizeField を通す）。
			Exec(conn, $@"UPDATE ""folder_rules"" SET ""field""='attr:0{attrId}' WHERE ""folder_id""={viewId};");

			var act = async () => await _dbAttr.DeleteAsync(conn, attrId);

			await act.Should().ThrowAsync<InvalidOperationException>();
			Scalar(conn, $@"SELECT COUNT(*) FROM ""mail_attributes"" WHERE ""ID""={attrId}")
				.Should().Be(1, "表記ゆれの参照でも保護されなければならない");
		}

		[Fact]
		public async Task Delete_WhenOtherAttributeIsReferenced_IsNotBlocked()
		{
			// 接頭辞で候補を絞る実装のため、別属性への参照で誤って拒否しないことを固定する。
			using var conn = Open();
			var referenced = await InsertAttributeAsync(conn, "参照される属性");
			var target = await InsertAttributeAsync(conn, "削除対象");
			var inboxId = await InsertInboxFolderAsync(conn);
			await CreateViewReferencingAttrAsync(conn, inboxId, "参照ビュー", referenced, RuleOperatorNames.Equal);

			(await _dbAttr.DeleteAsync(conn, target))
				.Should().BeTrue("別属性への参照は削除を妨げない");
		}

		[Fact]
		public async Task Delete_UnknownAttribute_ReturnsFalse()
		{
			using var conn = Open();

			(await _dbAttr.DeleteAsync(conn, 9999)).Should().BeFalse("存在しない属性の削除は失敗を返す");
		}

		// ───────── 事前チェック（想定内の拒否を例外にしない経路） ─────────

		[Fact]
		public async Task GetReferencingViewNames_ListsEveryReferencingView()
		{
			using var conn = Open();
			var attrId = await InsertAttributeAsync(conn, "重要度");
			var inboxId = await InsertInboxFolderAsync(conn);
			await CreateViewReferencingAttrAsync(conn, inboxId, "重要のみ", attrId, RuleOperatorNames.Equal);
			await CreateViewReferencingAttrAsync(conn, inboxId, "重要以外", attrId, RuleOperatorNames.NotEqual);

			var names = await _dbAttr.GetReferencingViewNamesAsync(conn, attrId);

			names.Should().BeEquivalentTo(new[] { "重要のみ", "重要以外" },
				"writer へ投入する前に、この読み取りだけで拒否を判定できる必要がある");
		}

		[Fact]
		public async Task GetReferencingViewNames_IsEmptyWhenNotReferenced()
		{
			using var conn = Open();
			var attrId = await InsertAttributeAsync(conn, "未参照");

			(await _dbAttr.GetReferencingViewNamesAsync(conn, attrId)).Should().BeEmpty();
		}

		[Fact]
		public async Task PreCheckRejection_UsesTheSameMessageAsTheDefenseInDepthException()
		{
			using var conn = Open();
			var attrId = await InsertAttributeAsync(conn, "重要度");
			var inboxId = await InsertInboxFolderAsync(conn);
			await CreateViewReferencingAttrAsync(conn, inboxId, "重要のみ", attrId, RuleOperatorNames.Equal);

			var names = await _dbAttr.GetReferencingViewNamesAsync(conn, attrId);
			var rejected = MailAttributeDeleteResult.Rejected(names);

			var act = async () => await _dbAttr.DeleteAsync(conn, attrId);
			var thrown = (await act.Should().ThrowAsync<InvalidOperationException>()).Which;

			rejected.Deleted.Should().BeFalse();
			rejected.RejectedByReference.Should().BeTrue();
			rejected.Message.Should().Be(thrown.Message,
				"事前チェック経路と多層防御の例外経路で、利用者が見る文言がずれてはならない");
		}

		[Fact]
		public void DeleteResult_SuccessAndNotDeleted_CarryNoReferences()
		{
			MailAttributeDeleteResult.Success().Deleted.Should().BeTrue();
			MailAttributeDeleteResult.Success().RejectedByReference.Should().BeFalse();

			var notDeleted = MailAttributeDeleteResult.NotDeleted(7);
			notDeleted.Deleted.Should().BeFalse();
			notDeleted.RejectedByReference.Should().BeFalse("参照以外の理由で削除に至らなかった場合と区別できる必要がある");
			notDeleted.Message.Should().Contain("7");
		}
	}
}
