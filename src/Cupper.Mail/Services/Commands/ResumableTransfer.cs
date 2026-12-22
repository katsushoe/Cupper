using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace Cupper.Mail.Services.Commands
{
	/// <summary>
	/// サーバとの一括処理（受信・先読み・保存期限削除）1 回分の進み具合。
	/// 接続が切れても、再接続後に続きから再開するために使う（POP3/IMAP 共通）。
	/// </summary>
	internal class TransferProgress
	{
		/// <summary>1 件も進まないまま、続けてこの回数切断されたら打ち切る（続きは次回に行う）。</summary>
		internal const int MaxCutsWithoutProgress = 3;

		/// <summary>同じメールの処理中にこの回数切断されたら、そのメールは今回は飛ばす。</summary>
		internal const int MaxCutsPerMail = 2;

		private readonly HashSet<string> _finished = new HashSet<string>(StringComparer.Ordinal);
		private readonly Dictionary<string, int> _cutsByKey = new Dictionary<string, int>(StringComparer.Ordinal);

		/// <summary>今サーバとやり取りしているメール（切断の原因になったメールの特定に使う。無ければ null）。</summary>
		public string? Current { get; set; }

		/// <summary>一度でも接続できたか。最初の接続の失敗は再試行せず呼び出し元へ伝える。</summary>
		public bool HasConnected { get; set; }

		/// <summary>最後に進んでから続けて切断された回数。</summary>
		public int CutsWithoutProgress { get; private set; }

		/// <summary>今回はもう扱わないメールか（処理済み、または飛ばすと決めたもの）。</summary>
		public bool IsFinished(string key) => _finished.Contains(key);

		/// <summary>1 件進んだことを記録する。</summary>
		public void MarkAdvanced() => CutsWithoutProgress = 0;

		/// <summary>処理し終えたメールを記録する。</summary>
		public void MarkFinished(string key)
		{
			_finished.Add(key);
			MarkAdvanced();
		}

		/// <summary>今回は飛ばす（次回に再び対象になる）。</summary>
		public void Skip(string key) => _finished.Add(key);

		/// <summary>切断を記録する。戻り値＝再接続して続けるか。</summary>
		public bool RegisterCut()
		{
			CutsWithoutProgress++;
			if (Current != null)
			{
				_cutsByKey.TryGetValue(Current, out var n);
				_cutsByKey[Current] = ++n;
				if (n >= MaxCutsPerMail) Skip(Current);
			}
			return CutsWithoutProgress < MaxCutsWithoutProgress;
		}
	}

	/// <summary>
	/// 保存期限削除の進み具合。「ローカル保存済み」と「サーバで削除確定」を分けて持ち、
	/// 切断で削除が確定しなかったメールは、本文を取り直さずに削除だけをやり直す。
	/// </summary>
	internal sealed class RetentionProgress : TransferProgress
	{
		/// <summary>この件数ごとにサーバの削除を確定する（切断時のやり直しを小さくする）。</summary>
		internal const int BatchSize = 50;

		private readonly HashSet<string> _saved = new HashSet<string>(StringComparer.Ordinal);

		/// <summary>サーバでの削除を確定した件数。</summary>
		public int Deleted { get; private set; }

		/// <summary>本文を保存済みで、サーバの削除がまだ確定していないメールか。</summary>
		public bool IsSaved(string uid) => _saved.Contains(uid);

		public void MarkSaved(string uid)
		{
			_saved.Add(uid);
			MarkAdvanced();
		}

		/// <summary>サーバでの削除が確定したメールを記録する。</summary>
		public void MarkDeleted(IReadOnlyCollection<string> uids)
		{
			foreach (var uid in uids)
			{
				_saved.Remove(uid);
				MarkFinished(uid);
			}
			Deleted += uids.Count;
		}
	}

	/// <summary>切断されたら再接続して続きから処理する繰り返し（POP3/IMAP 共通）。</summary>
	internal static class ResumableTransfer
	{
		/// <summary>
		/// <paramref name="pass"/>（接続→一覧→未処理分の処理）を、終わるまで繰り返す。
		/// pass は「一覧を取り直してもう一度行う」とき true、終わったとき false を返す。
		/// 最初の接続の失敗・認証の拒否・切断以外の失敗・キャンセルは、そのまま呼び出し元へ伝える。
		/// </summary>
		/// <param name="label">ログの先頭に付ける「[POP3]受信」等の名前（[POP3]/[IMAP4] で始める）。</param>
		/// <param name="isCut">直前の失敗が切断によるものか。</param>
		/// <returns>最後まで処理したら true、切断が続いて打ち切ったら false。</returns>
		public static async Task<bool> RunAsync(
			string label, long accountId, TimeSpan reconnectDelay, TransferProgress progress,
			Func<bool> isCut, Func<Task<bool>> pass, CancellationToken ct)
		{
			while (true)
			{
				ct.ThrowIfCancellationRequested();
				progress.Current = null;
				try
				{
					if (!await pass().ConfigureAwait(false)) return true;
					continue;
				}
				catch (Exception ex) when (progress.HasConnected && isCut()
					&& ex is not OperationCanceledException && ex is not MailKit.Security.AuthenticationException)
				{
					bool retry = progress.RegisterCut();
					CpLog.Warn($"{label}の途中で切断されました(acct={accountId}, uid={progress.Current ?? "-"}): {ex.Message} "
						+ (retry ? "再接続して続けます。" : "切断が続いたため、残りは次回に処理します。"));
					if (!retry) return false;
				}
				await Task.Delay(reconnectDelay * Math.Max(1, progress.CutsWithoutProgress), ct).ConfigureAwait(false);
			}
		}
	}
}
