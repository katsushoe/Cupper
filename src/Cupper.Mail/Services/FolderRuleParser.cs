using System;
using System.Collections.Generic;
using System.Text;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>
	/// ビューフォルダ条件の DSL を <see cref="FolderRuleDTO"/> 列へ変換するパーサ。
	/// 構文: <c>field op [value]</c> を <c>AND</c> / <c>OR</c> で連結する。
	/// 例: <c>is_read=false AND from contains "@example.com"</c>。
	/// 値は raw TEXT として格納し、型に合うかどうかは <see cref="ViewFolderValidator"/> が保存前に検査する。
	/// 解析失敗時は <see cref="FormatException"/> を投げる。
	/// </summary>
	public static class FolderRuleParser
	{
		private enum TokKind { Word, String, Op }
		private readonly record struct Tok(TokKind Kind, string Text);

		/// <summary>DSL 文字列を解析して FolderRuleDTO 列（評価順）を返す。</summary>
		public static List<FolderRuleDTO> Parse(string dsl)
		{
			var tokens = Tokenize(dsl ?? string.Empty);
			var rules = new List<FolderRuleDTO>();
			var conj = RuleConjNames.And;
			int i = 0;

			while (i < tokens.Count)
			{
				// field
				var ft = tokens[i++];
				if (ft.Kind != TokKind.Word)
					throw Err($"フィールド名が必要です: '{ft.Text}'");
				var field = NormalizeField(ft.Text);

				// operator
				if (i >= tokens.Count)
					throw Err($"演算子が必要です（フィールド '{field}' の後）。");
				var op = ResolveOperator(tokens[i++]);

				// value（is_empty は値不要）
				var value = string.Empty;
				if (op != RuleOperatorNames.IsEmpty)
				{
					if (i >= tokens.Count || tokens[i].Kind == TokKind.Op)
						throw Err($"値が必要です（'{field} {op}' の後）。");
					value = tokens[i++].Text;
				}

				rules.Add(new FolderRuleDTO
				{
					Field = field,
					Operator = op,
					Value = value,
					Conj = conj,
					SortOrder = rules.Count,
				});

				// 終端 or 接続詞（AND/OR）
				if (i < tokens.Count)
				{
					var ct = tokens[i++];
					if (ct.Kind != TokKind.Word ||
						!(Ci(ct.Text, "AND") || Ci(ct.Text, "OR")))
						throw Err($"AND または OR が必要です: '{ct.Text}'");
					if (i >= tokens.Count)
						throw Err($"'{ct.Text}' の後に条件が必要です。");
					conj = Ci(ct.Text, "OR") ? RuleConjNames.Or : RuleConjNames.And;
				}
			}

			if (rules.Count == 0)
				throw Err("条件が空です。");
			return rules;
		}

		// ───────── 字句解析 ─────────

		private static List<Tok> Tokenize(string s)
		{
			var toks = new List<Tok>();
			int i = 0;
			while (i < s.Length)
			{
				char c = s[i];
				if (char.IsWhiteSpace(c)) { i++; continue; }

				// 引用文字列（" または '）。空白・記号を含む値に使う。
				if (c is '"' or '\'')
				{
					char q = c; i++;
					var sb = new StringBuilder();
					while (i < s.Length && s[i] != q) sb.Append(s[i++]);
					if (i >= s.Length) throw Err("引用符が閉じていません。");
					i++; // 閉じ引用符
					toks.Add(new Tok(TokKind.String, sb.ToString()));
					continue;
				}

				// 記号演算子（= != > < >= <=）。フィールド/値に密着していてもよい。
				if (c is '=' or '!' or '>' or '<')
				{
					string op;
					if (c == '!')
					{
						if (i + 1 < s.Length && s[i + 1] == '=') { op = "!="; i += 2; }
						else throw Err("'!' は '!=' として使ってください。");
					}
					else if ((c == '>' || c == '<') && i + 1 < s.Length && s[i + 1] == '=')
					{
						op = c.ToString() + "="; i += 2;
					}
					else { op = c.ToString(); i++; }
					toks.Add(new Tok(TokKind.Op, op));
					continue;
				}

				// ワード（空白・記号・引用符まで）。attr:2 や 2026-01-01,2026-12-31 もここ。
				{
					var sb = new StringBuilder();
					while (i < s.Length &&
						   !char.IsWhiteSpace(s[i]) &&
						   s[i] is not ('=' or '!' or '>' or '<' or '"' or '\''))
						sb.Append(s[i++]);
					toks.Add(new Tok(TokKind.Word, sb.ToString()));
				}
			}
			return toks;
		}

		// ───────── 検証 ─────────

		/// <summary>
		/// フィールド名を検証して正規化する（組み込みは小文字化、<c>attr:&lt;id&gt;</c> は id を数値へ通してから再構成）。
		/// 未知のフィールドや不正な attribute_id は <see cref="FormatException"/>。
		/// DSL 以外の入力経路（<c>--rule @file.json</c> 等）から保存する前の検証にも使う。
		/// </summary>
		public static string NormalizeField(string raw)
		{
			var f = raw.Trim();
			if (f.StartsWith(RuleFieldNames.AttrPrefix, StringComparison.OrdinalIgnoreCase))
			{
				var idPart = f.Substring(RuleFieldNames.AttrPrefix.Length);
				if (long.TryParse(idPart, out var aid)) return RuleFieldNames.ForAttribute(aid);
				throw Err($"attr:<id> の id が不正です: '{raw}'");
			}
			return f.ToLowerInvariant() switch
			{
				RuleFieldNames.Subject => RuleFieldNames.Subject,
				RuleFieldNames.From => RuleFieldNames.From,
				RuleFieldNames.To => RuleFieldNames.To,
				RuleFieldNames.Date => RuleFieldNames.Date,
				RuleFieldNames.IsRead => RuleFieldNames.IsRead,
				RuleFieldNames.IsStarred => RuleFieldNames.IsStarred,
				RuleFieldNames.HasAttachment => RuleFieldNames.HasAttachment,
				RuleFieldNames.Replied => RuleFieldNames.Replied,
				_ => throw Err($"未知のフィールド: '{raw}'（subject/from/to/date/is_read/is_starred/has_attachment/replied/attr:<id>）"),
			};
		}

		private static string ResolveOperator(Tok t)
		{
			// 記号演算子は字句解析で = != > < >= <= のいずれかに限定済み。
			if (t.Kind == TokKind.Op) return t.Text;
			return NormalizeOperator(t.Text);
		}

		/// <summary>
		/// 演算子を検証して正規化する（記号はそのまま、語は小文字化）。未知の演算子は <see cref="FormatException"/>。
		/// DSL 以外の入力経路（<c>--rule @file.json</c> 等）から保存する前の検証にも使う。
		/// </summary>
		public static string NormalizeOperator(string raw)
		{
			var t = (raw ?? string.Empty).Trim();
			switch (t)
			{
				case RuleOperatorNames.Equal:
				case RuleOperatorNames.NotEqual:
				case RuleOperatorNames.GreaterThan:
				case RuleOperatorNames.LessThan:
				case RuleOperatorNames.GreaterEqual:
				case RuleOperatorNames.LessEqual:
					return t;
			}

			return t.ToLowerInvariant() switch
			{
				RuleOperatorNames.Contains => RuleOperatorNames.Contains,
				RuleOperatorNames.StartsWith => RuleOperatorNames.StartsWith,
				RuleOperatorNames.EndsWith => RuleOperatorNames.EndsWith,
				RuleOperatorNames.Between => RuleOperatorNames.Between,
				RuleOperatorNames.IsEmpty => RuleOperatorNames.IsEmpty,
				_ => throw Err($"未知の演算子: '{raw}'（= != contains starts_with ends_with > < >= <= between is_empty）"),
			};
		}

		private static bool Ci(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

		private static FormatException Err(string msg) => new FormatException(msg);
	}
}
