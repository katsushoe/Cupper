
using System;
using System.Data.Common;

namespace Cupper.Data
{
	/// <summary>
	/// SAVEPOINT によるネストトランザクション。親 <see cref="Transaction"/> と DB 接続を共有する。
	/// 接続の所有権は親にあるため、Commit/Rollback/Dispose で接続を閉じない
	/// （SAVEPOINT の解放・巻き戻しのみを行う）。
	/// </summary>
	public class NestedTransaction : Transaction, Transactional
	{
		private readonly int _level;
		private bool _begun;
		private bool _completed;

		public NestedTransaction(Transaction trans, int level) : base(trans.Connection, beginImmediately: false, ownsConnection: false)
		{
			// ownsConnection: false で親の共有接続を借用する（基底で再 Open / PRAGMA 再適用をしない・閉じない）。
			// beginImmediately: false で基底の仮想呼び出しを避け、_level 初期化後に自分で Begin する
			// （基底コンストラクタから Begin() が呼ばれると _level が常に 0 のまま SAVEPOINT が発行される）。
			_level = level;
			Begin();
		}

		public override void Begin()
		{
			if (_begun) return;
			using var command = CreateCommand();
			command.CommandText = $"SAVEPOINT sp{_level};";
			command.ExecuteNonQuery();
			_begun = true;
		}

		public override void Commit()
		{
			if (!_begun || _completed) return;
			using var command = CreateCommand();
			command.CommandText = $"RELEASE SAVEPOINT sp{_level};";
			command.ExecuteNonQuery();
			_completed = true;
		}

		public override void Rollback()
		{
			if (!_begun || _completed) return;
			using var command = CreateCommand();
			// ROLLBACK TO は SAVEPOINT を残すため、RELEASE で破棄まで行う
			command.CommandText = $"ROLLBACK TO SAVEPOINT sp{_level}; RELEASE SAVEPOINT sp{_level};";
			command.ExecuteNonQuery();
			_completed = true;
		}

		public override void Dispose()
		{
			// 未確定なら SAVEPOINT だけ巻き戻す。接続は親の所有物のため閉じない
			// （base.Dispose() を呼ぶと共有接続ごと破棄され、親トランザクションが巻き添えになる）。
			try
			{
				Rollback();
			}
			catch
			{
				// ロールバックに失敗しても例外は無視する（Transaction.Dispose と同方針）
			}
		}

		public NestedTransaction BeginNestedTransaction()
		{
			return new NestedTransaction(this, _level + 1);
		}
	}
}
