using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Cupper.App;
using Cupper.Core;
using Cupper.Core.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services;
using Cupper.Mail.Services.Smtp;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using NSubstitute;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="CupperFacade.PrefetchListBodiesAsync"/> が、取得した本文の保存を終えてから完了することの検証
	/// （CR-2026-12-26-spam-check-after-body-fetch）。実 DB・実 writer を使い、サーバーからの取得だけを代役にする。
	/// </summary>
	public sealed class PrefetchListBodiesTests : IAsyncLifetime
	{
		private string _root = string.Empty;
		private HeldMailDb _heldDb = null!;
		private DbWriterProcessor _dbWriter = null!;
		private PooledProcessorMap<string, DbReaderProcessor> _dbReaderPool = null!;
		private IPop3Service _pop3 = null!;
		private IImapService _imap = null!;
		private CupperFacade _facade = null!;
		private DbMailService _dbMail = null!;
		private DbAccountService _dbAccount = null!;
		private AccountManager _accounts = null!;

		public Task InitializeAsync()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			CupperHome.SetRoot(_root);
			_heldDb = new HeldMailDb();
			MailDbSchema.Initialize();
			CryptoUtil.Init(Path.Combine(_root, "key.dat"));

			var provider = new ConnectionProvider(MailDbConnection.ConnectionString);
			_dbWriter = new DbWriterProcessor("TestWriter", provider);
			_dbReaderPool = new PooledProcessorMap<string, DbReaderProcessor>(
				max: 1, factory: (key, index) => new DbReaderProcessor($"TestReaderPool[{key}:{index}]", provider));

			_dbAccount = new DbAccountService(provider);
			_dbMail = new DbMailService(provider);
			var dbAttachment = new DbAttachmentService(provider);
			var dbOptions = new DbAccountOptionsService(provider);
			var dbField = new DbMailFieldService(provider);
			var dbSyncLog = new DbSyncLogService(provider);
			var dbFolder = new DbFolderService(provider);

			_pop3 = Substitute.For<IPop3Service>();
			_imap = Substitute.For<IImapService>();
			_pop3.GetProcessors().Returns(Array.Empty<CupperTask>());
			_imap.GetProcessors().Returns(Array.Empty<CupperTask>());
			var smtp = Substitute.For<ISmtpService>();

			_accounts = new AccountManager(
				_dbAccount, dbOptions, dbFolder, _dbWriter, _pop3, _imap,
				_dbMail, dbAttachment, dbField, dbSyncLog, _dbReaderPool);
			_facade = new CupperFacade(
				_accounts, _dbMail, dbAttachment, dbField, dbOptions, new DbAllowedDomainService(provider),
				new NullDomainReputationService(), _pop3, _imap, dbFolder, new DbFolderRuleService(provider),
				new DbMailAttributeService(provider), _dbWriter, dbSyncLog, smtp, new SmtpSendProcessor(smtp));
			return Task.CompletedTask;
		}

		public async Task DisposeAsync()
		{
			await _dbWriter.DisposeAsync();
			await _dbReaderPool.DisposeAsync();
			_heldDb.Dispose();
			try
			{
				foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
					File.SetAttributes(f, FileAttributes.Normal); // 鍵ファイルは読み取り専用
				Directory.Delete(_root, recursive: true);
			}
			catch
			{
				// 一時領域のため無視
			}
		}

		private static OpenedConnection Open() =>
			new OpenedConnection(new SqliteConnection(MailDbConnection.ConnectionString));

		private async Task<(long AccountId, long MailId)> SetUpHeaderOnlyMailAsync(EnumAccountType type)
		{
			using var conn = Open();
			var accountId = await _dbAccount.InsertAsync(conn, new AccountDTO
			{
				BaseAccount = new BaseAccountDTO
				{
					AccountType = type, AccountName = "テスト", MailAddress = "a@example.com", Password = "p@ssw0rd",
				},
			});
			await _accounts.ReloadAsync(conn);
			var mailId = await _dbMail.InsertAsync(conn, new EmailDTO
			{
				AccountType = type, AccountID = accountId, Subject = "件名", Pop3Uid = "U1", BodyFetched = false,
			});
			return (accountId, mailId);
		}

		/// <summary>サーバーからの取得の代役。全対象の本文を渡した後に <paramref name="after"/> を実行する。</summary>
		private void FetchReturnsBodies(Action? after = null)
		{
			async Task<int> Fetch(IReadOnlyList<(long Id, string Uid)> targets, Func<long, EmailDTO, Task> onFetched)
			{
				foreach (var t in targets) await onFetched(t.Id, new EmailDTO { TextBody = "本文テキスト", BodyFetched = true });
				after?.Invoke();
				return targets.Count;
			}
			_pop3.PrefetchMailBodiesAsync(default, default!, default!, default!, default!, default).ReturnsForAnyArgs(
				c => Fetch(c.ArgAt<IReadOnlyList<(long Id, string Uid)>>(3), c.ArgAt<Func<long, EmailDTO, Task>>(4)));
			_imap.PrefetchMailBodiesAsync(default, default!, default!, default!, default!, default).ReturnsForAnyArgs(
				c => Fetch(c.ArgAt<IReadOnlyList<(long Id, string Uid)>>(3), c.ArgAt<Func<long, EmailDTO, Task>>(4)));
		}

		/// <summary>解放するまで writer を止め、本文の保存を待たせる。</summary>
		private TaskCompletionSource<bool> BlockWriter()
		{
			var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			_ = _dbWriter.Enqueue("TestGate", (_, ct) => gate.Task.WaitAsync(ct)); // 検証に失敗しても、writer の停止で抜けられるようにする
			return gate;
		}

		private async Task<EmailDTO> ReadMailAsync(long mailId)
		{
			using var conn = Open();
			return (await _dbMail.GetByIdAsync(conn, (int)mailId))!;
		}

		[Theory]
		[InlineData(EnumAccountType.POP3)]
		[InlineData(EnumAccountType.IMAP)]
		public async Task Prefetch_CompletesOnlyAfterBodiesAreSaved(EnumAccountType type)
		{
			var (accountId, mailId) = await SetUpHeaderOnlyMailAsync(type);
			var fetched = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
			FetchReturnsBodies(after: () => fetched.TrySetResult(true));
			var gate = BlockWriter();

			var prefetch = _facade.PrefetchListBodiesAsync(type, accountId);
			await fetched.Task.WaitAsync(TimeSpan.FromSeconds(30));
			await Task.Delay(200);
			prefetch.IsCompleted.Should().BeFalse("本文の保存がまだ終わっていないため");

			gate.SetResult(true);
			await prefetch.WaitAsync(TimeSpan.FromSeconds(30));

			var saved = await ReadMailAsync(mailId);
			saved.BodyFetched.Should().BeTrue();
			saved.TextBody.Should().Be("本文テキスト");
		}

		[Fact]
		public async Task Prefetch_Canceled_StillSavesFetchedBodiesBeforeEnding()
		{
			var (accountId, mailId) = await SetUpHeaderOnlyMailAsync(EnumAccountType.POP3);
			using var cts = new CancellationTokenSource();
			FetchReturnsBodies(after: () =>
			{
				cts.Cancel();
				cts.Token.ThrowIfCancellationRequested();
			});

			var act = () => _facade.PrefetchListBodiesAsync(EnumAccountType.POP3, accountId, cancellationToken: cts.Token);

			await act.Should().ThrowAsync<OperationCanceledException>();
			(await ReadMailAsync(mailId)).BodyFetched.Should().BeTrue("取得済みの本文は中断しても保存する");
		}

		[Fact]
		public async Task Prefetch_WhenSaveFails_CompletesWithoutThrowing()
		{
			var (accountId, mailId) = await SetUpHeaderOnlyMailAsync(EnumAccountType.POP3);
			FetchReturnsBodies();
			using (var conn = Open())
			using (var cmd = conn.CreateCommand())
			{
				cmd.CommandText = "CREATE TRIGGER fail_body BEFORE UPDATE ON mails BEGIN SELECT RAISE(ABORT, 'test'); END;";
				cmd.ExecuteNonQuery();
			}

			await _facade.PrefetchListBodiesAsync(EnumAccountType.POP3, accountId);

			(await ReadMailAsync(mailId)).BodyFetched.Should().BeFalse("保存できなかったメールは未取得のまま残る");
		}
	}
}
