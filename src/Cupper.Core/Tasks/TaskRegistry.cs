using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;

namespace Cupper.Core.Tasks
{
	/// <summary>
	/// 稼働中の CupperTask / CupperProcessor を一元管理するレジストリ。
	/// 将来の CupperMail「プロセッサモニタ／タスクモニタ」が、CupperService 経由で
	/// <see cref="SnapshotAll"/> を取得して処理状況（キュー深さ・状態・直近エラー）を表示する。
	/// </summary>
	public sealed class TaskRegistry
	{
		/// <summary>既定の共有レジストリ。</summary>
		public static TaskRegistry Default { get; } = new TaskRegistry();

		private readonly ConcurrentDictionary<Guid, CupperTask> _tasks = new ConcurrentDictionary<Guid, CupperTask>();

		/// <summary>いずれかのタスク/プロセッサで失敗が起きたときに発火する集約イベント。</summary>
		public event Action<TaskFailure>? AnyFailed;

		/// <summary>タスク/プロセッサを登録する（通常は Start 時に自動登録）。</summary>
		public void Register(CupperTask task)
		{
			if (_tasks.TryAdd(task.Id, task))
			{
				task.Failed += OnAnyFailed;
			}
		}

		/// <summary>登録解除する（通常は Dispose 時に自動解除）。</summary>
		public void Unregister(CupperTask task)
		{
			if (_tasks.TryRemove(task.Id, out _))
			{
				task.Failed -= OnAnyFailed;
			}
		}

		/// <summary>全タスク/プロセッサの現在のスナップショットを返す。</summary>
		public IReadOnlyList<TaskMonitorSnapshot> SnapshotAll()
			=> _tasks.Values.Select(t => t.GetSnapshot()).ToList();

		private void OnAnyFailed(TaskFailure failure) => AnyFailed?.Invoke(failure);
	}
}
