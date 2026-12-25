using System;
using System.Data.Common;

namespace Cupper.Data
{

	public class Transaction : OpenedConnection, Transactional
	{
		private bool _begin_called = false;

		/// <summary>新規接続を所有するトランザクション（接続を開き、Commit/Rollback/Dispose で閉じる）。</summary>
		public Transaction(DbConnection connection) : this(connection, beginImmediately: true, ownsConnection: true)
		{
		}

		// コンストラクタから仮想メソッド Begin() を呼ぶと、派生クラス（NestedTransaction 等）では
		// 派生側フィールドの初期化前に override が実行されてしまう。派生クラスは
		// beginImmediately: false でこのコンストラクタを呼び、自分の初期化後に Begin() すること。
		// ownsConnection: false は既に開いている共有接続を借用する（開かない・閉じない）。
		internal Transaction(DbConnection connection, bool beginImmediately, bool ownsConnection) : base(connection, ownsConnection)
		{
			if (!beginImmediately) return;
			try
			{
				Begin();
			}
			catch
			{
				// 書き込みロックを取れずに失敗したとき、所有する接続を開いたまま残さない（借用接続は閉じない）。
				base.Dispose();
				throw;
			}
		}

		public virtual void Begin()
		{
			if (_begin_called) return; // すでにトランザクションが開始されている場合は再度開始しない
			using var command = CreateCommand();
			// 書き込みロックを最初に取る。遅延開始（BEGIN TRANSACTION）だと、検索と書き込みの間に別プロセスが
			// コミットしたとき SQLITE_BUSY_SNAPSHOT になり、待っても成功しない（2026-12-25 のメール保存失敗）。
			command.CommandText = "BEGIN IMMEDIATE;";
			command.ExecuteNonQuery();
			_begin_called = true;
		}

		public virtual void Commit()
		{
			if (!IsOpen) return; // すでにクローズされている場合はコミット不要
			if (!_begin_called) return; // トランザクションが開始されていない場合はコミット不要

			using var command = CreateCommand();
			command.CommandText = "COMMIT;";
			command.ExecuteNonQuery();
			Close();
		}

		public virtual void Rollback()
		{
			if (!IsOpen) return; // すでにクローズされている場合はロールバック不要
			if (!_begin_called) return; // トランザクションが開始されていない場合はロールバック不要

			using var command = CreateCommand();
			command.CommandText = "ROLLBACK;";
			command.ExecuteNonQuery();
			Close();
		}

		public override void Dispose()
		{
			try
			{
				Rollback();
			}
			catch
			{
				// ロールバックに失敗しても例外は無視する
			}
			finally
			{
				base.Dispose();
			}
		}
		public NestedTransaction BeginNestedTransaction(int level = 0)
		{
			return new NestedTransaction(this, level);
		}
	}
}
