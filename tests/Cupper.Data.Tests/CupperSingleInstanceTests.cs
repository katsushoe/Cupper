using System;
using System.IO;
using System.Threading;
using Cupper.Core.Ipc;
using FluentAssertions;
using Xunit;

namespace Cupper.Data.Tests
{
	/// <summary>
	/// 多重起動防止に使う Mutex 名の検証。
	/// パイプ名（CUPPER_PIPE_SUFFIX 由来）とメールDB パス（CUPPER_MAILDB 由来）は独立に決まるため、
	/// パイプ名だけで排他すると、サフィックスを変えるだけで同一 DB に二重ライタを作れてしまう。
	/// 多重ライタは DB をサイレントに破壊し復旧手段がないため、DB 単位の排他が成立することを固定する。
	/// 完全オフラインで確認する。
	/// </summary>
	public sealed class CupperSingleInstanceTests
	{
		// ───────── パイプ名単位 ─────────

		[Fact]
		public void ForPipe_UsesGlobalScopeAndSingleSuffix()
		{
			CupperSingleInstance.ForPipe("cupper.service.cmd")
				.Should().Be(@"Global\cupper.service.cmd.single");
		}

		[Fact]
		public void ForPipe_DiffersWhenPipeSuffixIsApplied()
		{
			var plain = CupperSingleInstance.ForPipe("cupper.service.cmd");
			var isolated = CupperSingleInstance.ForPipe("cupper.service.cmd.smoke1");

			isolated.Should().NotBe(plain, "隔離パイプは実運用の待受と排他しない（意図した動作）");
		}

		// ───────── メールDB 単位（本命） ─────────

		[Fact]
		public void ForMailDb_IsIndependentOfPipeName()
		{
			// 同じ DB を指す限り、パイプ名が何であれ同一の排他名になること。
			// これが崩れると CUPPER_PIPE_SUFFIX を変えるだけで二重ライタを作れてしまう。
			var dbPath = Path.Combine(Path.GetTempPath(), "cupper-tests", "same.db");

			var a = CupperSingleInstance.ForMailDb(dbPath);
			var b = CupperSingleInstance.ForMailDb(dbPath);

			a.Should().Be(b);
			a.Should().NotContain("cupper.service.cmd", "パイプ名に依存してはならない");
		}

		[Fact]
		public void ForMailDb_DiffersForDifferentDatabases()
		{
			var one = CupperSingleInstance.ForMailDb(Path.Combine(Path.GetTempPath(), "a.db"));
			var other = CupperSingleInstance.ForMailDb(Path.Combine(Path.GetTempPath(), "b.db"));

			one.Should().NotBe(other, "別の DB なら同時起動できる（隔離環境の用途）");
		}

		[Fact]
		public void ForMailDb_NormalizesCaseAndRelativeSegments()
		{
			var root = Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar);
			var direct = Path.Combine(root, "cupper.db");
			var viaParent = Path.Combine(root, "sub", "..", "cupper.db");
			var upperCased = direct.ToUpperInvariant();

			CupperSingleInstance.ForMailDb(viaParent)
				.Should().Be(CupperSingleInstance.ForMailDb(direct), "`..` を含むパスは同じ実ファイルへ寄せる");
			CupperSingleInstance.ForMailDb(upperCased)
				.Should().Be(CupperSingleInstance.ForMailDb(direct), "Windows のパスは大文字小文字を区別しない");
		}

		[Fact]
		public void ForMailDb_ContainsNoCharactersIllegalInMutexName()
		{
			// Mutex 名にはスコープ接頭辞を除き `\` を使えない。パスは `\` と `:` を含むためそのまま使えない。
			var name = CupperSingleInstance.ForMailDb(@"F:\Cupper\DB\cupper_mail.db");

			name.Should().StartWith(@"Global\");
			name.Substring(@"Global\".Length).Should().NotContainAny(@"\", ":", "/");
			name.Length.Should().BeLessThan(260, "Mutex 名の上限を超えてはならない");
		}

		[Fact]
		public void ForMailDb_DoesNotThrowOnInvalidPath()
		{
			// 不正パスでも起動を止めてはならない（正規化に失敗しても生の文字列で排他する）。
			var act = () => CupperSingleInstance.ForMailDb("F:\\bad\0path.db");

			act.Should().NotThrow();
		}

		[Fact]
		public void ForMailDb_HandlesNullAndEmpty()
		{
			CupperSingleInstance.ForMailDb(null!).Should().NotBeNullOrWhiteSpace();
			CupperSingleInstance.ForMailDb(string.Empty).Should().NotBeNullOrWhiteSpace();
		}

		// ───────── 実際に排他されるか ─────────

		[Fact]
		public void SameMailDbName_SecondMutexIsNotCreatedNew()
		{
			// 一意な DB パスを使い、他テストや実行中プロセスと衝突させない。
			var dbPath = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"), "mail.db");
			var name = CupperSingleInstance.ForMailDb(dbPath);

			using var first = new Mutex(initiallyOwned: true, name, out bool firstCreatedNew);
			using var second = new Mutex(initiallyOwned: true, name, out bool secondCreatedNew);

			firstCreatedNew.Should().BeTrue("1つ目は取得できる");
			secondCreatedNew.Should().BeFalse("同じ DB を指す2つ目は起動を中止しなければならない");
		}

		[Fact]
		public void DifferentPipeSuffixWithSameMailDb_StillExcludesEachOther()
		{
			// 本件の再現条件そのもの。パイプ名は別でも DB が同じなら排他されること。
			var dbPath = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"), "mail.db");

			var testPipe = "cupper.service.cmd.test." + Guid.NewGuid().ToString("N");
			var pipeA = CupperSingleInstance.ForPipe(testPipe);
			var pipeB = CupperSingleInstance.ForPipe(testPipe + ".smoke1");
			var dbName = CupperSingleInstance.ForMailDb(dbPath);

			using var pipeMutexA = new Mutex(initiallyOwned: true, pipeA, out bool pipeACreated);
			using var pipeMutexB = new Mutex(initiallyOwned: true, pipeB, out bool pipeBCreated);
			using var dbMutexA = new Mutex(initiallyOwned: true, dbName, out bool dbACreated);
			using var dbMutexB = new Mutex(initiallyOwned: true, dbName, out bool dbBCreated);

			pipeACreated.Should().BeTrue();
			pipeBCreated.Should().BeTrue("パイプ名が違えば待受は共存できる");
			dbACreated.Should().BeTrue();
			dbBCreated.Should().BeFalse("パイプ名が違っても同一 DB なら2つ目は起動できない");
		}
	}
}
