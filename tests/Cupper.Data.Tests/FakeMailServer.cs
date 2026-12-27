using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 切断を再現するためのローカル専用の簡易メールサーバー（POP3/IMAP 共通部分）。
	/// <see cref="Cut"/> が true を返すと、その命令に応答せず接続を切る。
	/// </summary>
	internal abstract class FakeMailServer : IDisposable
	{
		private readonly TcpListener _listener = new TcpListener(IPAddress.Loopback, 0);

		/// <summary>サーバに残っているメール（キー＝UID）。</summary>
		public SortedDictionary<int, string> Mails { get; } = new SortedDictionary<int, string>();

		/// <summary>受け取った命令（全接続の通し）。</summary>
		public List<string> Commands { get; } = new List<string>();

		public int Connections { get; private set; }

		/// <summary>（命令, 接続番号）→ 切断するか。</summary>
		public Func<string, int, bool> Cut { get; set; } = (_, _) => false;

		/// <summary>この接続番号以降はパスワードを拒否する（POP3/SMTP）。</summary>
		public int RejectLoginFrom { get; set; } = int.MaxValue;

		public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

		protected FakeMailServer(int count)
		{
			for (int i = 1; i <= count; i++)
				Mails[i] = $"From: a@example.com\r\nTo: b@example.com\r\nSubject: s{i}\r\nMessage-Id: <m{i}@example.com>\r\n\r\nbody{i}\r\n";
			_listener.Start();
			_ = Task.Run(AcceptAsync);
		}

		private async Task AcceptAsync()
		{
			while (true)
			{
				TcpClient tcp;
				try { tcp = await _listener.AcceptTcpClientAsync(); }
				catch (Exception ex) when (ex is SocketException or ObjectDisposedException or InvalidOperationException) { return; }

				using (tcp)
				{
					try
					{
						using var stream = tcp.GetStream();
						using var reader = new StreamReader(stream, Encoding.ASCII);
						using var writer = new StreamWriter(stream, new ASCIIEncoding()) { NewLine = "\r\n", AutoFlush = true };
						int connection = ++Connections;
						await SessionAsync(reader, writer, line =>
						{
							lock (Commands) Commands.Add(line);
							return Cut(line, connection);
						});
					}
					catch (IOException) { /* クライアント側の切断 */ }
				}
			}
		}

		protected abstract Task SessionAsync(StreamReader reader, StreamWriter writer, Func<string, bool> received);

		protected static string Header(string mail) => mail[..(mail.IndexOf("\r\n\r\n", StringComparison.Ordinal) + 4)];

		public int CountOf(string part)
		{
			lock (Commands) return Commands.Count(c => c.Contains(part, StringComparison.Ordinal));
		}

		public void Dispose() => _listener.Stop();
	}

	/// <summary>DELE は QUIT で確定し、その前に切れたら取り消す（RFC 1939）。</summary>
	internal sealed class FakePop3Server : FakeMailServer
	{
		public FakePop3Server(int count) : base(count) { }

		protected override async Task SessionAsync(StreamReader reader, StreamWriter writer, Func<string, bool> received)
		{
			var drop = Mails.ToArray();
			var marked = new HashSet<int>();
			await writer.WriteLineAsync("+OK ready");
			string? line;
			while ((line = await reader.ReadLineAsync()) != null)
			{
				if (received(line)) return;
				var p = line.Split(' ');
				switch (p[0])
				{
					case "CAPA": await writer.WriteAsync("+OK\r\nUSER\r\nUIDL\r\nTOP\r\n.\r\n"); break;
					case "STAT": await writer.WriteLineAsync($"+OK {drop.Length} {drop.Sum(m => m.Value.Length)}"); break;
					case "UIDL" when p.Length == 1:
						await writer.WriteAsync("+OK\r\n" + string.Concat(drop.Select((m, i) => $"{i + 1} U{m.Key}\r\n")) + ".\r\n"); break;
					case "UIDL": await writer.WriteLineAsync($"+OK {p[1]} U{drop[int.Parse(p[1]) - 1].Key}"); break;
					case "PASS": await writer.WriteLineAsync(Connections >= RejectLoginFrom ? "-ERR rejected" : "+OK"); break;
					case "TOP": await writer.WriteAsync("+OK\r\n" + Header(drop[int.Parse(p[1]) - 1].Value) + ".\r\n"); break;
					case "RETR": await writer.WriteAsync("+OK\r\n" + drop[int.Parse(p[1]) - 1].Value + ".\r\n"); break;
					case "DELE": marked.Add(drop[int.Parse(p[1]) - 1].Key); await writer.WriteLineAsync("+OK"); break;
					case "QUIT":
						foreach (var k in marked) Mails.Remove(k);
						await writer.WriteLineAsync("+OK bye"); return;
					default: await writer.WriteLineAsync("+OK"); break;
				}
			}
		}
	}

	/// <summary>認証と送信に応答する送信サーバー。受け取った本文は <see cref="Data"/> に残す。</summary>
	internal sealed class FakeSmtpServer : FakeMailServer
	{
		public FakeSmtpServer() : base(0) { }

		/// <summary>DATA で受け取ったメール（ヘッダーと本文）。</summary>
		public List<string> Data { get; } = new List<string>();

		protected override async Task SessionAsync(StreamReader reader, StreamWriter writer, Func<string, bool> received)
		{
			await writer.WriteLineAsync("220 ready");
			string? line;
			while ((line = await reader.ReadLineAsync()) != null)
			{
				if (received(line)) return;
				switch (line.Split(' ')[0])
				{
					case "EHLO": await writer.WriteAsync("250-localhost\r\n250 AUTH PLAIN\r\n"); break;
					case "AUTH": await writer.WriteLineAsync(Connections >= RejectLoginFrom ? "535 rejected" : "235 ok"); break;
					case "MAIL":
					case "RCPT": await writer.WriteLineAsync("250 ok"); break;
					case "DATA":
						await writer.WriteLineAsync("354 go");
						var data = new StringBuilder();
						while ((line = await reader.ReadLineAsync()) != null && line != ".") data.Append(line).Append('\n');
						Data.Add(data.ToString());
						await writer.WriteLineAsync("250 queued"); break;
					case "QUIT": await writer.WriteLineAsync("221 bye"); return;
					default: await writer.WriteLineAsync("502 not supported"); break;
				}
			}
		}
	}

	/// <summary>INBOX と Sent を持つ（中身は共通）。\Deleted を立てたメールは EXPUNGE で消える。</summary>
	internal sealed class FakeImapServer : FakeMailServer
	{
		private readonly HashSet<int> _flagged = new HashSet<int>();

		public FakeImapServer(int count) : base(count) { }

		/// <summary>IDLE に対応する（待機の終わりの DONE も <see cref="FakeMailServer.Commands"/> に残る）。</summary>
		public bool SupportsIdle { get; set; }

		private static IEnumerable<int> Set(string s) => s.Split(',').SelectMany(r =>
		{
			var e = r.Split(':');
			int a = int.Parse(e[0]), b = int.Parse(e[^1]);
			return Enumerable.Range(a, b - a + 1);
		});

		protected override async Task SessionAsync(StreamReader reader, StreamWriter writer, Func<string, bool> received)
		{
			string Caps = "CAPABILITY IMAP4rev1 UIDPLUS SPECIAL-USE" + (SupportsIdle ? " IDLE" : "");
			await writer.WriteLineAsync($"* OK [{Caps}] ready");
			string? line;
			while ((line = await reader.ReadLineAsync()) != null)
			{
				if (received(line)) return;
				var p = line.Split(' ');
				var tag = p[0];
				var cmd = p[1] == "UID" ? "UID " + p[2] : p[1];
				switch (cmd)
				{
					case "CAPABILITY": await writer.WriteLineAsync("* " + Caps); break;
					case "LIST":
						if (line.Contains("SPECIAL-USE")) await writer.WriteLineAsync("* LIST (\\Sent) \"/\" Sent");
						else await writer.WriteLineAsync(line.Contains("INBOX") ? "* LIST () \"/\" INBOX" : "* LIST (\\Noselect) \"/\" \"\""); break;
					case "SELECT":
					case "EXAMINE":
						await writer.WriteAsync($"* {Mails.Count} EXISTS\r\n* 0 RECENT\r\n* FLAGS (\\Seen \\Deleted)\r\n* OK [PERMANENTFLAGS (\\Seen \\Deleted)] ok\r\n* OK [UIDVALIDITY 7] ok\r\n* OK [UIDNEXT 9999] ok\r\n");
						await writer.WriteLineAsync($"{tag} OK [{(cmd == "SELECT" ? "READ-WRITE" : "READ-ONLY")}] done"); continue;
					case "UID SEARCH": await writer.WriteLineAsync("* SEARCH" + string.Concat(Mails.Keys.Select(k => " " + k))); break;
					case "UID FETCH" when line.EndsWith("(UID FLAGS)", StringComparison.Ordinal):
						var keys = Mails.Keys.ToList();
						foreach (var k in Set(p[3]).Where(keys.Contains))
							await writer.WriteLineAsync($"* {keys.IndexOf(k) + 1} FETCH (UID {k} FLAGS ())");
						break;
					case "UID FETCH":
						int uid = int.Parse(p[3]);
						bool headerOnly = line.Contains("[HEADER]");
						if (Mails.TryGetValue(uid, out var text) && (text = headerOnly ? Header(text) : text) != null)
							await writer.WriteAsync($"* {Mails.Keys.ToList().IndexOf(uid) + 1} FETCH (UID {uid} BODY[{(headerOnly ? "HEADER" : "")}] {{{text.Length}}}\r\n{text})\r\n");
						break;
					case "UID STORE": foreach (var k in Set(p[3])) _flagged.Add(k); break;
					case "UID EXPUNGE":
						foreach (var k in Set(p[3]).Where(_flagged.Contains).ToList())
						{
							int seq = Mails.Keys.ToList().IndexOf(k) + 1;
							if (Mails.Remove(k)) await writer.WriteLineAsync($"* {seq} EXPUNGE");
						}
						break;
					case "IDLE":
						await writer.WriteLineAsync("+ idling");
						var done = await reader.ReadLineAsync();
						if (done == null || received(done)) return;
						break;
					case "LOGOUT": await writer.WriteAsync($"* BYE\r\n{tag} OK\r\n"); return;
				}
				await writer.WriteLineAsync($"{tag} OK done");
			}
		}
	}
}
