using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Imap;
using Cupper.Mail.Services.Pop3;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 保存期限削除の途中で接続が切れたとき、再接続して続きから処理することを、ローカルの簡易サーバーで確認する。
	/// </summary>
	public sealed class RetentionReconnectTests
	{
		private static readonly BaseAccountDTO Account = new BaseAccountDTO { MailAddress = "u@example.com", Password = "dummy" };

		private static Pop3Processor Pop3(FakeMailServer s) => new Pop3Processor(1, Account,
			new Pop3AccountDTO { Pop3Host = "127.0.0.1", Pop3Port = s.Port, Pop3Ssl = EnumSslOption.None })
		{ RetentionReconnectDelay = TimeSpan.FromMilliseconds(5) };

		private static ImapProcessor Imap(FakeMailServer s) => new ImapProcessor(1, Account,
			new ImapAccountDTO { ImapHost = "127.0.0.1", ImapPort = s.Port, ImapSsl = EnumSslOption.None })
		{ RetentionReconnectDelay = TimeSpan.FromMilliseconds(5) };

		/// <summary>保存されたメールの件名を記録する。サーバに残っていないメールの保存（＝消した後の保存）は起きないはず。</summary>
		private static Func<EmailDTO, Task> SaveTo(List<string> saved) => m => { saved.Add(m.Subject); return Task.CompletedTask; };

		/// <summary>命令が n 回目のときだけ切断する。</summary>
		private static Func<string, int, bool> CutAt(string part, params int[] nth)
		{
			int n = 0;
			return (cmd, _) => cmd.Contains(part, StringComparison.Ordinal) && nth.Contains(++n);
		}

		private static CancellationToken Limit() => new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

		[Fact]
		public async Task Pop3_NoCut_DeletesInBatches()
		{
			using var server = new FakePop3Server(120);
			await using var p = Pop3(server);
			var saved = new List<string>();

			(await p.ApplyRetentionAsync(_ => true, SaveTo(saved), Limit())).Should().Be(120);

			server.Mails.Should().BeEmpty();
			saved.Should().HaveCount(120).And.OnlyHaveUniqueItems();
			server.Connections.Should().Be(3); // 50 + 50 + 20
		}

		[Fact]
		public async Task Pop3_CutWhileFetching_ResumesWithoutRefetching()
		{
			using var server = new FakePop3Server(10) { Cut = CutAt("RETR", 5) };
			await using var p = Pop3(server);
			var saved = new List<string>();

			// U10 は対象外＝残る。
			(await p.ApplyRetentionAsync(u => u != "U10", SaveTo(saved), Limit())).Should().Be(9);

			server.Mails.Keys.Should().Equal(10);
			saved.Should().HaveCount(9).And.OnlyHaveUniqueItems();
			server.CountOf("RETR").Should().Be(10); // 9 件＋切断された 1 回
		}

		[Fact]
		public async Task Pop3_MailThatAlwaysCuts_IsSkippedAndOthersAreDeleted()
		{
			using var server = new FakePop3Server(6);
			// U3 の取得だけが必ず切れる（番号は接続ごとにずれるので、残っているメールから求める）。
			server.Cut = (cmd, _) => cmd.StartsWith("RETR ", StringComparison.Ordinal)
				&& server.Mails.Keys.ElementAt(int.Parse(cmd[5..]) - 1) == 3;
			await using var p = Pop3(server);

			(await p.ApplyRetentionAsync(_ => true, SaveTo(new List<string>()), Limit())).Should().Be(5);

			server.Mails.Keys.Should().Equal(3);
		}

		[Fact]
		public async Task Pop3_ServerKeepsCutting_StopsAndKeepsMails()
		{
			using var server = new FakePop3Server(500) { Cut = (cmd, _) => cmd.StartsWith("RETR", StringComparison.Ordinal) };
			await using var p = Pop3(server);
			var saved = new List<string>();

			(await p.ApplyRetentionAsync(_ => true, SaveTo(saved), Limit())).Should().Be(0);

			server.Mails.Should().HaveCount(500);
			saved.Should().BeEmpty();
			server.Connections.Should().Be(3); // 残り全件を試し続けない
		}

		[Fact]
		public async Task Pop3_SaveFails_KeepsThatMailOnServer()
		{
			using var server = new FakePop3Server(4);
			await using var p = Pop3(server);

			(await p.ApplyRetentionAsync(_ => true,
				m => m.Subject == "s2" ? throw new InvalidOperationException("db") : Task.CompletedTask, Limit())).Should().Be(3);

			server.Mails.Keys.Should().Equal(2);
		}

		/// <summary>
		/// 割り込みの本文取得が接続し直すとメッセージ番号がずれる。古い番号のまま続けると別のメールを消してしまう。
		/// </summary>
		[Fact]
		public async Task Pop3_InterruptReconnects_NeverDeletesAnotherMail()
		{
			using var server = new FakePop3Server(6);
			await using var p = Pop3(server);
			var saved = new List<string>();
			Task? first = null, second = null;

			// 1 通目の保存中に本文取得を 2 件割り込ませる。1 件目の取得で切断され、2 件目が接続し直す。
			// その間に別端末が U1 を消したことにして、番号を 1 つずらす。
			bool armed = false;
			server.Cut = (cmd, _) =>
			{
				if (!armed || !cmd.StartsWith("RETR", StringComparison.Ordinal)) return false;
				armed = false;
				server.Mails.Remove(1);
				return true;
			};

			// 対象は U1〜U3 だけ。U4〜U6 は残らなければならない。
			await p.ApplyRetentionAsync(u => u is "U1" or "U2" or "U3", m =>
			{
				saved.Add(m.Subject);
				if (first == null)
				{
					armed = true;
					first = p.FetchBodyAsync("U5", CancellationToken.None);
					second = p.FetchBodyAsync("U6", CancellationToken.None);
				}
				return Task.CompletedTask;
			}, Limit());
			await Task.WhenAll(first!, second!);

			server.Mails.Keys.Should().Equal(4, 5, 6);
			saved.Should().BeEquivalentTo("s1", "s2", "s3");
		}

		[Fact]
		public async Task Imap_CutWhileFetching_ResumesWithoutRefetching()
		{
			using var server = new FakeImapServer(70) { Cut = CutAt("UID FETCH", 60) };
			await using var p = Imap(server);
			var saved = new List<string>();

			(await p.ApplyRetentionAsync(u => u != "INBOX:7:70", SaveTo(saved), Limit())).Should().Be(69);

			server.Mails.Keys.Should().Equal(70);
			saved.Should().HaveCount(69).And.OnlyHaveUniqueItems();
			server.CountOf("UID FETCH").Should().Be(70);
		}

		[Theory]
		[InlineData("UID STORE")]
		[InlineData("UID EXPUNGE")]
		public async Task Imap_CutWhileDeleting_RedoesDeletionWithoutRefetching(string command)
		{
			using var server = new FakeImapServer(5) { Cut = CutAt(command, 1) };
			await using var p = Imap(server);
			var saved = new List<string>();

			(await p.ApplyRetentionAsync(_ => true, SaveTo(saved), Limit())).Should().Be(5);

			server.Mails.Should().BeEmpty();
			saved.Should().HaveCount(5);
		}

		[Fact]
		public async Task Imap_ServerKeepsCutting_StopsAndKeepsMails()
		{
			using var server = new FakeImapServer(500) { Cut = (cmd, _) => cmd.Contains("UID FETCH", StringComparison.Ordinal) };
			await using var p = Imap(server);

			(await p.ApplyRetentionAsync(_ => true, SaveTo(new List<string>()), Limit())).Should().Be(0);

			server.Mails.Should().HaveCount(500);
			server.Connections.Should().Be(3);
		}
	}
}
