using System.Security.Cryptography;
using Cupper.Core;
using FluentAssertions;

namespace Cupper.Data.Tests;

/// <summary>
/// CryptoUtil の DPAPI 鍵保護（G5: エントロピー付き Protect / 旧形式からの自動移行）の検証。
/// DPAPI は Windows 専用のため、非 Windows では各テストは早期 return でスキップ相当とする。
/// CryptoUtil は static 状態を持つため、本クラス内のテストは xUnit の既定
/// （同一クラス内は直列実行）に依存する。他のテストクラスは CryptoUtil を使用しないこと。
/// </summary>
public sealed class CryptoUtilDpapiTests : IDisposable
{
	private readonly string _dir;
	private readonly string? _savedEnvKey;

	private const string EnvVarName = "CUPPERMAIL_ENCRYPTION_KEY";

	public CryptoUtilDpapiTests()
	{
		_dir = Path.Combine(Path.GetTempPath(), "cupper-tests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(_dir);

		// 環境変数の鍵が設定されていると ResolveKey がファイルより優先するため、テスト中は退避して外す
		_savedEnvKey = Environment.GetEnvironmentVariable(EnvVarName);
		Environment.SetEnvironmentVariable(EnvVarName, null);
	}

	public void Dispose()
	{
		Environment.SetEnvironmentVariable(EnvVarName, _savedEnvKey);

		try
		{
			// 鍵ファイルには ReadOnly 属性が付与されるため、外してから削除する
			foreach (var f in Directory.EnumerateFiles(_dir, "*", SearchOption.AllDirectories))
				File.SetAttributes(f, FileAttributes.Normal);
			Directory.Delete(_dir, recursive: true);
		}
		catch
		{
			// 一時ディレクトリの削除失敗はテスト結果に影響させない
		}
	}

	private string KeyPath => Path.Combine(_dir, "key.dat");
	private string DpapiPath => KeyPath + ".dpapi";

	[Fact]
	public void Init_CreatesDpapiKeyFile_AndEncryptDecryptRoundTrips()
	{
		if (!OperatingSystem.IsWindows()) return;

		CryptoUtil.Init(KeyPath);

		File.Exists(DpapiPath).Should().BeTrue("Windows では key.dat.dpapi として保存される");
		File.Exists(KeyPath).Should().BeFalse("平文 key.dat は残らない");

		var encrypted = CryptoUtil.Encrypt("p@ssw0rd-日本語もOK");
		encrypted.Should().NotBe("p@ssw0rd-日本語もOK");
		CryptoUtil.Decrypt(encrypted).Should().Be("p@ssw0rd-日本語もOK");
	}

	[Fact]
	[System.Runtime.Versioning.SupportedOSPlatform("windows")] // ProtectedData 直呼び（実行時は先頭の IsWindows ガードで保護）
	public void DpapiKeyFile_CannotBeUnprotectedWithoutEntropy()
	{
		if (!OperatingSystem.IsWindows()) return;

		CryptoUtil.Init(KeyPath);
		var blob = File.ReadAllBytes(DpapiPath);

		// G5 の核心: 素の Unprotect(null, LocalMachine) では復号できないこと
		var act = () => ProtectedData.Unprotect(blob, null, DataProtectionScope.LocalMachine);
		act.Should().Throw<CryptographicException>(
			"エントロピー付きで保護された鍵は、エントロピー無しの Unprotect では復号できない");
	}

	[Fact]
	[System.Runtime.Versioning.SupportedOSPlatform("windows")] // ProtectedData 直呼び（実行時は先頭の IsWindows ガードで保護）
	public void LegacyNullEntropyKeyFile_IsAutoMigrated_KeepingKeyBytes()
	{
		if (!OperatingSystem.IsWindows()) return;

		// 旧形式（エントロピー無し）の key.dat.dpapi を用意する
		var originalKey = new byte[32];
		RandomNumberGenerator.Fill(originalKey);
		File.WriteAllBytes(DpapiPath, ProtectedData.Protect(originalKey, null, DataProtectionScope.LocalMachine));

		CryptoUtil.Init(KeyPath);

		// 鍵バイトが不変であること（既存の暗号化済みデータの互換維持）
		var exportPath = Path.Combine(_dir, "exported.key");
		CryptoUtil.ExportPlainKey(exportPath);
		File.ReadAllBytes(exportPath).Should().Equal(originalKey, "移行しても鍵バイトは変わらない");

		// ファイルが新形式（エントロピー付き）へ上書きされていること
		var migratedBlob = File.ReadAllBytes(DpapiPath);
		var legacyUnprotect = () => ProtectedData.Unprotect(migratedBlob, null, DataProtectionScope.LocalMachine);
		legacyUnprotect.Should().Throw<CryptographicException>(
			"移行後のファイルはエントロピー無しの Unprotect では復号できない");

		// 移行後のファイルで再初期化しても同じ鍵が得られること
		CryptoUtil.Init(KeyPath);
		var exportPath2 = Path.Combine(_dir, "exported2.key");
		CryptoUtil.ExportPlainKey(exportPath2);
		File.ReadAllBytes(exportPath2).Should().Equal(originalKey);
	}

	[Fact]
	public void PlainLegacyKeyDat_IsMigratedToDpapi_AndDeleted()
	{
		if (!OperatingSystem.IsWindows()) return;

		// さらに古い形式（平文 key.dat・ReadOnly 属性付き）からの移行
		var originalKey = new byte[32];
		RandomNumberGenerator.Fill(originalKey);
		File.WriteAllBytes(KeyPath, originalKey);
		File.SetAttributes(KeyPath, FileAttributes.ReadOnly | FileAttributes.Hidden);

		CryptoUtil.Init(KeyPath);

		File.Exists(DpapiPath).Should().BeTrue("平文 key.dat は DPAPI 保護へ移行される");
		File.Exists(KeyPath).Should().BeFalse("移行後の平文 key.dat は ReadOnly 属性付きでも削除される");

		var exportPath = Path.Combine(_dir, "exported.key");
		CryptoUtil.ExportPlainKey(exportPath);
		File.ReadAllBytes(exportPath).Should().Equal(originalKey);
	}
}
