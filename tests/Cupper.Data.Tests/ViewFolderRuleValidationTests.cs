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
	/// ビュー条件の保存時正規化と、保存前検証の配線を検証する。
	///
	/// 対象は `.local\TODO.md`「基盤・整理」の2件（いずれも `06a64da` レビュー指摘）。
	/// ・継承条件と自身条件の境目が AND に強制されていない（先頭ルールの conj=OR が
	/// 　`(祖先) OR (自身)` を生む。COMMANDS.md の「祖先条件を AND 合成」に反する）
	/// ・CLI（`view create` / `view edit`）から条件検証が呼ばれていない
	///
	/// すべて一時DB上で完結し、ネットワークには出ない。
	/// </summary>
	public sealed class ViewFolderRuleValidationTests : IDisposable
	{
		private readonly string _root;
		private readonly DbFolderService _dbFolder;
		private readonly DbFolderRuleService _dbRule;
		private readonly DbMailAttributeService _dbAttr;

		public ViewFolderRuleValidationTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbFolder = new DbFolderService(provider);
			_dbRule = new DbFolderRuleService(provider);
			_dbAttr = new DbMailAttributeService(provider);
		}

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static FolderRuleDTO Rule(string field, string op, string value, string conj = RuleConjNames.And)
			=> new FolderRuleDTO { Field = field, Operator = op, Value = value, Conj = conj };

		private async Task<long> InsertFolderAsync(OpenedConnection conn, long parentId, string folderType, bool isSystem)
			=> await _dbFolder.InsertAsync(conn, new FolderDTO
			{
				AccountId     = 1,
				ParentId      = parentId,
				FolderType    = folderType,
				Name          = folderType + parentId,
				SortOrder     = 0,
				IsSystem      = isSystem,
				CreatedAtTick = 1,
			});

		/// <summary>正規化を通さずに folder_rules へ直接1行入れる（正規化前に保存された既存 DB の再現用）。</summary>
		private static void InsertRawRule(OpenedConnection conn, long folderId, string field, string op, string value, string conj, int sortOrder)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"
