namespace Cupper.Mail.Constants
{
	/// <summary>
	/// サーバへのメール保存オプション (account_options.saving_option)
	/// </summary>
	public enum EnumSavingOption
	{
		/// <summary>サーバにメールを残す - 送信日時から指定日数後に削除</summary>
		SaveAndDeleteByDate = 0,

		/// <summary>サーバにメールを残す - 指定した通数だけ残して削除</summary>
		SaveAndDeleteByCount = 1,

		/// <summary>サーバにメールを残す - スターのついたメールのみ残す</summary>
		SaveAndKeepStarred = 2,

		/// <summary>サーバにメールを残さない</summary>
		NoSave = 3,
	}
}
