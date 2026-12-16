namespace Cupper.Mail.Constants
{
	/// <summary>
	/// ビューフォルダ条件（<c>folder_rules.operator</c>）の比較演算子。
	/// 型に応じて有効なものを UI で提示する（数値/日付は大小比較、テキストは contains 等）。
	/// </summary>
	public static class RuleOperatorNames
	{
		/// <summary>等しい。</summary>
		public const string Equal        = "=";
		/// <summary>等しくない。</summary>
		public const string NotEqual     = "!=";
		/// <summary>部分一致（LIKE %value%）。テキスト向け。</summary>
		public const string Contains     = "contains";
		/// <summary>前方一致（LIKE value%）。テキスト向け。</summary>
		public const string StartsWith   = "starts_with";
		/// <summary>後方一致（LIKE %value）。テキスト向け。</summary>
		public const string EndsWith     = "ends_with";
		/// <summary>より大きい。</summary>
		public const string GreaterThan  = ">";
		/// <summary>より小さい。</summary>
		public const string LessThan     = "<";
		/// <summary>以上。</summary>
		public const string GreaterEqual = ">=";
		/// <summary>以下。</summary>
		public const string LessEqual    = "<=";
		/// <summary>範囲（value は区切り「,」で下限・上限の2値）。</summary>
		public const string Between      = "between";
		/// <summary>空（未設定/空文字）か。value は不要。</summary>
		public const string IsEmpty      = "is_empty";
	}

	/// <summary>条件どうしの結合（<c>folder_rules.conj</c>）。直前の条件との論理結合。</summary>
	public static class RuleConjNames
	{
		public const string And = "AND";
		public const string Or  = "OR";

		/// <summary>conj 文字列を正規化（大文字化）。"OR" 以外はすべて AND 扱い。</summary>
		public static string Normalize(string? conj)
			=> string.Equals(conj?.Trim(), Or, System.StringComparison.OrdinalIgnoreCase) ? Or : And;
	}
}
