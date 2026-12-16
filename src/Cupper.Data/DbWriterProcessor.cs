namespace Cupper.Data
{
	/// <summary>
	/// 全書き込みを単一接続・単一コンシューマで直列化する writer プロセッサ。
	/// SQLite の writer は同時に1つしか持てないため、DB（接続文字列）につき1インスタンスだけ
	/// 生成して全書き込みを集約することで、writer 競合（SQLITE_BUSY）を構造的に排除する。
	/// 読み取りは別接続（<see cref="DbReaderProcessor"/>）で並行に行ってよい。
	/// </summary>
	public sealed class DbWriterProcessor : DbConnectionProcessor
	{
		public DbWriterProcessor(string name, ConnectionProvider provider) : base(name, provider)
		{
		}

		/// <inheritdoc/>
		protected override string Kind => "DbWriter";
	}
}
