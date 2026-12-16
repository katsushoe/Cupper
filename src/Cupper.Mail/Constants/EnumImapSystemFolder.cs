namespace Cupper.Mail.Constants
{
	/// <summary>
	/// IMAP の受信対象を INBOX 以外へ広げる際のシステムフォルダ（複数フォルダ対応・システムフォルダ限定）。
	/// サーバ側の実フォルダ解決は MailKit の特別用途フォルダ（RFC 6154 SPECIAL-USE／Gmail XLIST）に任せ、
	/// 名前ベースの推測はしない。サーバが対応フォルダを持たない場合はそのフォルダだけ受信をスキップする。
	/// </summary>
	public enum EnumImapSystemFolder
	{
		/// <summary>送信済みフォルダ。受信したメールはローカルの is_sent=1 として保存する。</summary>
		Sent = 0,

		/// <summary>ゴミ箱フォルダ。受信したメールはローカルの is_deleted=1 として保存する。</summary>
		Trash = 1,

		/// <summary>迷惑メールフォルダ。受信したメールはローカルの spam_status=2 として保存する。</summary>
		Junk = 2,
	}
}
