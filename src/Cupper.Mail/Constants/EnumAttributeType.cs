namespace Cupper.Mail.Constants
{
	/// <summary>
	/// 拡張属性（<c>mail_attributes</c>）の値型。ビューフォルダの絞り込み条件で
	/// 有効な演算子の提示や、EAV 値（TEXT 保持）の比較方法（数値 CAST / 文字列 LIKE 等）を決める。
	/// JSON/DB では小文字文字列（int/enum/bool/date/decimal/text）で保持する。
	/// </summary>
	public enum EnumAttributeType
	{
		/// <summary>整数。</summary>
		Int,
		/// <summary>選択肢（<c>options</c> に候補を保持）。比較は完全一致。</summary>
		Enum,
		/// <summary>真偽（<c>true</c>/<c>false</c>。以前の <c>1</c>/<c>0</c> も同じ値として比較する）。</summary>
		Bool,
		/// <summary>日付（ISO 文字列 yyyy-MM-dd。辞書順＝時系列順で比較）。</summary>
		Date,
		/// <summary>小数。</summary>
		Decimal,
		/// <summary>自由テキスト。</summary>
		Text,
	}

	/// <summary>DB/JSON 上の属性型名（小文字）と <see cref="EnumAttributeType"/> の相互変換。</summary>
	public static class AttributeTypeNames
	{
		public const string Int     = "int";
		public const string Enum    = "enum";
		public const string Bool    = "bool";
		public const string Date    = "date";
		public const string Decimal = "decimal";
		public const string Text    = "text";

		/// <summary>型名（小文字）を列挙へ。未知の値は <see cref="EnumAttributeType.Text"/> 扱い。</summary>
		public static EnumAttributeType Parse(string? name) => name switch
		{
			Int     => EnumAttributeType.Int,
			Enum    => EnumAttributeType.Enum,
			Bool    => EnumAttributeType.Bool,
			Date    => EnumAttributeType.Date,
			Decimal => EnumAttributeType.Decimal,
			_       => EnumAttributeType.Text,
		};

		/// <summary>列挙を DB/JSON 上の型名（小文字）へ。</summary>
		public static string ToName(EnumAttributeType type) => type switch
		{
			EnumAttributeType.Int     => Int,
			EnumAttributeType.Enum    => Enum,
			EnumAttributeType.Bool    => Bool,
			EnumAttributeType.Date    => Date,
			EnumAttributeType.Decimal => Decimal,
			_                         => Text,
		};

		/// <summary>数値として比較する型か（<c>int</c>/<c>decimal</c>）。</summary>
		public static bool IsNumeric(EnumAttributeType type)
			=> type is EnumAttributeType.Int or EnumAttributeType.Decimal;
	}
}
