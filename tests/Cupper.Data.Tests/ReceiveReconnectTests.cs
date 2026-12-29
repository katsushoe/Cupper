using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Cupper.Core;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Imap;
using Cupper.Mail.Services.Pop3;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 受信と本文先読みの途中で接続が切れたとき、再接続して続きから処理すること、
	/// 番号がずれても別のメールと取り違えないことを、ローカルの簡易サーバーで確認する。
	/// </summary>
	public sealed class ReceiveReconnectTests
	{
		private static readonly BaseAccountDTO Account = new BaseAccountDTO { MailAddress = "u@example.com", Password = "dummy" };
		private static readonly ISet<string> None = new HashSet<string>();

		private static Pop3Processor Pop3(FakeMailServer s) => new Pop3Processor(1, Account,
			new Pop3AccountDTO { Pop3Host = "127.0.0.1", Pop3Port = s.Port, Pop3Ssl = EnumSslOption.None })
		{ ReconnectDelay = TimeSpan.FromMilliseconds(5) };

		private static ImapProcessor Imap(FakeMailServer s) => new ImapProcessor(1, Account,
			new ImapAccountDTO { ImapHost = "127.0.0.1", ImapPort = s.Port, ImapSsl = EnumSslOption.None })
		{ ReconnectDelay = TimeSpan.FromMilliseconds(5) };

		/// <summary>受信した「UID=件名」を記録する（取り違えると U3=s4 のようになる）。</summary>
		private static Func<EmailDTO, Task> To(List<string> got) => m => { got.Add($"{m.Pop3Uid}={m.Subject}"); return Task.CompletedTask; };

		private static IEnumerable<string> Expect(string prefix, params int[] n) => n.Select(i => $"{prefix}{i}=s{i}");
		private static IEnumerable<string> Expect(string prefix, int count) => Expect(prefix, Enumerable.Range(1, count).ToArray());

		private static (long, string)[] Targets(string prefix, int count) =>
			Enumerable.Range(1, count).Select(i => ((long)i, prefix + i)).ToArray();

		private static Func<string, int, bool> CutAt(string part, int nth)
		{
			int n = 0;
			return (cmd, _) => cmd.Contains(part, StringComparison.Ordinal) && ++n == nth;
		}

		/// <summary>
		/// 本文取得を 2 件割り込ませる。1 件目で切断され、2 件目が接続し直す。
		/// その間に別端末が U1 を消したことにして、番号を 1 つずらす。
		/// </summary>
		private static Action InterruptWithRenumbering(FakePop3Server server, Pop3Processor p)
		{
			bool armed = false, done = false;
			server.Cut = (cmd, _) =>
			{
				if (!armed || !cmd.StartsWith("RETR", StringComparison.Ordinal)) return false;
				armed = false;
				server.Mails.Remove(1);
				return true;
			};
			return () =>
			{
				if (done) return;
				done = armed = true;
				_ = p.FetchBodyAsync("U5", CancellationToken.None);
				_ = p.FetchBodyAsync("U6", CancellationToken.None);
			};
		}

		[Fact]
		public async Task Pop3Receive_Cut_ResumesAndReceivesEachMailOnce()
		{
			using var server = new FakePop3Server(10) { Cut = CutAt("TOP ", 5) };
			await using var p = Pop3(server);
			var got = new List<string>();

			(await p.ReceiveHeadersAsync(None, None, To(got), "a")).Should().Be(10);

			got.Should().Equal(Expect("U", 10));
			server.Connections.Should().Be(2);
		}

		[Fact]
		public async Task Pop3Receive_InterruptReconnects_KeepsUidAndMailMatched()
		{
			using var server = new FakePop3Server(6);
			await using var p = Pop3(server);
			var interrupt = InterruptWithRenumbering(server, p);
			var got = new List<string>();

			await p.ReceiveHeadersAsync(None, None, m => { To(got)(m); interrupt(); return Task.CompletedTask; }, "a");

			server.Mails.Should().HaveCount(5); // 切断と番号ずれが実際に起きたこと
			got.Should().Equal(Expect("U", 6));
		}

		[Fact]
		public async Task Pop3Receive_ServerKeepsCutting_Stops()
		{
			using var server = new FakePop3Server(300) { Cut = (cmd, _) => cmd.StartsWith("TOP", StringComparison.Ordinal) };
			await using var p = Pop3(server);

			(await p.ReceiveHeadersAsync(None, None, To(new List<string>()), "a")).Should().Be(0);

			server.Connections.Should().Be(3);
		}

		[Fact]
		public async Task Pop3Receive_FirstConnectionFails_Throws()
		{
			var server = new FakePop3Server(1);
			await using var p = Pop3(server);
			server.Dispose();

			var act = () => p.ReceiveHeadersAsync(None, None, To(new List<string>()), "a");

			await act.Should().ThrowAsync<Exception>();
		}

		/// <summary>再接続でパスワードを拒否されたら、繰り返さず認証エラーとして伝える（アカウントロックの防止）。</summary>
		[Fact]
		public async Task Pop3Receive_LoginRejectedOnReconnect_ThrowsWithoutRetry()
		{
			using var server = new FakePop3Server(5) { Cut = CutAt("TOP ", 3), RejectLoginFrom = 2 };
			await using var p = Pop3(server);

			var act = () => p.ReceiveHeadersAsync(None, None, To(new List<string>()), "a");

			await act.Should().ThrowAsync<MailKit.Security.AuthenticationException>();
			server.Connections.Should().Be(2);
		}

		[Fact]
		public async Task Pop3Prefetch_Cut_Resumes()
		{
			using var server = new FakePop3Server(8) { Cut = CutAt("RETR", 4) };
			await using var p = Pop3(server);
			var got = new List<string>();

			(await p.PrefetchBodiesAsync(Targets("U", 8), (id, m) => { got.Add($"U{id}={m.Subject}"); return Task.CompletedTask; }, default)).Should().Be(8);

			got.Should().Equal(Expect("U", 8));
		}

		/// <summary>サーバーに無いメールは飛ばし、1 通につき 1 回だけ警告する（再接続しても重ねない）。</summary>
		[Fact]
		public async Task Pop3Prefetch_MailMissingOnServer_WarnsOncePerMailAndFetchesRest()
		{
			using var server = new FakePop3Server(6) { Cut = CutAt("RETR", 3) };
			server.Mails.Remove(1);
			server.Mails.Remove(4);
			await using var p = Pop3(server);
			var got = new List<string>();
			var warnings = new List<string>();
			Action<CpLog.Level, ConsoleColor, ConsoleColor, string, object?, string, int> capture = (level, _, _, message, _, _, _) =>
			{
				lock (warnings) if (message.Contains("サーバーに見つかりません", StringComparison.Ordinal)) warnings.Add($"{level}:{message}");
			};

			CpLog.AddLogger(capture, "IWDE");
			try
			{
				(await p.PrefetchBodiesAsync(Targets("U", 6), (id, m) => { got.Add($"U{id}={m.Subject}"); return Task.CompletedTask; }, default)).Should().Be(4);
				CpLog.Flush();
			}
			finally { CpLog.RemoveLogger(capture); }

			got.Should().Equal(Expect("U", 2, 3, 5, 6));
			server.Connections.Should().Be(2); // 切断と再接続が実際に起きたこと
			lock (warnings)
			{
				warnings.Should().HaveCount(2).And.OnlyContain(w => w.Contains("[POP3]本文先読み") && w.Contains("acct=1"));
				warnings[0].Should().StartWith($"{CpLog.Level.Warn}:").And.Contain("uid=U1)");
				warnings[1].Should().Contain("uid=U4)");
			}
		}

		[Fact]
		public async Task Pop3Prefetch_InterruptReconnects_KeepsIdAndBodyMatched()
		{
			using var server = new FakePop3Server(6);
			await using var p = Pop3(server);
			var interrupt = InterruptWithRenumbering(server, p);
			var got = new List<string>();

			await p.PrefetchBodiesAsync(Targets("U", 6), (id, m) => { got.Add($"U{id}={m.Subject}"); interrupt(); return Task.CompletedTask; }, default);

			server.Mails.Should().HaveCount(5);
			got.Should().Equal(Expect("U", 6));
		}

		[Fact]
		public async Task ImapReceive_Cut_ResumesAndReceivesEachMailOnce()
		{
			using var server = new FakeImapServer(10) { Cut = CutAt("UID FETCH", 5) };
			await using var p = Imap(server);
			var got = new List<string>();

			(await p.ReceiveHeadersAsync(None, To(got), "a")).Should().Be(10);

			got.Should().Equal(Expect("INBOX:7:", 10));
		}

		[Fact]
		public async Task ImapPrefetch_Cut_Resumes()
		{
			using var server = new FakeImapServer(8) { Cut = CutAt("UID FETCH", 4) };
			await using var p = Imap(server);
			var got = new List<string>();

			(await p.PrefetchBodiesAsync(Targets("INBOX:7:", 8), (id, m) => { got.Add($"U{id}={m.Subject}"); return Task.CompletedTask; }, default)).Should().Be(8);

			got.Should().Equal(Expect("U", 8));
		}

		/// <summary>送信済みの受信中に本文を開くと INBOX に切り替わる。残りの受信を失敗させず、開き直して続ける。</summary>
		[Fact]
		public async Task ImapReceiveSent_InterruptOpensInbox_ContinuesWithRest()
		{
			using var server = new FakeImapServer(5);
			await using var p = Imap(server);
			var got = new List<string>();
			Task<EmailDTO?>? body = null;

			(await p.ReceiveSystemFolderAsync(EnumImapSystemFolder.Sent, None, m =>
			{
				To(got)(m);
				body ??= p.FetchBodyAsync("INBOX:7:2", CancellationToken.None);
				return Task.CompletedTask;
			}, "a")).Should().Be(5);

			(await body!)!.Subject.Should().Be("s2");
			got.Should().Equal(Expect("Sent:7:", 5));
		}
	}
}