INSERT INTO ""folder_rules"" (""folder_id"", ""field"", ""operator"", ""value"", ""conj"", ""sort_order"")
VALUES (@f, @fi, @o, @v, @c, @s);";
			void P(string n, object v) { var p = cmd.CreateParameter(); p.ParameterName = n; p.Value = v; cmd.Parameters.Add(p); }
			P("@f", folderId); P("@fi", field); P("@o", op); P("@v", value); P("@c", conj); P("@s", sortOrder);
			cmd.ExecuteNonQuery();
		}

		/// <summary>
		/// CLI（`view create` / `view edit`）が <see cref="CupperFacade"/> 経由で呼ぶ実装本体。
		/// ファサードは接続を開いてこれへ委譲するだけなので、テストは接続を渡してここを直接叩く
		/// （<c>MailDbConnection.OpenConnection</c> は静的 Lazy でプロセス最初のルートに固定されるため、
		/// 　テストごとに一時ルートを差し替える本テストからは使えない）。
		/// </summary>
		private ViewFolderRuleService NewRuleService() => new ViewFolderRuleService(_dbFolder, _dbRule, _dbAttr);

		// ───────── 保存時の正規化 ─────────

		[Fact]
		public async Task ReplaceForFolder_ForcesLeadingConjToAnd()
		{
			using var conn = Open();
			var viewId = await InsertFolderAsync(conn, 0, FolderTypeNames.View, isSystem: false);

			await _dbRule.ReplaceForFolderAsync(conn, viewId, new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "A", RuleConjNames.Or),
			});

			var saved = await _dbRule.GetByFolderAsync(conn, viewId);
			saved.Should().HaveCount(1);
			saved[0].Conj.Should().Be(RuleConjNames.And,
				"先頭ルールの conj は祖先条件との結合に使われるため、OR を保存させてはならない");
		}

		[Fact]
		public async Task ReplaceForFolder_KeepsOrOnFollowingRules()
		{
			using var conn = Open();
			var viewId = await InsertFolderAsync(conn, 0, FolderTypeNames.View, isSystem: false);

			await _dbRule.ReplaceForFolderAsync(conn, viewId, new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "A", RuleConjNames.Or),
				Rule(RuleFieldNames.From, RuleOperatorNames.Contains, "@example.com", RuleConjNames.Or),
				Rule(RuleFieldNames.To, RuleOperatorNames.Contains, "@example.jp", RuleConjNames.And),
			});

			var saved = await _dbRule.GetByFolderAsync(conn, viewId);
			saved.Should().HaveCount(3);
			saved[0].Conj.Should().Be(RuleConjNames.And);
			saved[1].Conj.Should().Be(RuleConjNames.Or, "2件目以降の OR はユーザーの指定どおり保持する");
			saved[2].Conj.Should().Be(RuleConjNames.And);
			saved[0].SortOrder.Should().Be(0);
			saved[2].SortOrder.Should().Be(2);
		}

		[Fact]
		public async Task CreateViewFolder_ForcesLeadingConjToAnd()
		{
			using var conn = Open();
			var inboxId = await InsertFolderAsync(conn, 0, FolderTypeNames.Inbox, isSystem: true);

			var folder = new FolderDTO
			{
				AccountId = 1, ParentId = inboxId, FolderType = FolderTypeNames.View,
				Name = "未読", SortOrder = 0, IsSystem = false, CreatedAtTick = 1,
			};
			var cmd = new CreateViewFolderCommand(folder, new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.IsRead, RuleOperatorNames.Equal, "false", RuleConjNames.Or),
			}, _dbFolder, _dbRule);
			await cmd.ExecuteAsync(conn, default);
			var viewId = await cmd.Completion;

			var saved = await _dbRule.GetByFolderAsync(conn, viewId);
			saved[0].Conj.Should().Be(RuleConjNames.And, "作成経路も同じ保存関数を通るため同様に正規化される");
		}

		// ───────── 読み取り時の防御（既存 DB に残った conj='OR' の先頭行） ─────────

		[Fact]
		public void ConcatBlocks_ForcesAndAtEachBlockHeadAndKeepsOrInside()
		{
			var ancestor = new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "A") };
			var own = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.From, RuleOperatorNames.Contains, "x", RuleConjNames.Or),
				Rule(RuleFieldNames.To, RuleOperatorNames.Contains, "y", RuleConjNames.Or),
			};

			var merged = ViewFolderQueryBuilder.ConcatBlocks(new[] { ancestor, own });

			merged.Should().HaveCount(3);
			merged[1].Conj.Should().Be(RuleConjNames.And, "ブロック先頭は祖先条件と AND で結合する");
			merged[2].Conj.Should().Be(RuleConjNames.Or, "ブロック内の OR は保持する");
			own[0].Conj.Should().Be(RuleConjNames.Or, "入力側のインスタンスは書き換えない");
		}

		[Fact]
		public void Build_WithLegacyOrHeadRow_CombinesAncestorAndOwnWithAnd()
		{
			var ancestor = new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "A") };
			var own = new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "B", RuleConjNames.Or) };

			// 素朴に連結すると (祖先) OR (自身) になる＝これが修正前の挙動。
			var naive = new List<FolderRuleDTO>();
			naive.AddRange(ancestor);
			naive.AddRange(own);
			ViewFolderQueryBuilder.Build(naive).WhereSql.Should().Contain(" OR ");

			// ConcatBlocks を通すと AND で結合される。
			var fixedSql = ViewFolderQueryBuilder.Build(ViewFolderQueryBuilder.ConcatBlocks(new[] { ancestor, own })).WhereSql;
			fixedSql.Should().Contain(" AND ");
			fixedSql.Should().NotContain(" OR ");
		}

		[Fact]
		public async Task AncestorRules_WithLegacyOrHeadRow_AreCombinedWithAnd()
		{
			using var conn = Open();
			var inboxId = await InsertFolderAsync(conn, 0, FolderTypeNames.Inbox, isSystem: true);
			var parentViewId = await InsertFolderAsync(conn, inboxId, FolderTypeNames.View, isSystem: false);
			var childViewId = await InsertFolderAsync(conn, parentViewId, FolderTypeNames.View, isSystem: false);

			InsertRawRule(conn, parentViewId, RuleFieldNames.Subject, RuleOperatorNames.Equal, "A", RuleConjNames.And, 0);
			// 正規化前に保存された不正な先頭行（conj='OR'）を再現する。
			InsertRawRule(conn, childViewId, RuleFieldNames.Subject, RuleOperatorNames.Equal, "B", RuleConjNames.Or, 0);

			var byId = ViewFolderRuleService.BuildFolderMap(await _dbFolder.GetByAccountAsync(conn, 1));
			var rules = await NewRuleService().CollectAncestorRulesAsync(conn, byId, childViewId, includeSelf: true);

			rules.Should().HaveCount(2);
			rules[1].Conj.Should().Be(RuleConjNames.And, "既存 DB の不正な先頭行も読み取り時に AND へ落とす");
			ViewFolderQueryBuilder.Build(rules).WhereSql.Should().NotContain(" OR ");
		}

		// ───────── JSON 経路（--rule @file.json）の検証・正規化 ─────────

		[Theory]
		[InlineData("attr:01", "attr:1")]
		[InlineData("attr:2", "attr:2")]
		[InlineData("SUBJECT", "subject")]
		[InlineData(" is_read ", "is_read")]
		public void NormalizeField_CanonicalizesValidFields(string raw, string expected)
			=> FolderRuleParser.NormalizeField(raw).Should().Be(expected);

		[Theory]
		[InlineData("subj")]
		[InlineData("attr:")]
		[InlineData("attr:x")]
		[InlineData("")]
		public void NormalizeField_RejectsInvalidFields(string raw)
			=> FluentActions.Invoking(() => FolderRuleParser.NormalizeField(raw)).Should().Throw<FormatException>();

		[Theory]
		[InlineData("=", "=")]
		[InlineData("!=", "!=")]
		[InlineData(">=", ">=")]
		[InlineData("CONTAINS", "contains")]
		[InlineData(" Between ", "between")]
		public void NormalizeOperator_CanonicalizesValidOperators(string raw, string expected)
			=> FolderRuleParser.NormalizeOperator(raw).Should().Be(expected);

		[Theory]
		[InlineData("~=")]
		[InlineData("like")]
		[InlineData("")]
		public void NormalizeOperator_RejectsInvalidOperators(string raw)
			=> FluentActions.Invoking(() => FolderRuleParser.NormalizeOperator(raw)).Should().Throw<FormatException>();

		// ───────── 検証の合成（値未入力を矛盾より先に返す） ─────────

		private static readonly Dictionary<long, string> ValueTypes = new()
		{
			[1] = "int", [2] = "decimal", [3] = "bool", [4] = "date", [5] = "text", [6] = "enum",
		};

		private static ViewFolderValidator.RuleError? ValidateOne(string field, string op, string value)
			=> ViewFolderValidator.Validate(Array.Empty<FolderRuleDTO>(),
				new[] { new FolderRuleDTO { Field = field, Operator = op, Value = value } }, ValueTypes);

		[Theory]
		[InlineData("date", ">", "abc")]
		[InlineData("date", "=", "2026-02-30")]
		[InlineData("date", "between", "2026-01-01,abc")]
		[InlineData("date", "between", "2026-01-01,")]
		[InlineData("date", "between", "2026-01-01,2026-02-01,2026-03-01")]
		[InlineData("is_read", "=", "maybe")]
		[InlineData("is_starred", "!=", "2")]
		[InlineData("has_attachment", "=", "")]
		[InlineData("replied", "=", "はい")]
		[InlineData("attr:1", ">", "abc")]
		[InlineData("attr:2", "=", "NaN")]
		[InlineData("attr:1", "between", "1,2,3")]
		[InlineData("attr:3", "=", "maybe")]
		[InlineData("attr:4", "=", "2026/12/27")]
		[InlineData("attr:4", "between", "2026-01-01,abc")]
		public void Validate_WhenValueCannotBeRead_ReportsRule(string field, string op, string value)
		{
			var error = ValidateOne(field, op, value);

			error.Should().NotBeNull();
			error!.OwnIndex.Should().Be(0);
			error.Message.Should().Contain("読み取れません");
		}

		[Theory]
		[InlineData("date", ">", "2026-12-27")]
		[InlineData("date", "=", "2026/12/27")]
		[InlineData("date", ">=", "2026-12-27 10:30")]
		[InlineData("date", "between", "2026-01-01, 2026-12-31")]
		[InlineData("date", "between", "2026-01-01")]
		[InlineData("date", "is_empty", "")]
		[InlineData("is_read", "=", "false")]
		[InlineData("is_read", "=", "0")]
		[InlineData("is_starred", "=", "Yes")]
		[InlineData("attr:1", ">=", "-5")]
		[InlineData("attr:2", "between", "0.5,1.5")]
		[InlineData("attr:3", "=", "off")]
		[InlineData("attr:4", "between", "2026-01-01,2026-12-31")]
		[InlineData("attr:4", "starts_with", "2026-12")]
		[InlineData("attr:4", "is_empty", "")]
		[InlineData("attr:5", "=", "maybe")]
		[InlineData("attr:6", "=", "A")]
		[InlineData("subject", "=", "abc")]
		public void Validate_WhenValueCanBeRead_ReturnsNull(string field, string op, string value)
			=> ValidateOne(field, op, value).Should().BeNull();

		[Theory]
		[InlineData("is_read=false AND")]
		[InlineData("is_read=false or")]
		[InlineData("is_read=false AND subject is_empty OR ")]
		public void Parse_WhenEndsWithConjunction_IsRejected(string dsl)
			=> FluentActions.Invoking(() => FolderRuleParser.Parse(dsl)).Should().Throw<FormatException>().WithMessage("*後に条件が必要*");

		[Fact]
		public void Parse_WhenLastValueIsQuotedConjunction_IsAccepted()
			=> FolderRuleParser.Parse("subject = \"AND\"").Should().ContainSingle().Which.Value.Should().Be("AND");

		[Fact]
		public void Validate_ReportsMissingValueBeforeContradiction()
		{
			var inherited = new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "A") };
			var own = new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, string.Empty) };

			var error = ViewFolderValidator.Validate(inherited, own);

			error.Should().NotBeNull();
			error!.Message.Should().Contain("値が入力されていません");
		}

		[Fact]
		public void Validate_ReportsUnknownAttributeFirst()
		{
			var own = new List<FolderRuleDTO> { Rule("attr:999", RuleOperatorNames.Equal, string.Empty) };
			var knownTypes = new Dictionary<long, string> { [1] = AttributeTypeNames.Text };

			var error = ViewFolderValidator.Validate(new List<FolderRuleDTO>(), own, knownTypes);

			error.Should().NotBeNull();
			error!.Message.Should().Contain("存在しません", "値未入力より先に、参照先が無いことを伝える");
		}

		[Fact]
		public void DetectUnknownAttribute_IgnoresBuiltInFieldsAndKnownAttributes()
		{
			var rules = new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "A"),
				Rule("attr:1", RuleOperatorNames.Equal, "B"),
			};
			var knownTypes = new Dictionary<long, string> { [1] = AttributeTypeNames.Text };

			ViewFolderValidator.DetectUnknownAttribute(rules, knownTypes).Should().BeNull();
		}

		[Fact]
		public void DetectUnknownAttribute_SkipsCheckWhenTypeMapIsUnavailable()
			=> ViewFolderValidator.DetectUnknownAttribute(
				new List<FolderRuleDTO> { Rule("attr:999", RuleOperatorNames.Equal, "A") }, null)
				.Should().BeNull("型マップを取れない呼び出し元では検査しない（誤って全部を弾かないため）");

		[Fact]
		public async Task ValidateForNew_RejectsRuleReferencingDeletedAttribute()
		{
			using var conn = Open();
			var inboxId = await InsertFolderAsync(conn, 0, FolderTypeNames.Inbox, isSystem: true);

			var error = await NewRuleService().ValidateForNewAsync(
				conn, accountId: 1, parentId: inboxId,
				own: new List<FolderRuleDTO> { Rule("attr:42", RuleOperatorNames.Equal, "A") });

			error.Should().NotBeNull("参照先が無い attr:<id> は等値なら無言で0件、is_empty なら全件に化ける");
			error!.Message.Should().Contain("attr:42");
		}

		[Fact]
		public void Validate_ReturnsNullWhenRulesAreConsistent()
		{
			var inherited = new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Contains, "A") };
			var own = new List<FolderRuleDTO> { Rule(RuleFieldNames.From, RuleOperatorNames.Contains, "@example.com") };

			ViewFolderValidator.Validate(inherited, own).Should().BeNull();
		}

		// ───────── CLI が呼ぶファサード検証（view create / view edit の配線） ─────────

		[Fact]
		public async Task ValidateForNew_RejectsContradictionAgainstParentView()
		{
			using var conn = Open();
			var inboxId = await InsertFolderAsync(conn, 0, FolderTypeNames.Inbox, isSystem: true);
			var parentViewId = await InsertFolderAsync(conn, inboxId, FolderTypeNames.View, isSystem: false);
			await _dbRule.ReplaceForFolderAsync(conn, parentViewId, new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "A"),
			});

			var error = await NewRuleService().ValidateForNewAsync(
				conn, accountId: 1, parentId: parentViewId,
				own: new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "B") });

			error.Should().NotBeNull("親ビューの subject='A' と子の subject='B' は同時に成立しない");
			error!.Message.Should().Contain("矛盾");
		}

		[Fact]
		public async Task ValidateForNew_AllowsWhenParentIsSystemFolder()
		{
			using var conn = Open();
			var inboxId = await InsertFolderAsync(conn, 0, FolderTypeNames.Inbox, isSystem: true);

			var error = await NewRuleService().ValidateForNewAsync(
				conn, accountId: 1, parentId: inboxId,
				own: new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "B") });

			error.Should().BeNull("システムフォルダ直下は継承条件が無いため矛盾しようがない");
		}

		[Fact]
		public async Task ValidateForExisting_RejectsMissingValue()
		{
			using var conn = Open();
			var inboxId = await InsertFolderAsync(conn, 0, FolderTypeNames.Inbox, isSystem: true);
			var viewId = await InsertFolderAsync(conn, inboxId, FolderTypeNames.View, isSystem: false);

			var error = await NewRuleService().ValidateForExistingAsync(
				conn, viewId, new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Contains, "  ") });

			error.Should().NotBeNull();
			error!.Message.Should().Contain("値が入力されていません");
		}

		[Fact]
		public async Task ValidateForExisting_RejectsContradictionAgainstAncestor()
		{
			using var conn = Open();
			var inboxId = await InsertFolderAsync(conn, 0, FolderTypeNames.Inbox, isSystem: true);
			var parentViewId = await InsertFolderAsync(conn, inboxId, FolderTypeNames.View, isSystem: false);
			var childViewId = await InsertFolderAsync(conn, parentViewId, FolderTypeNames.View, isSystem: false);
			await _dbRule.ReplaceForFolderAsync(conn, parentViewId, new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.IsRead, RuleOperatorNames.Equal, "true"),
			});

			var error = await NewRuleService().ValidateForExistingAsync(
				conn, childViewId, new List<FolderRuleDTO> { Rule(RuleFieldNames.IsRead, RuleOperatorNames.Equal, "false") });

			error.Should().NotBeNull("継承した is_read=true と自身の is_read=false は両立しない");
		}

		[Fact]
		public async Task ValidateForExisting_DoesNotSeeOwnSavedRulesAsInherited()
		{
			using var conn = Open();
			var inboxId = await InsertFolderAsync(conn, 0, FolderTypeNames.Inbox, isSystem: true);
			var viewId = await InsertFolderAsync(conn, inboxId, FolderTypeNames.View, isSystem: false);
			await _dbRule.ReplaceForFolderAsync(conn, viewId, new List<FolderRuleDTO>
			{
				Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "旧"),
			});

			var error = await NewRuleService().ValidateForExistingAsync(
				conn, viewId, new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "新") });

			error.Should().BeNull("編集は自身の条件を置き換える操作なので、保存済みの自条件を継承として突き合わせてはならない");
		}

		[Fact]
		public async Task ValidateForExisting_ReturnsNullForUnknownFolder()
		{
			using var conn = Open();
			var error = await NewRuleService().ValidateForExistingAsync(
				conn, folderId: 9999, new List<FolderRuleDTO> { Rule(RuleFieldNames.Subject, RuleOperatorNames.Equal, "A") });

			error.Should().BeNull("実在チェックは保存側（ReplaceFolderRulesCommand）の責務のため、検証は素通しする");
		}
	}
}
