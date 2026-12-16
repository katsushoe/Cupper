namespace Cupper.Http
{
	/// <summary>
	/// HTTP サーバの抽象。
	/// </summary>
	public interface IHttpServer
	{
		/// <summary>Web ルート（静的配信ディレクトリ）。</summary>
		string WebRoot { get; }

		/// <summary>待ち受けポート番号。</summary>
		int Port { get; }

		/// <summary>待ち受けを開始する。</summary>
		Task<bool> StartAsync(CancellationToken cancellationToken = default);

		/// <summary>待ち受けを停止する。</summary>
		Task StopAsync(CancellationToken cancellationToken = default);
	}
}
