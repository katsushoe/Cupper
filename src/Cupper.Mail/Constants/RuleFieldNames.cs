using System.Globalization;

namespace Cupper.Mail.Constants
{
	/// <summary>
	/// ビューフォルダ条件（<c>folder_rules.field</c>）で使う対象フィールド名。
	/// 組み込み（mails 由来）または拡張属性（<c>attr:&lt;attribute_id&gt;</c>）を指す。
	/// </summary>
	public static class RuleFieldNames
	{
		/// <summary>件名（mails.subject）。テキスト。</summary>
		public const string Subject       = "subject";
		/// <summary>差出人（mails.mail_from）。テキスト。</summary>
		public const string From          = "from";
		/// <summary>宛先（mails.mail_to）。テキスト。</summary>
		public const string To            = "to";
		/// <summary>送信日時（mails.sent_date_tick）。日付。</summary>
		public const string Date          = "date";
		/// <summary>既読フラグ（mails.is_read）。真偽。</summary>
		public const string IsRead        = "is_read";
		/// <summary>スター（mails.is_starred）。真偽。</summary>
		public const string IsStarred     = "is_starred";
		/// <summary>添付の有無（attachments の存在）。真偽。</summary>
		public const string HasAttachment = "has_attachment";
		/// <summary>返信済みか（その message_id を参照する送信済みメールの有無）。真偽。</summary>
		public const string Replied       = "replied";

		/// <summary>拡張属性を指す field のプレフィックス（<c>attr:&lt;id&gt;</c>）。</summary>
		public const string AttrPrefix = "attr:";

		/// <summary>field が拡張属性（<c>attr:&lt;id&gt;</c>）なら true ＆ attribute_id を返す。</summary>
		public static bool TryParseAttribute(string field, out long attributeId)
		{
			attributeId = 0;
			if (string.IsNullOrEmpty(field) || !field.StartsWith(AttrPrefix, System.StringComparison.Ordinal))
				return false;
			return long.TryParse(field.AsSpan(AttrPrefix.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out attributeId);
		}

		/// <summary>attribute_id から <c>attr:&lt;id&gt;</c> 形式の field 文字列を作る。</summary>
		public static string ForAttribute(long attributeId) => AttrPrefix + attributeId.ToString(CultureInfo.InvariantCulture);
	}
}
