using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Cupper.Core.Tasks
{
	/// <summary>
	/// リソースキーにつき最大 N インスタンスを保持する「プールプロセッサ」マップ。
	/// 例: DB reader = DBパスキーにつき reader 接続を複数本。読み取りを並列化したいときに使う。
	/// 取得はラウンドロビン（プールが上限未満なら新規生成、上限に達したら使い回す）。
	/// </summary>
	/// <typeparam name="TKey">リソースを識別するキー。</typeparam>
	/// <typeparam name="TProc">プロセッサ（CupperTask 派生）の型。</typeparam>
	public sealed class PooledProcessorMap<TKey, TProc> : IAsyncDisposable
		where TKey : notnull
		where TProc : CupperTask
	{
		private sealed class Pool
		{
			public readonly List<TProc> Items = new List<TProc>();
			public int Next;
		}

		private readonly ConcurrentDictionary<TKey, Pool> _pools = new ConcurrentDictionary<TKey, Pool>();
		private readonly int _max;
		private readonly Func<TKey, int, TProc> _factory;
		private readonly object _lock = new object();

		/// <param name="max">キーごとの最大インスタンス数（1 以上）。</param>
		/// <param name="factory">(key, indexInPool) からプロセッサを生成する。</param>
		public PooledProcessorMap(int max, Func<TKey, int, TProc> factory)
		{
			_max = max < 1 ? 1 : max;
			_factory = factory;
		}

		/// <summary>
		/// キーのプールから1つ取得する。上限未満なら新規生成、上限到達後はラウンドロビンで使い回す。
		/// </summary>
		public TProc Acquire(TKey key)
		{
			var pool = _pools.GetOrAdd(key, _ => new Pool());

			lock (_lock)
			{
				if (pool.Items.Count < _max)
				{
					var created = _factory(key, pool.Items.Count);
					pool.Items.Add(created);
					return created;
				}

				var idx = pool.Next % pool.Items.Count;
				pool.Next = (pool.Next + 1) % pool.Items.Count;
				return pool.Items[idx];
			}
		}

		/// <summary>現在生成済みの全インスタンス。</summary>
		public IReadOnlyCollection<TProc> All
		{
			get { lock (_lock) { return _pools.Values.SelectMany(p => p.Items).ToArray(); } }
		}

		/// <summary>全プロセッサを破棄する。</summary>
		public async ValueTask DisposeAsync()
		{
			TProc[] all;
			lock (_lock) { all = _pools.Values.SelectMany(p => p.Items).ToArray(); }

			foreach (var proc in all)
			{
				await proc.DisposeAsync().ConfigureAwait(false);
			}
			_pools.Clear();
		}
	}
}
