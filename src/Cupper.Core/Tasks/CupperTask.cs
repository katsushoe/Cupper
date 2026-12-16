using System.Collections.Generic;

namespace Cupper.Core.Tasks
{
	/// <summary>
	/// 自前のメッセージループを1本持つアクティブオブジェクトの基底。
	/// 「Cupperタスク」。コマンドキューへコマンドを送る生産者にも、
	/// （派生の <see cref="CupperProcessor{TResource}"/> 経由で）消費者にもなれる。
	/// 1 インスタンス＝1 論理スレッド（単一コンシューマ）を表す。
	///
	/// 失敗は本クラスが責任を持って処理する：<see cref="OnFailure"/> で必ずログを出し、
	/// 上限付きのエラー履歴に積み、<see cref="Failed"/> イベントで（必要に応じて）アプリへ通知する。
	/// </summary>
	public abstract class CupperTask : IAsyncDisposable
	{
		private const int MaxErrorHistory = 50;

		private readonly CancellationTokenSource _stopCts = new CancellationTokenSource();
		private readonly object _errLock = new object();
		private readonly LinkedList<TaskFailure> _errors = new LinkedList<TaskFailure>();
		private Task? _loop;
		private long _processedCount;
		private long _failedCount;

		/// <summary>インスタンス識別子。</summary>
		public Guid Id { get; } = Guid.NewGuid();

		/// <summary>表示名。</summary>
		public string Name { get; }

		/// <summary>現在の状態。</summary>
		public CupperTaskState State { get; protected set; } = CupperTaskState.Created;

		/// <summary>未処理のキュー残件数（プロセッサ以外は 0）。モニタ/`cupper tasks list` 用。</summary>
		public virtual int PendingCount => 0;

		/// <summary>停止トークン。ループ内の待機・処理はこれを尊重する。</summary>
		protected CancellationToken StopToken => _stopCts.Token;

		/// <summary>モニタ表示用の種別。</summary>
		protected virtual string Kind => "Task";

		/// <summary>コマンド失敗時に発火する。アプリ/UI は必要に応じて購読する（任意）。</summary>
		public event Action<TaskFailure>? Failed;

		protected CupperTask(string name)
		{
			Name = name;
		}

		/// <summary>メッセージループを開始する（多重開始は無視）。</summary>
		public void Start()
		{
			if (_loop != null) return;

			State = CupperTaskState.Running;
			TaskRegistry.Default.Register(this);
			_loop = Task.Run(SafeRunAsync);
		}

		private async Task SafeRunAsync()
		{
			try
			{
				await RunLoopAsync().ConfigureAwait(false);
				State = CupperTaskState.Stopped;
			}
			catch (OperationCanceledException)
			{
				State = CupperTaskState.Stopped;
			}
			catch (Exception ex)
			{
				OnFailure("<loop>", ex);
				State = CupperTaskState.Faulted;
			}
		}

		/// <summary>メッセージループ本体。派生で実装する。</summary>
		protected abstract Task RunLoopAsync();

		/// <summary>コマンドを1件処理し終えたときに呼ぶ（モニタの処理数カウント用）。</summary>
		protected void OnCommandProcessed() => Interlocked.Increment(ref _processedCount);

		/// <summary>
		/// コマンド失敗時の集約処理。履歴へ記録し、必ずログを出し、<see cref="Failed"/> で通知する。
		/// 派生でハンドリングを追加したい場合は override して base を呼ぶ。
		/// </summary>
		protected virtual void OnFailure(string commandName, Exception ex)
		{
			var failure = new TaskFailure(commandName, ex.Message, ex.StackTrace, DateTime.Now);

			lock (_errLock)
			{
				_errors.AddFirst(failure);
				while (_errors.Count > MaxErrorHistory) _errors.RemoveLast();
			}

			Interlocked.Increment(ref _failedCount);
			LogFailure(commandName, ex);
			Failed?.Invoke(failure);
		}

		/// <summary>
		/// <see cref="OnFailure"/> のログ出力部分。既定はスタックトレース付きのエラーログ。
		/// 履歴・失敗数・<see cref="Failed"/> 通知は変えずに、ログの粒度だけを変えたい派生が override する
		/// （例: 設定を直すまで毎回同じになる認証エラーで、スタックトレースを繰り返さない）。
		/// </summary>
		protected virtual void LogFailure(string commandName, Exception ex)
		{
			CpLog.Err($"[{Name}] コマンド '{commandName}' が失敗しました: {ex.Message}", ex);
		}

		/// <summary>停止を要求する（トークンをキャンセル）。</summary>
		protected void RequestStop()
		{
			State = CupperTaskState.Stopping;
			if (!_stopCts.IsCancellationRequested)
			{
				_stopCts.Cancel();
			}
		}

		/// <summary>現在の処理状況スナップショットを返す。派生で項目を追加する。</summary>
		public virtual TaskMonitorSnapshot GetSnapshot()
		{
			TaskFailure[] recent;
			lock (_errLock) recent = _errors.ToArray();

			return new TaskMonitorSnapshot
			{
				Id = Id,
				Name = Name,
				Kind = Kind,
				State = State,
				ProcessedCount = Interlocked.Read(ref _processedCount),
				FailedCount = Interlocked.Read(ref _failedCount),
				RecentErrors = recent,
				UpdatedAt = DateTime.Now,
			};
		}

		/// <inheritdoc/>
		public virtual async ValueTask DisposeAsync()
		{
			RequestStop();

			if (_loop != null)
			{
				try { await _loop.ConfigureAwait(false); }
				catch { /* 停止時の例外は無視 */ }
			}

			TaskRegistry.Default.Unregister(this);
			State = CupperTaskState.Stopped;
			_stopCts.Dispose();
			GC.SuppressFinalize(this);
		}
	}
}
