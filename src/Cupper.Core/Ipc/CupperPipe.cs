using System;
using System.Collections.Generic;

namespace Cupper.Core.Ipc
{
	/// <summary>
	/// ローカル IPC（名前付きパイプ）の共有定義。
	/// .NET の名前付きパイプはクロスプラットフォームで、Windows では名前付きパイプ、
	/// Linux/macOS では Unix ドメインソケットにマップされる（TCP を開かずローカル限定＝セキュア）。
	/// </summary>
	public static class CupperPipe
	{
		/// <summary>CupperStorm のコマンド受信パイプ基本名（Pro と共有の契約値）。</summary>
		public const string StormCommandPipe = "cupper.storm.cmd";

		/// <summary>旧 2.x の CupperService のコマンド受信パイプ基本名。更新時に旧版を停止するインストーラーとの契約値として残す。</summary>
		public const string ReceiveServicePipe = "cupper.service.cmd";

		/// <summary>
		/// パイプ名サフィックスの環境変数名。設定時は「基本名.サフィックス」を使用する。
		/// 稼働中の実運用プロセス（CupperStorm 等）と衝突させずに、隔離環境で
		/// CupperStorm＋CLI を起動する用途（開発・スモークテスト）。未設定なら既定名（Storm は配置先ごとの名前）。
		/// </summary>
		public const string PipeSuffixEnvVar = "CUPPER_PIPE_SUFFIX";

		private static string? _stormRoot;

		/// <summary>
		/// 接続先（待ち受ける側では自分）の CupperStorm の <c>$ROOT</c>。既定は <see cref="CupperHome.Root"/>。
		/// 配置先が異なる操作側（トレイ・CLI）は <see cref="StormInstallation.SelectRoot"/> で設定する。null で既定に戻す。
		/// </summary>
		[System.Diagnostics.CodeAnalysis.AllowNull]
		public static string StormRoot
		{
			get => _stormRoot ?? CupperHome.Root;
			set => _stormRoot = value;
		}

		/// <summary>
		/// CupperStorm コマンドパイプの解決名。別の配置先（Standard と Free など）へ操作が届かないよう、
		/// <see cref="StormRoot"/> のハッシュを付ける。<see cref="PipeSuffixEnvVar"/> の設定時は「基本名.サフィックス」。
		/// </summary>
		public static string StormCommandPipeName => HasSuffix
			? WithSuffix(StormCommandPipe)
			: $"{StormCommandPipe}.{CupperSingleInstance.HashPath(StormRoot)}";

		/// <summary>トレイの二重起動防止に使う名前。操作対象の配置先が変わっても同じ名前にする。</summary>
		public static string TrayGuardName => WithSuffix(StormCommandPipe) + ".tray";

		/// <summary>隔離用のサフィックスが設定されているか。</summary>
		internal static bool HasSuffix => !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(PipeSuffixEnvVar));

		/// <summary>旧 CupperService コマンドパイプの解決名（<see cref="PipeSuffixEnvVar"/> を反映）。</summary>
		public static string ReceiveServicePipeName => WithSuffix(UserPipe());

		private static string UserPipe()
		{
			if (!OperatingSystem.IsWindows()) return ReceiveServicePipe;
			using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
			var sid = identity.User ?? throw new UnauthorizedAccessException("ユーザーを識別できません。");
			return $"{ReceiveServicePipe}.{sid.Value}";
		}

		/// <summary>基本名に環境変数のサフィックスを付与する（未設定・空白なら基本名のまま）。</summary>
		private static string WithSuffix(string baseName)
		{
			var suffix = Environment.GetEnvironmentVariable(PipeSuffixEnvVar);
			return string.IsNullOrWhiteSpace(suffix) ? baseName : $"{baseName}.{suffix.Trim()}";
		}
	}

	/// <summary>CLI → サーバへのコマンド要求（1行 JSON）。</summary>
	public sealed class PipeRequest
	{
		/// <summary>コマンド名（例: ping / status / tasks）。</summary>
		public string Cmd { get; set; } = string.Empty;

		/// <summary>コマンド引数（任意）。</summary>
		public Dictionary<string, object>? Args { get; set; }
	}

	/// <summary>サーバ → CLI への応答（1行 JSON）。</summary>
	public sealed class PipeResponse
	{
		/// <summary>処理成否。</summary>
		public bool Ok { get; set; }

		/// <summary>結果データ（成功時・任意）。</summary>
		public object? Data { get; set; }

		/// <summary>エラーメッセージ（失敗時）。</summary>
		public string? Error { get; set; }

		public static PipeResponse Success(object? data = null) => new PipeResponse { Ok = true, Data = data };
		public static PipeResponse Failure(string error) => new PipeResponse { Ok = false, Error = error };
	}
}
