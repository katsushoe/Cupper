namespace Cupper.Mail.Constants
{
	/// <summary>
	/// フォルダ種別。システムフォルダ（inbox/sent/trash/junk/draft）はアカウント作成時にテンプレートから生成され、
	/// 削除不可。view はユーザーが作成する「ビューフォルダ（保存フィルタ）」用。
	/// JSON/DB では小文字文字列（inbox/sent/trash/junk/draft/view）で保持する。
	/// </summary>
	public enum EnumFolderType
	{
		Inbox,
		Sent,
		Trash,
		View,
		// 既存値のシリアライズ互換のため末尾に追加（DB/JSON は文字列保持なので順序は表示以外に影響しない）
		Junk,
		Draft,
	}

	public static class FolderTypeNames
	{
		public const string Inbox = "inbox";
		public const string Sent  = "sent";
		public const string Trash = "trash";
		public const string View  = "view";
		public const string Junk  = "junk";
		public const string Draft = "draft";
	}
}
