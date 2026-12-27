using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// ビューフォルダの条件（継承＋自身）が論理的に充足不能（＝親集合と子集合が排他で
	/// 両立するメールが存在し得ない）かどうかを検査する。
	/// 「現在たまたま0件」（重なり得るが今は空集合）は矛盾としない（その判定は呼び出し側の件数試算で行う）。
	/// 同一フィールド内の条件の組み合わせのみを見て、確実に両立しないものだけを矛盾として報告する
	/// （誤検知を避けるため、判断できないものは矛盾としない）。
	/// 注: 条件列を OR で分割した各ラン（AND だけで連結された並び）ごとに判定し、
	/// すべてのランが充足不能なときだけ矛盾として報告する（OR はどれか1つ成立すれば足りるため）。
	/// ラン内の判定は同一フィールドの組み合わせのみを見る。ラン間にまたがる厳密な判定は将来。
	/// </summary>
	public static class ViewFolderValidator
	{
		private enum VType { Text, Bool, Date, Numeric }

		/// <summary>条件エラー。<see cref="Message"/> は表示文、<see cref="OwnIndex"/> は該当する自身条件の行番号（0始まり、無ければ -1）。</summary>
		public sealed record RuleError(string Message, int OwnIndex);

		/// <summary>
		/// 保存前の条件をまとめて検証する。存在しない属性の参照（<see cref="DetectUnknownAttribute"/>）→
		/// 値未入力（<see cref="DetectMissingValue"/>）→ 読み取れない値（<see cref="DetectInvalidValue"/>）→ 継承条件との矛盾（<see cref="DetectContradiction"/>）の
		/// 順に見て、最初のエラーを返す。すべて問題なければ null。
		/// 順序を固定するのは、値が空・属性が無い状態のまま矛盾判定へ進むと分かりにくいメッセージになるため。
		/// </summary>
		/// <param name="inherited">親（祖先ビュー）から継承した条件。</param>
		/// <param name="own">このフォルダへ保存しようとしている条件。</param>
		/// <param name="attrTypes">attribute_id→型名。null なら属性の存在検査は行わない。</param>
		public static RuleError? Validate(IReadOnlyList<FolderRuleDTO> inherited, IReadOnlyList<FolderRuleDTO> own,
			IReadOnlyDictionary<long, string>? attrTypes = null)
			=> DetectUnknownAttribute(own, attrTypes)
			   ?? DetectMissingValue(own, attrTypes)
			   ?? DetectInvalidValue(own, attrTypes)
			   ?? DetectContradiction(inherited, own, attrTypes);

		/// <summary>
		/// 存在しない拡張属性を参照する条件（<c>attr:&lt;id&gt;</c>）があればエラーを返す。無ければ null。
		/// <paramref name="attrTypes"/> が null のときは検査しない（型マップを取れない呼び出し元向け）。
		///
		/// 保存を拒否する理由は属性削除側のガード（<c>DbMailAttributeService.DeleteAsync</c>）と同じで、
		/// 参照先が無い <c>attr:&lt;id&gt;</c> は等値条件なら無言で0件、<c>is_empty</c> なら「値の行が無い」で
		/// 全件に一致し、どちらもユーザーには原因が見えないため。削除側でしか塞いでいなかった穴の反対側を塞ぐ。
		/// </summary>
		public static RuleError? DetectUnknownAttribute(IReadOnlyList<FolderRuleDTO> rules,
			IReadOnlyDictionary<long, string>? attrTypes)
		{
			if (rules == null || attrTypes == null) return null;
			for (int i = 0; i < rules.Count; i++)
			{
				var field = rules[i].Field ?? string.Empty;
				if (!RuleFieldNames.TryParseAttribute(field, out var attrId)) continue;
				if (attrTypes.ContainsKey(attrId)) continue;
				return new RuleError($"条件が参照している拡張属性が存在しません（{field}）。属性を作成するか、条件から外してください。", i);
			}
			return null;
		}

		/// <summary>
		/// 値が必須の演算子（=, !=, contains, starts_with, ends_with, 比較, between）なのに
		/// 値が空のルールがあればエラーメッセージを返す。無ければ null。
		/// 値不要の is_empty は対象外。真偽フィールドは UI で値必須のため対象外（常に true/false）。
		/// </summary>
		public static RuleError? DetectMissingValue(IReadOnlyList<FolderRuleDTO> rules, IReadOnlyDictionary<long, string>? attrTypes = null)
		{
			if (rules == null) return null;
			for (int i = 0; i < rules.Count; i++)
			{
				var r = rules[i];
				var field = r.Field ?? string.Empty;
				if (field.Length == 0) continue;
				var op = r.Operator ?? string.Empty;
				if (op == RuleOperatorNames.IsEmpty) continue;
				// 真偽フィールドは値（true/false）が UI で必ず付くため未入力扱いしない。
				if (ResolveType(field, attrTypes) == VType.Bool) continue;
				if (string.IsNullOrWhiteSpace(r.Value))
					return new RuleError(Header(r, attrTypes) + $"「{FieldLabel(field)}」の条件に値が入力されていません。値を入力してください。", i);
			}
			return null;
		}

		/// <summary>
		/// 真偽・日付・数値として読み取れない値の条件があればエラーを返す。無ければ null。
		/// 読み取れない値は、日付と数値では常に0件、真偽では false と同じ扱いになり、原因が見えないため保存させない。
		/// 読み取れるかどうかは、検索時（<see cref="ViewFolderQueryBuilder"/>）と同じ規則で判定する。
		/// </summary>
		public static RuleError? DetectInvalidValue(IReadOnlyList<FolderRuleDTO> rules, IReadOnlyDictionary<long, string>? attrTypes = null)
		{
			if (rules == null) return null;
			for (int i = 0; i < rules.Count; i++)
			{
				var r = rules[i];
				var field = r.Field ?? string.Empty;
				var op = r.Operator ?? string.Empty;
				if (op == RuleOperatorNames.IsEmpty) continue;

				Func<string, bool> canRead;
				string expected;
				switch (ResolveType(field, attrTypes))
				{
					case VType.Bool:
						if (ViewFolderQueryBuilder.TryParseBool(r.Value, out _)) continue;
						return InvalidValue(r, i, "true か false", attrTypes);
					case VType.Numeric:
						canRead = v => ViewFolderQueryBuilder.TryNum(v, out _);
						expected = "数値";
						break;
					case VType.Date when RuleFieldNames.TryParseAttribute(field, out _):
						// 日付の属性は yyyy-MM-dd の文字列として比較する。部分一致には日付の一部（2026-12 など）も指定できる。
						if (op is RuleOperatorNames.Contains or RuleOperatorNames.StartsWith or RuleOperatorNames.EndsWith) continue;
						canRead = MailAttributeValidator.IsDate;
						expected = "yyyy-MM-dd の形の日付";
						break;
					case VType.Date:
						canRead = v => ViewFolderQueryBuilder.TryDateRangeTicks(v, out _, out _);
						expected = "日付（例: 2026-12-31）";
						break;
					default:
						continue;
				}

				var value = r.Value ?? string.Empty;
				if (op == RuleOperatorNames.Between)
				{
					var (lo, hi) = SplitPair(value);
					if (value.Count(c => c == ',') > 1 || !canRead(lo) || !canRead(hi))
						return InvalidValue(r, i, expected + "を「下限,上限」の形", attrTypes);
				}
				else if (!canRead(value))
				{
					return InvalidValue(r, i, expected, attrTypes);
				}
			}
			return null;
		}

		private static RuleError InvalidValue(FolderRuleDTO rule, int index, string expected, IReadOnlyDictionary<long, string>? attrTypes)
			=> new(Header(rule, attrTypes) + $"「{FieldLabel(rule.Field)}」の値「{rule.Value}」を読み取れません。{expected}で指定してください。", index);

		/// <summary>
		/// 矛盾（論理的排他）を検出したら日本語メッセージを返す。無ければ null。
		/// メッセージ先頭に「■条件：（子で追加した該当条件）」の見出し行を付け、発生個所を示す。
		/// </summary>
		/// <param name="inherited">親（祖先ビュー）から継承した条件。</param>
		/// <param name="own">このフォルダで追加・編集する条件（見出しの対象）。</param>
		/// <param name="attrTypes">attribute_id→型名（attr:&lt;id&gt; のフィールド型解決用）。null 可。</param>
		public static RuleError? DetectContradiction(IReadOnlyList<FolderRuleDTO> inherited, IReadOnlyList<FolderRuleDTO> own,
			IReadOnlyDictionary<long, string>? attrTypes = null)
		{
			var combined = new List<FolderRuleDTO>();
			// combined[i] が直前ルールと OR で結合されているか。
			// 各ブロックの先頭は AND 扱い（親から継承した条件は常に子の条件と AND で結合する）。
			var orBefore = new List<bool>();
			if (inherited != null)
				for (int i = 0; i < inherited.Count; i++)
				{
					combined.Add(inherited[i]);
					orBefore.Add(i > 0 && RuleConjNames.Normalize(inherited[i].Conj) == RuleConjNames.Or);
				}
			if (own != null)
				for (int i = 0; i < own.Count; i++)
				{
					combined.Add(own[i]);
					orBefore.Add(i > 0 && RuleConjNames.Normalize(own[i].Conj) == RuleConjNames.Or);
				}
			if (combined.Count == 0) return null;

			// OR で分割した各ラン（＝AND だけで連結された条件の並び）は、いずれか1つでも成立すれば
			// 式全体が成立する。したがって「すべてのランが充足不能」のときだけ矛盾として報告する。
			// OR が無い場合はラン1本＝従来と完全に同一の判定になる。
			var runs = new List<List<int>>();
			var currentRun = new List<int>();
			for (int i = 0; i < combined.Count; i++)
			{
				if (i > 0 && orBefore[i]) { runs.Add(currentRun); currentRun = new List<int>(); }
				currentRun.Add(i);
			}
			runs.Add(currentRun);

			RuleError? firstError = null;
			foreach (var run in runs)
			{
				var error = DetectContradictionInRun(run, combined, own, attrTypes);
				// 成立し得るランが1つでもあれば、式全体は充足可能。
				if (error == null) return null;
				firstError ??= error;
			}
			return firstError;
		}

		/// <summary>
		/// AND だけで連結された1ラン内の充足不能を判定する。矛盾が無ければ null。
		/// 同一フィールド内の条件の組み合わせのみを見る。
		/// </summary>
		private static RuleError? DetectContradictionInRun(IReadOnlyList<int> run, List<FolderRuleDTO> combined,
			IReadOnlyList<FolderRuleDTO>? own, IReadOnlyDictionary<long, string>? attrTypes)
		{
			var byField = new Dictionary<string, List<FolderRuleDTO>>();
			foreach (var i in run)
			{
				var f = combined[i].Field ?? string.Empty;
				if (f.Length == 0) continue;
				if (!byField.TryGetValue(f, out var list)) { list = new List<FolderRuleDTO>(); byField[f] = list; }
				list.Add(combined[i]);
			}

			foreach (var kv in byField)
			{
				var field = kv.Key;
				var type = ResolveType(field, attrTypes);
				var msg = type switch
				{
					VType.Numeric => CheckRange(field, kv.Value, numeric: true),
					VType.Date    => CheckRange(field, kv.Value, numeric: false),
					_             => CheckEquality(field, kv.Value, isBool: type == VType.Bool),
				};
				if (msg != null)
				{
					// 見出し・ハイライトは「子で追加した条件（own）」のうち、矛盾したフィールドの条件を示す。
					int ownIdx = -1;
					if (own != null)
					{
						for (int i = 0; i < own.Count; i++)
							if ((own[i].Field ?? string.Empty) == field) { ownIdx = i; break; }
					}
					var ownRule = ownIdx >= 0 ? own![ownIdx] : null;
					return new RuleError(Header(ownRule, attrTypes) + msg, ownIdx);
				}
			}
			return null;
		}

		/// <summary>「■条件：&lt;条件の説明&gt;」の見出し行（末尾に改行）。rule が null なら空。</summary>
		private static string Header(FolderRuleDTO? rule, IReadOnlyDictionary<long, string>? attrTypes)
			=> rule == null ? string.Empty : $"■条件：{DescribeRule(rule, attrTypes)}\n";

		/// <summary>ルール1件を「件名が「aaa」で始まる」のような自然文に整形する。</summary>
		private static string DescribeRule(FolderRuleDTO rule, IReadOnlyDictionary<long, string>? attrTypes)
		{
			var label = FieldLabel(rule.Field ?? string.Empty);
			var op = rule.Operator ?? string.Empty;
			var val = (rule.Value ?? string.Empty).Trim();
			return op switch
			{
				RuleOperatorNames.IsEmpty      => $"{label}が空",
				RuleOperatorNames.Contains     => $"{label}が「{val}」を含む",
				RuleOperatorNames.StartsWith   => $"{label}が「{val}」で始まる",
				RuleOperatorNames.EndsWith     => $"{label}が「{val}」で終わる",
				RuleOperatorNames.NotEqual     => $"{label}が「{val}」と一致しない",
				RuleOperatorNames.GreaterThan  => $"{label}が「{val}」より大きい",
				RuleOperatorNames.LessThan     => $"{label}が「{val}」より小さい",
				RuleOperatorNames.GreaterEqual => $"{label}が「{val}」以上",
				RuleOperatorNames.LessEqual    => $"{label}が「{val}」以下",
				RuleOperatorNames.Between      => $"{label}が「{val}」の範囲",
				_                              => $"{label}が「{val}」と一致",
			};
		}

		// ---- 等価系（テキスト/真偽/enum）の充足不能判定 ----
		private static string? CheckEquality(string field, List<FolderRuleDTO> rules, bool isBool)
		{
			var eq = new HashSet<string>();
			var neq = new HashSet<string>();
			var contains = new List<string>();
			var startsWith = new List<string>();
			var endsWith = new List<string>();
			bool isEmpty = false;

			foreach (var r in rules)
			{
				var op = r.Operator ?? string.Empty;
				if (op == RuleOperatorNames.Equal)            eq.Add(NormalizeValue(field, r.Value, isBool));
				else if (op == RuleOperatorNames.NotEqual)    neq.Add(NormalizeValue(field, r.Value, isBool));
				else if (op == RuleOperatorNames.Contains && !isBool)   contains.Add((r.Value ?? string.Empty).Trim());
				else if (op == RuleOperatorNames.StartsWith && !isBool) startsWith.Add((r.Value ?? string.Empty).Trim());
				else if (op == RuleOperatorNames.EndsWith && !isBool)   endsWith.Add((r.Value ?? string.Empty).Trim());
				else if (op == RuleOperatorNames.IsEmpty)     isEmpty = true;
			}

			var label = FieldLabel(field);

			// = で異なる値を2つ以上要求 → 排他。
			if (eq.Count >= 2)
				return Msg(label, $"同時に複数の値（{string.Join(" / ", eq)}）と一致することはできません");

			string? single = eq.Count == 1 ? eq.First() : null;

			// = X かつ != X → 排他。
			if (single != null && neq.Contains(single))
				return Msg(label, $"「{single}」と一致かつ不一致の両方を要求しています");

			// is_empty（空）と「非空を要求する条件」の併存 → 排他。
			if (isEmpty)
			{
				if (single != null && single.Length > 0)
					return Msg(label, $"空であることと「{single}」と一致することは両立しません");
				if (contains.Any(c => c.Length > 0) || startsWith.Any(c => c.Length > 0) || endsWith.Any(c => c.Length > 0))
					return Msg(label, "空であることと、文字を含む/で始まる/で終わることは両立しません");
				if (neq.Contains(string.Empty))
					return Msg(label, "空であることと、空でないこと（≠空）は両立しません");
			}

			// = X（完全一致）なのに、X と両立しない部分一致条件を要求 → 排他。
			if (single != null && single.Length > 0)
			{
				foreach (var c in contains)
					if (c.Length > 0 && single.IndexOf(c, StringComparison.OrdinalIgnoreCase) < 0)
						return Msg(label, $"「{single}」と一致しつつ「{c}」を含むことは両立しません");
				foreach (var s in startsWith)
					if (s.Length > 0 && !single.StartsWith(s, StringComparison.OrdinalIgnoreCase))
						return Msg(label, $"「{single}」と一致しつつ「{s}」で始まることは両立しません");
				foreach (var e in endsWith)
					if (e.Length > 0 && !single.EndsWith(e, StringComparison.OrdinalIgnoreCase))
						return Msg(label, $"「{single}」と一致しつつ「{e}」で終わることは両立しません");
			}
			// = ""（空一致）なのに非空の部分一致を要求 → 排他。
			if (single != null && single.Length == 0
				&& (contains.Any(c => c.Length > 0) || startsWith.Any(c => c.Length > 0) || endsWith.Any(c => c.Length > 0)))
				return Msg(label, "空文字と一致しつつ文字を含む/で始まる/で終わることは両立しません");

			// 前方一致どうし：互いに接頭でない2値は同時に成立しない（例 "abc" で始まる かつ "xyz" で始まる）。
			var sw = startsWith.Where(s => s.Length > 0).Distinct().ToList();
			for (int i = 0; i < sw.Count; i++)
				for (int j = i + 1; j < sw.Count; j++)
					if (!sw[i].StartsWith(sw[j], StringComparison.OrdinalIgnoreCase)
						&& !sw[j].StartsWith(sw[i], StringComparison.OrdinalIgnoreCase))
						return Msg(label, $"「{sw[i]}」で始まることと「{sw[j]}」で始まることは両立しません");

			// 後方一致どうし：互いに接尾でない2値は同時に成立しない。
			var ew = endsWith.Where(s => s.Length > 0).Distinct().ToList();
			for (int i = 0; i < ew.Count; i++)
				for (int j = i + 1; j < ew.Count; j++)
					if (!ew[i].EndsWith(ew[j], StringComparison.OrdinalIgnoreCase)
						&& !ew[j].EndsWith(ew[i], StringComparison.OrdinalIgnoreCase))
						return Msg(label, $"「{ew[i]}」で終わることと「{ew[j]}」で終わることは両立しません");

			// 注: 異なる「含む(contains)」同士、および含む×前方/後方一致は重なり得るため矛盾としない。
			return null;
		}

		// ---- 範囲系（日付/数値）の充足不能判定 ----
		private static string? CheckRange(string field, List<FolderRuleDTO> rules, bool numeric)
		{
			double? lo = null; bool loInc = true;
			double? hi = null; bool hiInc = true;

			void RaiseLower(double v, bool inclusive)
			{
				if (lo == null || v > lo.Value) { lo = v; loInc = inclusive; }
				else if (v == lo.Value) { loInc = loInc && inclusive; }
			}
			void LowerUpper(double v, bool inclusive)
			{
				if (hi == null || v < hi.Value) { hi = v; hiInc = inclusive; }
				else if (v == hi.Value) { hiInc = hiInc && inclusive; }
			}

			foreach (var r in rules)
			{
				var op = r.Operator ?? string.Empty;
				switch (op)
				{
					case RuleOperatorNames.Equal:
						if (TryNum(numeric, r.Value, out var ve)) { RaiseLower(ve, true); LowerUpper(ve, true); }
						break;
					case RuleOperatorNames.GreaterThan:
						if (TryNum(numeric, r.Value, out var vgt)) RaiseLower(vgt, false);
						break;
					case RuleOperatorNames.GreaterEqual:
						if (TryNum(numeric, r.Value, out var vge)) RaiseLower(vge, true);
						break;
					case RuleOperatorNames.LessThan:
						if (TryNum(numeric, r.Value, out var vlt)) LowerUpper(vlt, false);
						break;
					case RuleOperatorNames.LessEqual:
						if (TryNum(numeric, r.Value, out var vle)) LowerUpper(vle, true);
						break;
					case RuleOperatorNames.Between:
						var (a, b) = SplitPair(r.Value);
						if (TryNum(numeric, a, out var va)) RaiseLower(va, true);
						if (TryNum(numeric, b, out var vb)) LowerUpper(vb, true);
						break;
				}
			}

			if (lo != null && hi != null)
			{
				if (lo.Value > hi.Value || (lo.Value == hi.Value && (!loInc || !hiInc)))
					return Msg(FieldLabel(field), "下限と上限が交差しており、条件を満たす範囲がありません");
			}
			return null;
		}

		private static string Msg(string label, string detail)
			=> $"親条件と子条件が矛盾しています：「{label}」が{detail}（親フォルダの条件と両立しません）。";

		private static VType ResolveType(string field, IReadOnlyDictionary<long, string>? attrTypes)
		{
			if (RuleFieldNames.TryParseAttribute(field, out var attrId))
			{
				var typeName = attrTypes != null && attrTypes.TryGetValue(attrId, out var t) ? t : AttributeTypeNames.Text;
				var at = AttributeTypeNames.Parse(typeName);
				if (AttributeTypeNames.IsNumeric(at)) return VType.Numeric;
				if (at == EnumAttributeType.Date) return VType.Date;
				if (at == EnumAttributeType.Bool) return VType.Bool;
				return VType.Text; // enum/text
			}
			return field switch
			{
				RuleFieldNames.Date          => VType.Date,
				RuleFieldNames.IsRead        => VType.Bool,
				RuleFieldNames.IsStarred     => VType.Bool,
				RuleFieldNames.HasAttachment => VType.Bool,
				RuleFieldNames.Replied       => VType.Bool,
				_                            => VType.Text,
			};
		}

		private static string NormalizeValue(string field, string? value, bool isBool)
		{
			var v = (value ?? string.Empty).Trim();
			if (isBool)
			{
				switch (v.ToLowerInvariant())
				{
					case "1": case "true": case "yes": case "on": case "y": case "t": return "true";
					default: return "false";
				}
			}
			return v;
		}

		private static bool TryNum(bool numeric, string? s, out double value)
		{
			value = 0;
			var t = (s ?? string.Empty).Trim();
			if (t.Length == 0) return false;
			if (numeric)
				return double.TryParse(t, NumberStyles.Any, CultureInfo.InvariantCulture, out value);
			if (DateTime.TryParse(t, CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var dt))
			{
				value = dt.Ticks;
				return true;
			}
			return false;
		}

		private static (string Lo, string Hi) SplitPair(string? value)
		{
			var v = value ?? string.Empty;
			var idx = v.IndexOf(',');
			if (idx < 0) return (v.Trim(), v.Trim());
			return (v[..idx].Trim(), v[(idx + 1)..].Trim());
		}

		private static string FieldLabel(string field) => field switch
		{
			RuleFieldNames.Subject       => "件名",
			RuleFieldNames.From          => "差出人",
			RuleFieldNames.To            => "宛先",
			RuleFieldNames.Date          => "送信日",
			RuleFieldNames.IsRead        => "既読",
			RuleFieldNames.IsStarred     => "スター",
			RuleFieldNames.HasAttachment => "添付あり",
			RuleFieldNames.Replied       => "返信済み",
			_ => field.StartsWith(RuleFieldNames.AttrPrefix, StringComparison.Ordinal) ? "属性" : field,
		};
	}
}
