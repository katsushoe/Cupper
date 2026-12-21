using System;
using System.Collections.Generic;

namespace Cupper.Mail.Services.Commands
{
	/// <summary>
	/// 保存期限削除 1 回分の進み具合。接続が切れても、再接続後に続きから再開するために使う（POP3/IMAP 共通）。
	/// 「ローカル保存済み」と「サーバで削除確定」を分けて持つ。切断で削除が確定しなかったメールは、
	/// 本文を取り直さずに削除だけをやり直す。
	/// </summary>
	internal sealed class RetentionProgress
	{
		/// <summary>この件数ごとにサーバの削除を確定する（切断時のやり直しを小さくする）。</summary>
		internal const int BatchSize = 50;

		/// <summary>1 件も進まないまま、続けてこの回数切断されたら打ち切る（続きは次回の受信で行う）。</summary>
		internal const int MaxCutsWithoutProgress = 3;

		/// <summary>同じメールの処理中にこの回数切断されたら、そのメールは今回は飛ばす。</summary>
		internal const int MaxCutsPerMail = 2;

		private readonly HashSet<string> _saved = new HashSet<string>(StringComparer.Ordinal);
		private readonly HashSet<string> _finished = new HashSet<string>(StringComparer.Ordinal);
		private readonly Dictionary<string, int> _cutsByUid = new Dictionary<string, int>(StringComparer.Ordinal);

		/// <summary>サーバでの削除を確定した件数。</summary>
		public int Deleted { get; private set; }

		/// <summary>最後に進んでから続けて切断された回数。</summary>
		public int CutsWithoutProgress { get; private set; }

		/// <summary>本文を保存済みで、サーバの削除がまだ確定していないメールか。</summary>
		public bool IsSaved(string uid) => _saved.Contains(uid);

		/// <summary>今回はもう扱わないメールか（削除確定済み、または飛ばすと決めたもの）。</summary>
		public bool IsFinished(string uid) => _finished.Contains(uid);

		public void MarkSaved(string uid)
		{
			_saved.Add(uid);
			CutsWithoutProgress = 0;
		}

		/// <summary>今回は飛ばす（次回の受信で再び対象になる）。</summary>
		public void Skip(string uid) => _finished.Add(uid);

		/// <summary>サーバでの削除が確定したメールを記録する。</summary>
		public void MarkDeleted(IReadOnlyCollection<string> uids)
		{
			if (uids.Count == 0) return;
			foreach (var uid in uids)
			{
				_saved.Remove(uid);
				_finished.Add(uid);
			}
			Deleted += uids.Count;
			CutsWithoutProgress = 0;
		}

		/// <summary>切断を記録する。<paramref name="uid"/> は処理中だったメール（無ければ null）。戻り値＝再接続して続けるか。</summary>
		public bool RegisterCut(string? uid)
		{
			CutsWithoutProgress++;
			if (uid != null)
			{
				_cutsByUid.TryGetValue(uid, out var n);
				_cutsByUid[uid] = ++n;
				if (n >= MaxCutsPerMail) Skip(uid);
			}
			return CutsWithoutProgress < MaxCutsWithoutProgress;
		}
	}
}
