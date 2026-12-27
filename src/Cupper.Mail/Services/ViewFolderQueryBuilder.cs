using System.Globalization;
using System.Text;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>ビューフォルダ条件から生成した SQL 断片と、その名前付きパラメータ。</summary>
	public sealed record ViewFolderQuery(string WhereSql, IReadOnlyList<(string Name, object Value)> Parameters);

	/// <summary>
	/// ビューフォルダの条件（<see cref="FolderRuleDTO"/> の並び）を、mails（別名 <c>m</c>）に対する
	/// パラメータ化済み WHERE 断片へ変換するビルダ。組み込みフィールドと EAV の拡張属性を扱う。
	/// 値は必ずパラメータ化し、SQL 文へ直接埋め込むのは検証済みの整数（attribute_id）のみ。
	/// 注: Alpha では conj の優先順位は SQL 既定（AND が OR より優先）に従う（明示的な括弧グループ化は未対応）。
	/// </summary>
	public static class ViewFolderQueryBuilder
	{
		/// <summary>
		/// フォルダ単位のルールブロック（上位→下位の順）を、1本の評価順の並びへ連結する。
		/// 各ブロックの先頭ルールの <c>conj</c> は <c>AND</c> へ正規化する。
		/// 先頭ルールの conj は「直前ルールとの結合」を持たないため本来は無意味だが、
		/// ここを素通しすると祖先ブロックと子ブロックが <c>(祖先) OR (自身)</c> で結合され、
		/// 「祖先条件は AND 合成」（COMMANDS.md）に反する式になる。
		/// 保存側（<c>ReplaceForFolderAsync</c>）でも正規化しているが、
		/// 正規化前に保存された既存 DB の行に対する防御としてここでも落とす。
		/// </summary>
		public static List<FolderRuleDTO> ConcatBlocks(IEnumerable<IReadOnlyList<FolderRuleDTO>> blocks)
		{
			var result = new List<FolderRuleDTO>();
			if (blocks == null) return result;
			foreach (var block in blocks)
			{
				if (block == null || block.Count == 0) continue;
				for (int i = 0; i < block.Count; i++)
					result.Add(i == 0 ? block[i] with { Conj = RuleConjNames.And } : block[i]);
			}
			return result;
		}

		/// <summary>
		/// ルール列から WHERE 断片を生成する。ルールが空なら常に真（"1=1"）。
		/// </summary>
		/// <param name="rules">評価順（sort_order 順）に並んだルール。</param>
		/// <param name="attributeTypes">attribute_id → 型名（<c>attr:</c> の値比較方法を決める）。null 可。</param>
		public static ViewFolderQuery Build(IReadOnlyList<FolderRuleDTO> rules, IReadOnlyDictionary<long, string>? attributeTypes = null)
		{
			var bag = new ParamBag();
			if (rules == null || rules.Count == 0)
				return new ViewFolderQuery("1=1", bag.Items);

			var sb = new StringBuilder();
			for (int i = 0; i < rules.Count; i++)
			{
				var rule = rules[i];
				var pred = BuildPredicate(rule, attributeTypes, bag);
				if (i > 0)
					sb.Append(' ').Append(RuleConjNames.Normalize(rule.Conj)).Append(' ');
				sb.Append('(').Append(pred).Append(')');
			}
			return new ViewFolderQuery(sb.ToString(), bag.Items);
		}

		private static string BuildPredicate(FolderRuleDTO rule, IReadOnlyDictionary<long, string>? attributeTypes, ParamBag bag)
		{
			var field = rule.Field ?? string.Empty;

			// 拡張属性（attr:<id>）— EAV を EXISTS で評価する。
			if (RuleFieldNames.TryParseAttribute(field, out var attrId))
			{
				var typeName = attributeTypes != null && attributeTypes.TryGetValue(attrId, out var t) ? t : AttributeTypeNames.Text;
				var type = AttributeTypeNames.Parse(typeName);

				// is_empty は「値の行が無い」ことで判定（空値は SetValue 時に行ごと削除している）。
				if (rule.Operator == RuleOperatorNames.IsEmpty)
					return $@"NOT EXISTS(SELECT 1 FROM ""mail_attribute_values"" v WHERE v.""mail_id"" = m.""ID"" AND v.""attribute_id"" = {attrId})";

				var valuePred = type switch
				{
					EnumAttributeType.Int or EnumAttributeType.Decimal
						=> BuildNumericPredicate(@"CAST(v.""value"" AS REAL)", rule.Operator, rule.Value, bag),
					// 保存値・条件とも true と 1 が混在し得るため、真偽へそろえて比較する（語は ParseBool と同じ）。
					EnumAttributeType.Bool
						=> BuildBoolColumnPredicate(@"(LOWER(TRIM(v.""value"")) IN ('1','true','yes','on','y','t'))", rule.Operator, rule.Value, bag),
					_ => BuildTextPredicate(@"v.""value""", rule.Operator, rule.Value, bag),
				};

				return $@"EXISTS(SELECT 1 FROM ""mail_attribute_values"" v WHERE v.""mail_id"" = m.""ID"" AND v.""attribute_id"" = {attrId} AND {valuePred})";
			}

			// 組み込みフィールド。
			switch (field)
			{
				case RuleFieldNames.Subject:
					return BuildTextPredicate(@"m.""subject""", rule.Operator, rule.Value, bag);
				case RuleFieldNames.From:
					return BuildTextPredicate(@"m.""mail_from""", rule.Operator, rule.Value, bag);
				case RuleFieldNames.To:
					return BuildTextPredicate(@"m.""mail_to""", rule.Operator, rule.Value, bag);

				case RuleFieldNames.Date:
					return BuildDatePredicate(@"m.""sent_date_tick""", rule.Operator, rule.Value, bag);

				case RuleFieldNames.IsRead:
					return BuildBoolColumnPredicate(@"m.""is_read""", rule.Operator, rule.Value, bag);
				case RuleFieldNames.IsStarred:
					return BuildBoolColumnPredicate(@"m.""is_starred""", rule.Operator, rule.Value, bag);

				case RuleFieldNames.HasAttachment:
				{
					const string exists = @"EXISTS(SELECT 1 FROM ""attachments"" a WHERE a.""mail_id"" = m.""ID"")";
					return ParseBool(rule.Value) ? exists : "NOT " + exists;
				}

				case RuleFieldNames.Replied:
				{
					// 返信済み＝この message_id を in_reply_to/references で参照する送信済み(is_sent=1)メールが存在する。
					const string exists = @"EXISTS(
    SELECT 1 FROM ""mails"" s
    JOIN ""mail_fields"" f ON f.""mail_id"" = s.""ID""
    WHERE s.""is_sent"" = 1
      AND f.""name"" IN ('in_reply_to','references')
      AND m.""message_id"" <> ''
      AND f.""value"" LIKE '%' || m.""message_id"" || '%')";
					return ParseBool(rule.Value) ? exists : "NOT " + exists;
				}

				default:
					// 未知フィールドは絞り込まない（誤って全件除外しないよう常に真）。
					return "1=1";
			}
		}

		/// <summary>テキスト列の比較（=, !=, contains, is_empty, 大小は辞書順）。</summary>
		private static string BuildTextPredicate(string col, string op, string value, ParamBag bag)
		{
			switch (op)
			{
				case RuleOperatorNames.IsEmpty:
					return $"({col} IS NULL OR {col} = '')";

				case RuleOperatorNames.Contains:
				{
					var p = bag.Add("%" + EscapeLike(value) + "%");
					return $@"{col} LIKE {p} ESCAPE '\'";
				}

				case RuleOperatorNames.StartsWith:
				{
					var p = bag.Add(EscapeLike(value) + "%");
					return $@"{col} LIKE {p} ESCAPE '\'";
				}

				case RuleOperatorNames.EndsWith:
				{
					var p = bag.Add("%" + EscapeLike(value));
					return $@"{col} LIKE {p} ESCAPE '\'";
				}

				case RuleOperatorNames.NotEqual:
					return $"{col} <> {bag.Add(value)}";

				case RuleOperatorNames.GreaterThan:  return $"{col} > {bag.Add(value)}";
				case RuleOperatorNames.LessThan:     return $"{col} < {bag.Add(value)}";
				case RuleOperatorNames.GreaterEqual: return $"{col} >= {bag.Add(value)}";
				case RuleOperatorNames.LessEqual:    return $"{col} <= {bag.Add(value)}";

				case RuleOperatorNames.Between:
				{
					var (lo, hi) = SplitPair(value);
					return $"{col} BETWEEN {bag.Add(lo)} AND {bag.Add(hi)}";
				}

				default: // Equal
					return $"{col} = {bag.Add(value)}";
			}
		}

		/// <summary>数値式の比較（int/decimal 属性）。値が数値にならない場合は常に偽。</summary>
		private static string BuildNumericPredicate(string expr, string op, string value, ParamBag bag)
		{
			if (op == RuleOperatorNames.IsEmpty)
				return $"({expr} IS NULL)";

			if (op == RuleOperatorNames.Between)
			{
				var (loS, hiS) = SplitPair(value);
				if (!TryNum(loS, out var lo) || !TryNum(hiS, out var hi)) return "1=0";
				return $"{expr} BETWEEN {bag.Add(lo)} AND {bag.Add(hi)}";
			}

			if (!TryNum(value, out var num)) return "1=0";
			var sqlOp = op switch
			{
				RuleOperatorNames.NotEqual     => "<>",
				RuleOperatorNames.GreaterThan  => ">",
				RuleOperatorNames.LessThan     => "<",
				RuleOperatorNames.GreaterEqual => ">=",
				RuleOperatorNames.LessEqual    => "<=",
				RuleOperatorNames.Contains     => "=", // 数値に contains は無意味＝等価扱い
				_                              => "=",
			};
			return $"{expr} {sqlOp} {bag.Add(num)}";
		}

		/// <summary>
		/// 組み込み date 列（sent_date_tick = long）の比較。値は ISO 日付（yyyy-MM-dd 等）。
		/// 列には UTC の tick が保存されているため、ローカル日付として解釈した値を UTC へ変換して比較する。
		/// 日付のみの指定は「その日1日分」の半開区間 [開始, 翌日開始) として扱う
		/// （tick 完全一致では = が事実上ヒットしないため）。
		/// </summary>
		private static string BuildDatePredicate(string col, string op, string value, ParamBag bag)
		{
			if (op == RuleOperatorNames.IsEmpty)
				return $"({col} = 0)";

			if (op == RuleOperatorNames.Between)
			{
				var (loS, hiS) = SplitPair(value);
				if (!TryDateRangeTicks(loS, out var lo, out _) || !TryDateRangeTicks(hiS, out _, out var hiEx)) return "1=0";
				return $"({col} >= {bag.Add(lo)} AND {col} < {bag.Add(hiEx)})";
			}

			if (!TryDateRangeTicks(value, out var start, out var endEx)) return "1=0";
			switch (op)
			{
				case RuleOperatorNames.NotEqual:
					return $"NOT ({col} >= {bag.Add(start)} AND {col} < {bag.Add(endEx)})";
				case RuleOperatorNames.GreaterThan:  return $"{col} >= {bag.Add(endEx)}"; // 指定日より後＝翌日以降
				case RuleOperatorNames.LessThan:     return $"{col} < {bag.Add(start)}";
				case RuleOperatorNames.GreaterEqual: return $"{col} >= {bag.Add(start)}";
				case RuleOperatorNames.LessEqual:    return $"{col} < {bag.Add(endEx)}";  // 指定日以前＝その日を含む
				default: // =
					return $"({col} >= {bag.Add(start)} AND {col} < {bag.Add(endEx)})";
			}
		}

		/// <summary>真偽列（0/1）の比較。= は一致、!= は不一致、それ以外は = 扱い。</summary>
		private static string BuildBoolColumnPredicate(string col, string op, string value, ParamBag bag)
		{
			var flag = ParseBool(value) ? 1 : 0;
			var sqlOp = op == RuleOperatorNames.NotEqual ? "<>" : "=";
			return $"{col} {sqlOp} {bag.Add(flag)}";
		}

		private static bool ParseBool(string? value) => TryParseBool(value, out var flag) && flag;

		/// <summary>真偽を表す語（1/true/yes/on/y/t と 0/false/no/off/n/f。大文字小文字と前後の空白は区別しない）を読み取る。</summary>
		internal static bool TryParseBool(string? value, out bool flag)
		{
			var v = (value ?? string.Empty).Trim().ToLowerInvariant();
			flag = v is "1" or "true" or "yes" or "on" or "y" or "t";
			return flag || v is "0" or "false" or "no" or "off" or "n" or "f";
		}

		internal static bool TryNum(string? s, out double value)
			=> double.TryParse((s ?? string.Empty).Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out value)
			   && double.IsFinite(value);

		/// <summary>
		/// 値をローカル日付/日時として解釈し、UTC tick の半開区間 [start, endEx) を返す。
		/// 時刻指定なし（0:00）は1日分、時刻指定ありは1秒分の区間とする。
		/// </summary>
		internal static bool TryDateRangeTicks(string? s, out long startTicks, out long endTicksExclusive)
		{
			startTicks = 0;
			endTicksExclusive = 0;
			if (!DateTime.TryParse((s ?? string.Empty).Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
				return false;

			// sent_date_tick は UTC の tick（受信時に UtcDateTime で保存）なので UTC へ変換して比較する
			startTicks = dt.ToUniversalTime().Ticks;
			endTicksExclusive = (dt.TimeOfDay == TimeSpan.Zero ? dt.AddDays(1) : dt.AddSeconds(1)).ToUniversalTime().Ticks;
			return true;
		}

		/// <summary>between 用に値を区切り「,」で2分割（前後空白除去）。区切りが無ければ両方同値。</summary>
		private static (string Lo, string Hi) SplitPair(string value)
		{
			var v = value ?? string.Empty;
			var idx = v.IndexOf(',');
			if (idx < 0) return (v.Trim(), v.Trim());
			return (v[..idx].Trim(), v[(idx + 1)..].Trim());
		}

		/// <summary>LIKE のメタ文字（\ % _）をエスケープ（ESCAPE '\' と併用）。</summary>
		private static string EscapeLike(string value)
			=> (value ?? string.Empty)
				.Replace("\\", "\\\\")
				.Replace("%", "\\%")
				.Replace("_", "\\_");

		/// <summary>名前付きパラメータを連番（@vf0, @vf1, ...）で発行・収集する小道具。</summary>
		private sealed class ParamBag
		{
			private readonly List<(string Name, object Value)> _items = new();
			public IReadOnlyList<(string Name, object Value)> Items => _items;

			public string Add(object value)
			{
				var name = "@vf" + _items.Count.ToString(CultureInfo.InvariantCulture);
				_items.Add((name, value));
				return name;
			}
		}
	}
}
