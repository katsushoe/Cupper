namespace Cupper.Mail.Models
{
	public record AccountOptionsDTO
	{
		public long ID { get; set; }
		public long AccountId { get; set; }
		public int SavingOption { get; set; }
		public int MailSavingDays { get; set; }
		public int MailSavingMails { get; set; }
		public string MailFormat { get; set; } = string.Empty;
		public string Signature { get; set; } = string.Empty;

		/// <summary>
		/// メール表示（閲覧）時のフォーマット。"text"（テキスト形式）または "html"（HTML形式）。
		/// 既定は "text"。
		/// </summary>
		public string ViewFormat { get; set; } = "text";

		/// <summary>
		/// メール詳細画面のヘッダーに表示する項目（カンマ区切り）。
		/// 値: "subject"（件名）/"from"（送信元）/"to"（宛先）/"date"（日時）。
		/// 既定は全項目。非表示にした分だけ本文表示領域が広がる。
		/// </summary>
		public string DetailHeaderFields { get; set; } = "subject,from,to,date";

		/// <summary>
		/// メール一覧（件名一覧）に表示するカラム（カンマ区切り・表示順）。
		/// 値: "starred"（スター）/"id"/"subject"/"from"/"to"/"date"。
		/// 既定は ID 列を含めない（必要なら設定で追加）。
		/// </summary>
		public string ListColumns { get; set; } = "starred,subject,from,to,date";

		/// <summary>
		/// 迷惑メール（spam_status=2）の保持日数。<b>0=自動削除しない</b>。
		/// N&gt;0 なら受信日時から N 日経過した迷惑メールを自動削除する。
		/// </summary>
		public int JunkRetentionDays { get; set; }
	}
}