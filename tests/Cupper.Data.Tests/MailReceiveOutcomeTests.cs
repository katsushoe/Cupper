using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Mail.Constants;
using Cupper.Mail.Events;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using NSubstitute.ExceptionExtensions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 受信サイクルの結末通知（<see cref="MailReader.ReceiveOutcome"/>）の検証。
	/// 契約は「成功・失敗・スキップを問わず、1サイクルにつきちょうど1回発火する」。
	/// 依頼元は CupperPro `CR-2026-07-29-account-receive-outcome-event.md`。
	///
	/// DB プロセッサ（<see cref="DbWriterProcessor"/> / <see cref="DbReaderProcessor"/>）は具象クラスのため
	/// 一時DB上で実物を組み立て、外部通信だけを <see cref="IPop3Service"/> の代役で差し替える。
	/// ネットワークには一切出ない。
	/// </summary>
	public sealed class MailReceiveOutcomeTests : IAsyncLifetime
	{
		private const string AccountName = "テスト受信";

		private string _root = string.Empty;
		private DbWriterProcessor _writer = null!;
		private DbReaderProcessor _reader = null!;
		private IPop3Service _pop3 = null!;
		private IImapService _imap = null!;
		private IDbAccountOptionsService _dbOptions = null!;
		private IDbSyncLogService _dbSyncLog = null!;
		private IDbMailService _dbMail = null!;
		private IDbAttachmentService _dbAttachment = null!;
		private IDbMailFieldService _dbField = null!;

		public Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			MailDbSchema.Initialize();

			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_writer = new DbWriterProcessor("TestWriter", provider);
			_reader = new DbReaderProcessor("TestReader", provider);

			_dbMail = new DbMailService(provider);
			_dbAttachment = new DbAttachmentService(provider);
			_dbField = new DbMailFieldService(provider);
			_dbOptions = new DbAccountOptionsService(provider);
			_dbSyncLog = new DbSyncLogService(provider);

			_pop3 = Substitute.For<IPop3Service>();
			_imap = Substitute.For<IImapService>();
			return Task.CompletedTask;
		}

		public async Task DisposeAsync()
		{
			await _writer.DisposeAsync();
			await _reader.DisposeAsync();
			SqliteConnection.ClearAllPools();
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		// ───────── MailReader: 1サイクル1回の契約 ─────────

		[Fact]
		public async Task ReceiveOnce_WhenSucceeded_RaisesOutcomeExactlyOnceAsSuccess()
		{
			RequireOnline();
			await using var reader = NewMailReader();
			var outcomes = Subscribe(reader);

			await reader.ReceiveOnceAsync();

			outcomes.Should().HaveCount(1);
			outcomes[0].Result.Should().Be(EnumReceiveResult.Success);
			outcomes[0].Error.Should().BeNull();
			outcomes[0].Account.Should().Be(AccountName);
		}

		[Fact]
		public async Task ReceiveOnce_WhenReceiveThrows_RaisesOutcomeExactlyOnceAsFailedWithReason()
		{
			RequireOnline();
			ReceiveThrows("SSL ハンドシェイクに失敗しました");
			await using var reader = NewMailReader();
			var outcomes = Subscribe(reader);

			await reader.ReceiveOnceAsync();

			outcomes.Should().HaveCount(1);
			outcomes[0].Result.Should().Be(EnumReceiveResult.Failed);
			outcomes[0].Error.Should().Contain("SSL ハンドシェイクに失敗しました",
				"失敗理由をそのままユーザーへ見せられる粒度で載せる契約のため");
		}

		[Fact]
		public async Task ReceiveOnce_WhenReceiveThrows_DoesNotRaiseMailLoadingFinished()
		{
			// MailLoadingFinised は成功パスのみ（既存契約。Pro の受信状況ダイアログが依存）。
			RequireOnline();
			ReceiveThrows("接続できません");
			await using var reader = NewMailReader();
			var finished = 0;
			reader.MailLoadingFinised += (s, e) => Interlocked.Increment(ref finished);

			await reader.ReceiveOnceAsync();

			finished.Should().Be(0);
		}

		[Fact]
		public async Task ReceiveOnce_WhenSucceeded_ReportsSavedCount()
		{
			RequireOnline();
			ReceiveReturnsMails("uid-1", "uid-2");
			await using var reader = NewMailReader();
			var outcomes = Subscribe(reader);

			var saved = await reader.ReceiveOnceAsync();

			saved.Should().Be(2);
			outcomes.Should().HaveCount(1);
			outcomes[0].SavedCount.Should().Be(2);
		}

		[Fact]
		public async Task ReceiveOnce_CalledTwice_RaisesOutcomeOncePerCycle()
		{
			// 連続受信でサイクルをまたいで発火数がずれないこと（依頼書 §4）。
			RequireOnline();
			await using var reader = NewMailReader();
			var outcomes = Subscribe(reader);

			await reader.ReceiveOnceAsync();
			await reader.ReceiveOnceAsync();

			outcomes.Should().HaveCount(2);
			outcomes.Should().OnlyContain(o => o.Result == EnumReceiveResult.Success);
		}

		// ───────── MailReader: 購読側の例外による二重通知の回帰ガード（bfdee99） ─────────

		[Fact]
		public async Task ReceiveOnce_WhenHandlerThrowsOnSuccess_StillRaisesOutcomeOnlyOnce()
		{
			// 成功通知は ReceiveOnceAsync の try 内で行うため、ハンドラが投げると catch へ落ちて
			// Failed が続けて発火していた（修正前）。契約は「1サイクル1回」。
			RequireOnline();
			await using var reader = NewMailReader();
			var outcomes = new List<MailReceiveOutcomeEventArg>();
			reader.ReceiveOutcome += (s, e) =>
			{
				outcomes.Add(e);
				throw new InvalidOperationException("購読側の不具合");
			};

			await reader.ReceiveOnceAsync();

			outcomes.Should().HaveCount(1, "購読側の例外で成功→失敗の二重通知になってはならない");
			outcomes[0].Result.Should().Be(EnumReceiveResult.Success);
		}

		[Fact]
		public async Task ReceiveOnce_WhenHandlerThrowsOnSuccess_RecordsSingleOkSyncLog()
		{
			// 二重通知していた頃は sync_logs に ok と error の2行が入り、cupper sync-log list に現れた。
			RequireOnline();
			await using var reader = NewMailReader();
			reader.ReceiveOutcome += (s, e) => throw new InvalidOperationException("購読側の不具合");

			await reader.ReceiveOnceAsync();
			await FlushWriterAsync();

			var logs = await ReadSyncLogStatusesAsync();
			logs.Should().Equal(new[] { "ok" });
		}

		[Fact]
		public async Task ReceiveOnce_WhenHandlerThrows_DoesNotPropagateToCaller()
		{
			// RunLoopAsync は ReceiveOnceAsync を try なしで await するため、例外を出すと受信タスクごと止まる。
			RequireOnline();
			await using var reader = NewMailReader();
			reader.ReceiveOutcome += (s, e) => throw new InvalidOperationException("購読側の不具合");

			var act = async () => await reader.ReceiveOnceAsync();

			await act.Should().NotThrowAsync();
		}

		// ───────── AccountManager: 再公開とエラー集合 ─────────

		[Fact]
		public async Task AccountManager_WhenAccountFails_RepublishesOutcomeAndRecordsError()
		{
			RequireOnline();
			ReceiveThrows("ホスト名を解決できません");
			await using var manager = await NewStartedManagerAsync();
			var seen = new TaskCompletionSource<MailReceiveOutcomeEventArg>(TaskCreationOptions.RunContinuationsAsynchronously);
			manager.Manager.ReceiveOutcome += (s, e) => seen.TrySetResult(e);

			manager.Manager.StartReceiving();
			var outcome = await WithTimeoutAsync(seen.Task);

			outcome.Result.Should().Be(EnumReceiveResult.Failed);
			outcome.Account.Should().Be(AccountName);
			manager.Manager.ErrorsSnapshot().Should()
				.ContainSingle(x => x.Account == AccountName).Which.Error.Should().Contain("ホスト名を解決できません");
		}

		[Fact]
		public async Task AccountManager_WhenAccountSucceeds_RepublishesOutcomeWithoutError()
		{
			RequireOnline();
			await using var manager = await NewStartedManagerAsync();
			var seen = new TaskCompletionSource<MailReceiveOutcomeEventArg>(TaskCreationOptions.RunContinuationsAsynchronously);
			manager.Manager.ReceiveOutcome += (s, e) => seen.TrySetResult(e);

			manager.Manager.StartReceiving();
			var outcome = await WithTimeoutAsync(seen.Task);

			outcome.Result.Should().Be(EnumReceiveResult.Success);
			manager.Manager.ErrorsSnapshot().Should().BeEmpty("成功したアカウントはエラー集合に載らない");
		}

		// ───────── ヘルパ ─────────

		/// <summary>
		/// この検証はオンライン環境を前提にする。<c>MailReader</c> はオフラインだと受信を試みず
		/// <see cref="EnumReceiveResult.Skipped"/> を返すが、判定は静的な <c>NetworkUtil.IsAvailable()</c> のため
		/// テストから差し替えられない（Skipped 経路は自動テスト対象外）。
		/// </summary>
		private static void RequireOnline()
			=> NetworkUtil.IsAvailable().Should().BeTrue("この検証はオンライン環境を前提とする（オフラインでは受信がスキップされる）");

		private static AccountDTO NewAccount() => new AccountDTO
		{
			ID = 1,
			BaseAccount = new BaseAccountDTO
			{
				AccountType = EnumAccountType.POP3,
				AccountName = AccountName,
				MailAddress = "test@example.com",
			},
		};

		private MailReader NewMailReader() => new MailReader(
			NewAccount(), _pop3, _imap, _dbMail, _dbAttachment, _dbOptions, _dbField, _dbSyncLog, _writer, _reader);

		private static List<MailReceiveOutcomeEventArg> Subscribe(MailReader reader)
		{
			var outcomes = new List<MailReceiveOutcomeEventArg>();
			reader.ReceiveOutcome += (s, e) => outcomes.Add(e);
			return outcomes;
		}

		/// <summary>POP3 受信が例外で終わるようにする（接続不可・認証失敗などの再現）。</summary>
		private void ReceiveThrows(string message)
			=> _pop3.ReceiveMailListAsync(
					Arg.Any<long>(), Arg.Any<BaseAccountDTO>(), Arg.Any<Pop3AccountDTO>(),
					Arg.Any<ISet<string>>(), Arg.Any<ISet<string>>(), Arg.Any<Func<EmailDTO, Task>>())
				.ThrowsAsync(new InvalidOperationException(message));

		/// <summary>POP3 受信が指定 UID のメールを返すようにする（保存経路も実 writer を通る）。</summary>
		private void ReceiveReturnsMails(params string[] uids)
			=> _pop3.ReceiveMailListAsync(
					Arg.Any<long>(), Arg.Any<BaseAccountDTO>(), Arg.Any<Pop3AccountDTO>(),
					Arg.Any<ISet<string>>(), Arg.Any<ISet<string>>(), Arg.Any<Func<EmailDTO, Task>>())
				.Returns(async call =>
				{
					var onReceived = call.Arg<Func<EmailDTO, Task>>();
					foreach (var uid in uids)
						await onReceived(NewMail(uid));
					return uids.Length;
				});

		private static EmailDTO NewMail(string uid) => new EmailDTO
		{
			AccountType = EnumAccountType.POP3,
			AccountID = 1,
			MessageId = $"<{uid}@example.com>",
			Pop3Uid = uid,
			BodyFetched = true,
			Subject = "件名",
			TextBody = "本文",
		};

		/// <summary>writer は投げっぱなし（Post）なので、書き込み結果を読む前にバリア同期する。</summary>
		private Task<bool> FlushWriterAsync()
			=> _writer.Enqueue("TestFlushBarrier", (res, ct) => Task.FromResult(true));

		private async Task<List<string>> ReadSyncLogStatusesAsync()
		{
			using var conn = new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));
			using var cmd = conn.CreateCommand();
			cmd.CommandText = @"SELECT ""status"" FROM ""sync_logs"" ORDER BY ""ID"" ASC;";
			var list = new List<string>();
			await using var r = await cmd.ExecuteReaderAsync();
			while (await r.ReadAsync())
				list.Add(r.IsDBNull(0) ? string.Empty : r.GetString(0));
			return list;
		}

		private static async Task<T> WithTimeoutAsync<T>(Task<T> task)
		{
			// 受信タスクは Start 直後に1サイクル走る。無期限待ちでハングさせない。
			var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(30)));
			completed.Should().BeSameAs(task, "受信サイクルの結末通知が届かなかった");
			return await task;
		}

		/// <summary>アカウント1件を DB へ入れて読み込み済みにした <see cref="AccountManager"/> を作る。</summary>
		private async Task<StartedManager> NewStartedManagerAsync()
		{
			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			var dbAccount = new DbAccountService(provider);
			var dbFolder = new DbFolderService(provider);
			var readerPool = new Cupper.Core.Tasks.PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReader[{key}:{index}]", provider));

			using (var conn = new OpenedConnection(provider.GetConnection()))
			{
				await dbAccount.InsertAsync(conn, NewAccount());

				var manager = new AccountManager(
					dbAccount, _dbOptions, dbFolder, _writer, _pop3, _imap,
					_dbMail, _dbAttachment, _dbField, _dbSyncLog, readerPool);
				await manager.ReloadAsync(conn);
				return new StartedManager(manager, readerPool);
			}
		}

		/// <summary>テスト終了時に受信タスクと reader プールを確実に止めるための入れ物。</summary>
		private sealed class StartedManager : IAsyncDisposable
		{
			public AccountManager Manager { get; }
			private readonly Cupper.Core.Tasks.PooledProcessorMap<string, DbReaderProcessor> _pool;

			public StartedManager(AccountManager manager, Cupper.Core.Tasks.PooledProcessorMap<string, DbReaderProcessor> pool)
			{
				Manager = manager;
				_pool = pool;
			}

			public async ValueTask DisposeAsync()
			{
				await Manager.StopReceiving();
				await _pool.DisposeAsync();
			}
		}
	}
}
