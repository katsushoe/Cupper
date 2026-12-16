using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
	/// 拡張属性（EAV）を条件にしたときの演算子の意味を、実 SQLite 上で固定する。
	///
	/// 中心は 2026-07-30 決定3「<c>attr:&lt;id&gt; != 値</c> は<b>値が設定されているメールだけ</b>を対象とし、
	/// 未設定のメールは一致させない」（未設定を選ぶには <c>is_empty</c> を使う）。
	/// <c>ViewFolderQueryBuilder</c> は属性条件を <c>EXISTS(...)</c> で展開するため、
	/// 「値の行が無い」メールは <c>!=</c> にも一致しない。SQL の意味に依存する挙動なので、
	/// 生成文字列ではなく実際の抽出結果で固定する。完全オフライン。
	/// </summary>
	public sealed class ViewFolderAttributeOperatorTests : IDisposable
	{
		private readonly string _root;
		private readonly DbMailAttributeService _dbAttr;

		public ViewFolderAttributeOperatorTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();
			_dbAttr = new DbMailAttributeService(new ConnectionProvider(MailDbConnection.ConnectionString));
		}

		public void Dispose()
		{
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private static long InsertMail(OpenedConnection conn, string subject)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"INSERT INTO ""mails"" (""subject"") VALUES (@s); SELECT last_insert_rowid();";
			var p = cmd.CreateParameter(); p.ParameterName = "@s"; p.Value = subject; cmd.Parameters.Add(p);
			return Convert.ToInt64(cmd.ExecuteScalar());
		}

		/// <summary>条件を実行して一致したメールの件名を返す（並びは ID 順）。</summary>
		private static List<string> SelectSubjects(OpenedConnection conn, ViewFolderQuery query)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = $@"SELECT m.""subject"" FROM ""mails"" m WHERE {query.WhereSql} ORDER BY m.""ID"" ASC;";
			foreach (var (name, value) in query.Parameters)
			{
				var p = cmd.CreateParameter();
				p.ParameterName = name;
				p.Value = value;
				cmd.Parameters.Add(p);
			}
			var result = new List<string>();
			using var reader = cmd.ExecuteReader();
			while (reader.Read()) result.Add(reader.GetString(0));
			return result;
		}

		/// <summary>属性1件（text）と、値あり2通・値なし1通を用意する。</summary>
		private async Task<(long AttrId, Dictionary<long, string> Types)> SeedAsync(OpenedConnection conn)
		{
			var attrId = await _dbAttr.InsertAsync(conn, new MailAttributeDTO
			{
				Name = "取引先", Type = AttributeTypeNames.Text, Options = string.Empty, SortOrder = 0, CreatedAtTick = 1,
			});

			var m1 = InsertMail(conn, "値=x");
			var m2 = InsertMail(conn, "値=y");
			InsertMail(conn, "値なし");

			await _dbAttr.SetValueAsync(conn, m1, attrId, "x");
			await _dbAttr.SetValueAsync(conn, m2, attrId, "y");

			return (attrId, await _dbAttr.GetTypeMapAsync(conn));
		}

		private static ViewFolderQuery BuildOne(long attrId, string op, string value, IReadOnlyDictionary<long, string> types)
			=> ViewFolderQueryBuilder.Build(new List<FolderRuleDTO>
			{
				new FolderRuleDTO { Field = RuleFieldNames.ForAttribute(attrId), Operator = op, Value = value },
			}, types);

		[Fact]
		public async Task NotEqual_ExcludesMailsWithoutAnyValue()
		{
			using var conn = Open();
			var (attrId, types) = await SeedAsync(conn);

			var hits = SelectSubjects(conn, BuildOne(attrId, RuleOperatorNames.NotEqual, "x", types));

			hits.Should().Equal(new[] { "値=y" },
				"!= は値が設定されているメールだけを対象とする（2026-07-30 決定3）。未設定は含めない");
		}

		[Fact]
		public async Task Equal_MatchesOnlyTheExactValue()
		{
			using var conn = Open();
			var (attrId, types) = await SeedAsync(conn);

			SelectSubjects(conn, BuildOne(attrId, RuleOperatorNames.Equal, "x", types)).Should().Equal(new[] { "値=x" });
		}

		[Fact]
		public async Task IsEmpty_MatchesOnlyMailsWithoutAnyValue()
		{
			using var conn = Open();
			var (attrId, types) = await SeedAsync(conn);

			SelectSubjects(conn, BuildOne(attrId, RuleOperatorNames.IsEmpty, string.Empty, types))
				.Should().Equal(new[] { "値なし" }, "未設定を選ぶ手段は is_empty である（!= ではない）");
		}

		[Fact]
		public async Task NotEqualAndIsEmpty_TogetherCoverEveryMail()
		{
			using var conn = Open();
			var (attrId, types) = await SeedAsync(conn);

			// != と is_empty は排他で、OR で結ぶと「= x のメール」以外の全てになる。
			var query = ViewFolderQueryBuilder.Build(new List<FolderRuleDTO>
			{
				new FolderRuleDTO { Field = RuleFieldNames.ForAttribute(attrId), Operator = RuleOperatorNames.NotEqual, Value = "x" },
				new FolderRuleDTO { Field = RuleFieldNames.ForAttribute(attrId), Operator = RuleOperatorNames.IsEmpty, Value = string.Empty, Conj = RuleConjNames.Or },
			}, types);

			SelectSubjects(conn, query).Should().Equal("値=y", "値なし");
		}

		[Fact]
		public async Task SetValue_WithEmptyString_RemovesTheRowSoIsEmptyMatches()
		{
			using var conn = Open();
			var (attrId, types) = await SeedAsync(conn);

			// 空値の設定は行ごと削除する仕様（ViewFolderQueryBuilder の is_empty 判定がこれに依存する）。
			var mailId = Convert.ToInt64(SelectScalar(conn, @"SELECT ""ID"" FROM ""mails"" WHERE ""subject"" = '値=x';"));
			await _dbAttr.SetValueAsync(conn, mailId, attrId, string.Empty);

			SelectSubjects(conn, BuildOne(attrId, RuleOperatorNames.IsEmpty, string.Empty, types))
				.Should().Equal(new[] { "値=x", "値なし" });
		}

		[Fact]
		public async Task SetValue_WithWhitespaceOnly_IsStoredAndDoesNotCountAsEmpty()
		{
			using var conn = Open();
			var (attrId, types) = await SeedAsync(conn);

			// 現行仕様の記録：SetValueAsync の未設定判定は string.IsNullOrEmpty であり、
			// 空白のみの値は「設定済み」として保存される（is_empty に一致しない・!= の対象になる）。
			// 一方で条件側の値未入力判定（ViewFolderValidator.DetectMissingValue）は IsNullOrWhiteSpace で、
			// 空白の扱いが値側と条件側で揃っていない。挙動変更は仕様判断が要るためここでは現行を固定する。
			var mailId = Convert.ToInt64(SelectScalar(conn, @"SELECT ""ID"" FROM ""mails"" WHERE ""subject"" = '値=x';"));
			await _dbAttr.SetValueAsync(conn, mailId, attrId, "   ");

			SelectSubjects(conn, BuildOne(attrId, RuleOperatorNames.IsEmpty, string.Empty, types))
				.Should().Equal(new[] { "値なし" });
			SelectSubjects(conn, BuildOne(attrId, RuleOperatorNames.NotEqual, "x", types))
				.Should().Equal(new[] { "値=x", "値=y" }, "空白のみでも値は設定済みなので != の対象に入る");
		}

		private static object? SelectScalar(OpenedConnection conn, string sql)
		{
			using var cmd = conn.CreateCommand();
			cmd.CommandText = sql;
			return cmd.ExecuteScalar();
		}
	}
}
