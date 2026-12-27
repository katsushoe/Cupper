using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;

namespace Cupper.Mail.Services
{
	/// <summary>拡張属性の定義と値を、保存前に検証する。結果のエラーは利用者へそのまま見せられる文面で返す（問題なければ null）。</summary>
	public static class MailAttributeValidator
	{
		private static readonly string[] TypeNames =
		{
			AttributeTypeNames.Int, AttributeTypeNames.Decimal, AttributeTypeNames.Bool,
			AttributeTypeNames.Date, AttributeTypeNames.Text, AttributeTypeNames.Enum,
		};

		/// <summary>型名を保存形式（小文字）へそろえる。未知の型はエラー。</summary>
		public static string? NormalizeType(string? type, out string normalized)
		{
			normalized = (type ?? string.Empty).Trim().ToLowerInvariant();
			return TypeNames.Contains(normalized)
				? null
				: $"属性の型が正しくありません: {type}（{string.Join(" / ", TypeNames)}）";
		}

		/// <summary>属性名の前後の空白を除く。空と、ほかの属性（<paramref name="selfId"/> 以外）との重複はエラー。</summary>
		public static string? NormalizeName(string? name, IEnumerable<MailAttributeDTO> existing, long selfId, out string normalized)
		{
			var trimmed = (name ?? string.Empty).Trim();
			normalized = trimmed;
			if (trimmed.Length == 0) return "属性名が空です。";
			var same = existing.FirstOrDefault(a => a.ID != selfId && a.Name.Trim() == trimmed);
			return same == null ? null : $"同じ名前の属性があります: {trimmed} (ID={same.ID})。";
		}

		/// <summary>日付の属性の保存形式（<c>yyyy-MM-dd</c>。前後の空白も認めない）で書かれた、実在する日付か。</summary>
		internal static bool IsDate(string value)
			=> DateTime.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

		/// <summary>
		/// 値を属性の型に照らし、保存形式へそろえる。空の値は「未設定に戻す」指定なので、どの型でも認める。
		/// bool は画面と同じ <c>true</c>/<c>false</c> で保存する。
		/// </summary>
		public static string? NormalizeValue(MailAttributeDTO attribute, string? value, out string normalized)
		{
			normalized = value ?? string.Empty;
			if (normalized.Length == 0 || attribute.TypeEnum == EnumAttributeType.Text) return null;

			var v = normalized.Trim();
			normalized = v;
			string expected;
			switch (attribute.TypeEnum)
			{
				case EnumAttributeType.Int:
					if (long.TryParse(v, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)) return null;
					expected = "整数で指定してください";
					break;
				case EnumAttributeType.Decimal:
					if (decimal.TryParse(v, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out _)) return null;
					expected = "数値で指定してください（桁区切りは使えません）";
					break;
				case EnumAttributeType.Date:
					if (IsDate(v)) return null;
					expected = "実在する日付を yyyy-MM-dd の形で指定してください";
					break;
				case EnumAttributeType.Bool:
					if (ViewFolderQueryBuilder.TryParseBool(v, out var flag))
					{
						normalized = flag ? "true" : "false";
						return null;
					}
					expected = "true か false で指定してください";
					break;
				default: // Enum
					var options = (attribute.Options ?? string.Empty).Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
					if (options.Contains(v)) return null;
					expected = options.Length == 0
						? "選択肢が設定されていません。先に attr edit の --options で設定してください"
						: $"選択肢から指定してください: {string.Join(" / ", options)}";
					break;
			}
			return $"属性「{attribute.Name}」({attribute.Type}) に設定できない値です: {value}（{expected}）";
		}
	}
}
