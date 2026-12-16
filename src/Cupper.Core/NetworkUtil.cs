using System;
using System.Net.NetworkInformation;

namespace Cupper.Core
{
	/// <summary>
	/// ネットワーク接続状態の確認と監視を行うユーティリティ。
	/// </summary>
	public static class NetworkUtil
	{
		/// <summary>
		/// ネットワーク利用可否が変化したときに発火する。引数 bool は利用可能なら true。
		/// </summary>
		public static event EventHandler<bool> AvailabilityChanged = delegate { };

		private static bool _monitoring = false;

		/// <summary>
		/// 現在ネットワークが利用可能かどうかを返す。
		/// </summary>
		public static bool IsAvailable()
		{
			return NetworkInterface.GetIsNetworkAvailable();
		}

		/// <summary>
		/// ネットワーク状態変化の監視を開始する。アプリ起動時に一度だけ呼ぶ。
		/// </summary>
		public static void StartMonitoring()
		{
			if (_monitoring) return;
			_monitoring = true;

			NetworkChange.NetworkAvailabilityChanged += (s, e) =>
			{
				CpLog.Info($"ネットワーク状態が変化しました: {(e.IsAvailable ? "オンライン" : "オフライン")}");
				AvailabilityChanged(null, e.IsAvailable);
			};
		}
	}
}
