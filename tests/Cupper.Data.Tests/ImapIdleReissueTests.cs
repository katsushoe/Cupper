using System;
using System.Threading.Tasks;
using Cupper.Mail.Constants;
using Cupper.Mail.Models;
using Cupper.Mail.Services.Imap;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// IDLE の再発行の検証（ローカルの <see cref="FakeImapServer"/> を使う）。
	/// 無通信の接続が途中で切られる環境では、再発行（DONE）のときに初めて切断が分かる。
	/// </summary>
	public sealed class ImapIdleReissueTests
	{
		private static ImapIdleWatcher Watcher(FakeMailServer s, int reissueMs, int minMs) => new ImapIdleWatcher(
			1, new BaseAccountDTO { MailAddress = "a@example.com", Password = "x" },
			new ImapAccountDTO { ImapHost = "127.0.0.1", ImapPort = s.Port, ImapSsl = EnumSslOption.None }, () => { },
			TimeSpan.FromMilliseconds(reissueMs), TimeSpan.FromMilliseconds(minMs), TimeSpan.FromMilliseconds(5));

		private static async Task UntilAsync(Func<bool> condition)
		{
			var deadline = DateTime.UtcNow.AddSeconds(30);
			while (!condition())
			{
				DateTime.UtcNow.Should().BeBefore(deadline, "期待した状態に規定時間内にならなかった");
				await Task.Delay(10);
			}
		}

		[Fact]
		public async Task DefaultInterval_IsWellBelowTheObservedDisconnect()
		{
			await using var watcher = new ImapIdleWatcher(1, new BaseAccountDTO(), new ImapAccountDTO(), () => { });
			watcher.ReissueInterval.Should().BeLessThanOrEqualTo(TimeSpan.FromMinutes(10));
		}

		[Fact]
		public async Task Reissue_WhenConnectionIsAlive_KeepsConnectionAndInterval()
		{
			using var server = new FakeImapServer(1) { SupportsIdle = true };
			await using var watcher = Watcher(server, 100, 10);
			watcher.Start();

			await UntilAsync(() => server.CountOf("DONE") >= 3);

			server.Connections.Should().Be(1);
			watcher.ReissueInterval.Should().Be(TimeSpan.FromMilliseconds(100));
		}

		[Fact]
		public async Task Reissue_WhenConnectionWasLost_ReconnectsWithShorterIntervalDownToMinimum()
		{
			using var server = new FakeImapServer(1) { SupportsIdle = true, Cut = (line, conn) => line == "DONE" && conn <= 4 };
			await using var watcher = Watcher(server, 400, 150);
			watcher.Start();

			await UntilAsync(() => server.Connections == 5 && server.CountOf("DONE") >= 6);

			// 400 → 200 → 150（下限）。以後は切れても下限のまま、つながれば同じ接続で続ける。
			watcher.ReissueInterval.Should().Be(TimeSpan.FromMilliseconds(150));
			server.Connections.Should().Be(5);
		}

		[Fact]
		public async Task LostBeforeReissue_ReconnectsWithoutShorteningInterval()
		{
			using var server = new FakeImapServer(1) { SupportsIdle = true, Cut = (line, conn) => line.EndsWith(" IDLE", StringComparison.Ordinal) && conn == 1 };
			await using var watcher = Watcher(server, 2000, 10);
			watcher.Start();

			await UntilAsync(() => server.CountOf(" IDLE") >= 2);

			watcher.ReissueInterval.Should().Be(TimeSpan.FromMilliseconds(2000));
		}
	}
}
