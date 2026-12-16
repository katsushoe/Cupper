using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Cupper.Core;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// <see cref="FileLogger"/> の書き込み失敗時の逃がし先と、Mutex 取得のタイムアウトを固定する。
	/// どちらもコンソールを持たない GUI アプリで「失敗が完全に消える」「無言でハングする」のを防ぐための仕様。
	/// 完全オフラインで確認する。
	/// </summary>
	public sealed class FileLoggerTests : IDisposable
	{
		private readonly string _root;

		public FileLoggerTests()
		{
			_root = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(_root);

			// 逃がし先は %TEMP% 配下の固定パスで、過去の実行結果が残っていると上限で打ち切られる。
			// 製品が診断用に吐く一時ファイルなので、テスト開始時に空にしてから観測する。
			try { File.Delete(FileLogger.FallbackLogFilePath); } catch (IOException) { /* 使用中なら諦める */ }
		}

		public void Dispose()
		{
			try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
			catch (IOException) { /* 一時領域のため無視 */ }
		}

		[Fact]
		public void WriteLine_WhenLogFileCannotBeOpened_RecordsFailureToFallbackLog()
		{
			// ログファイルと同名のディレクトリを置いて、書き込みを確実に失敗させる。
			var logDir = Path.Combine(_root, "logs");
			Directory.CreateDirectory(Path.Combine(logDir, "blocked.log"));
			var logger = new FileLogger(logDir, "blocked.log");

			logger.WriteLine(CpLog.Level.Error, ConsoleColor.Red, ConsoleColor.Black, "書けないはずのログ", null, "FileLoggerTests.cs", 1);

			// Console しか出力先が無いと GUI アプリでは痕跡が残らない。逃がし先に残ることを固定する。
			var fallback = ReadFallback();
			fallback.Should().Contain("write failed");
			fallback.Should().Contain(logger.LogFilePath, "どのログファイルで失敗したかが分かること");
		}

		[Fact]
		public void WriteLine_WhenLogFileIsOpenedByReader_StillWrites()
		{
			// 受信状況ダイアログの「ログ」タブ等がログを開いている状態。
			// 完全排他（FileShare.None）で開くと、この状態だけで書き込みが失敗していた。
			var logDir = Path.Combine(_root, "logs");
			Directory.CreateDirectory(logDir);
			var logger = new FileLogger(logDir, "shared.log");
			File.WriteAllText(logger.LogFilePath, string.Empty, new UTF8Encoding(false));

			using (var reader = new FileStream(logger.LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
			{
				logger.WriteLine(CpLog.Level.Info, ConsoleColor.Gray, ConsoleColor.Black, "閲覧中でも書ける", null, "FileLoggerTests.cs", 2);
			}

			File.ReadAllText(logger.LogFilePath).Should().Contain("閲覧中でも書ける");
		}

		[Fact]
		public void WriteLine_WhenMutexHeldByAnotherThread_ReturnsAfterTimeoutAndWrites()
		{
			var logDir = Path.Combine(_root, "logs");
			Directory.CreateDirectory(logDir);
			var logger = new FileLogger(logDir, "busy.log") { MutexWaitTimeoutMs = 300 };

			using var held = new ManualResetEventSlim(false);
			using var release = new ManualResetEventSlim(false);
			// Mutex はスレッド親和性があるため、取得と解放を同じスレッドで行う。
			var holder = new Thread(() =>
			{
				using var mtx = new Mutex(false, FileLogger.GetMutexName(logger.LogFilePath));
				mtx.WaitOne();
				held.Set();
				release.Wait();
				mtx.ReleaseMutex();
			});
			holder.IsBackground = true;
			holder.Start();
			held.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("前提: 別スレッドが Mutex を保持していること");

			var sw = Stopwatch.StartNew();
			logger.WriteLine(CpLog.Level.Info, ConsoleColor.Gray, ConsoleColor.Black, "ハングしない", null, "FileLoggerTests.cs", 3);
			sw.Stop();

			release.Set();
			holder.Join(TimeSpan.FromSeconds(5));

			sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5), "ログ1行のためにアプリを止めてはならない");
			File.ReadAllText(logger.LogFilePath).Should().Contain("ハングしない", "取得できなくても行は捨てない");
			ReadFallback().Should().Contain("mutex wait timed out", "排他なしで書いた事実が追えること");
		}

		[Fact]
		public void WriteLine_WhenMutexTimesOutRepeatedly_RecordsFallbackNoteOnce()
		{
			var logDir = Path.Combine(_root, "logs");
			Directory.CreateDirectory(logDir);
			var logger = new FileLogger(logDir, "busy2.log") { MutexWaitTimeoutMs = 100 };

			using var held = new ManualResetEventSlim(false);
			using var release = new ManualResetEventSlim(false);
			var holder = new Thread(() =>
			{
				using var mtx = new Mutex(false, FileLogger.GetMutexName(logger.LogFilePath));
				mtx.WaitOne();
				held.Set();
				release.Wait();
				mtx.ReleaseMutex();
			});
			holder.IsBackground = true;
			holder.Start();
			held.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("前提: 別スレッドが Mutex を保持していること");

			for (var i = 0; i < 3; i++)
				logger.WriteLine(CpLog.Level.Info, ConsoleColor.Gray, ConsoleColor.Black, $"行{i}", null, "FileLoggerTests.cs", 4);

			release.Set();
			holder.Join(TimeSpan.FromSeconds(5));

			CountOccurrences(ReadFallback(), "mutex wait timed out")
				.Should().Be(1, "同じ事象で逃がし先を埋め尽くさないこと");
		}

		private static string ReadFallback()
		{
			var path = FileLogger.FallbackLogFilePath;
			if (!File.Exists(path)) return string.Empty;
			using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
			using var sr = new StreamReader(fs, new UTF8Encoding(false));
			return sr.ReadToEnd();
		}

		private static int CountOccurrences(string text, string needle)
		{
			var count = 0;
			var index = text.IndexOf(needle, StringComparison.Ordinal);
			while (index >= 0)
			{
				count++;
				index = text.IndexOf(needle, index + needle.Length, StringComparison.Ordinal);
			}
			return count;
		}
	}
}
