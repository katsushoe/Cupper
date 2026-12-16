namespace Cupper.Mail.Constants
{
	/// <summary>
	/// 1アカウントの受信サイクルの結末
	/// </summary>
	public enum EnumReceiveResult
	{
		/// <summary>受信サイクルが正常に完了した</summary>
		Success = 0,

		/// <summary>接続・認証エラー等で受信サイクルが失敗した</summary>
		Failed = 1,

		/// <summary>オフライン等の理由でこのサイクルの受信を行わなかった</summary>
		Skipped = 2,
	}
}
