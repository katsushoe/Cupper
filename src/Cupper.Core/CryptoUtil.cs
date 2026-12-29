using System;
using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;

namespace Cupper.Core
{
	/// <summary>
	/// AES-256-GCM によるパスワード暗号化ユーティリティ。
	///
	/// 暗号文フォーマット（Base64エンコード済み）:
	///   [ Nonce(12 bytes) | CipherText(N bytes) | Tag(16 bytes) ]
	///
	/// キーの読み込み優先順位:
	///   1. 環境変数 CUPPERMAIL_ENCRYPTION_KEY（Base64エンコードされた32バイト）
	///      → Webサーバー・本番環境向け
	///   2. DBと同じディレクトリの key.dat
	///      → スタンドアロン版、またはkey.datをアップロードした移行後のWebサーバー向け
	///   3. どちらもなければ key.dat を自動生成して2の場所に保存
	///      → スタンドアロン初回起動時
	///   鍵があるのに読めない場合は、生成も上書きもせず例外にする（元の鍵を失わないため）。
	/// </summary>
	public static class CryptoUtil
	{
		/// <summary>暗号鍵の長さ（バイト）。</summary>
		public const int KeyBytes = 32; // AES-256
		private const int NonceBytes = 12; // GCM 推奨 Nonce サイズ
		private const int TagBytes   = 16; // GCM 認証タグ

		private const string EnvVarName = "CUPPERMAIL_ENCRYPTION_KEY";

		/// key.dat のパス。アプリ起動時に Init(keyFilePath) で設定する（既定は実行ディレクトリ）。
		private static string _keyFilePath = "key.dat";
		private static string KeyFilePath => _keyFilePath;

		private static byte[]? _key;

		/// <summary>初期化済みの鍵ファイルパス。未初期化なら null。</summary>
		public static string? InitializedKeyPath => _key != null ? _keyFilePath : null;

		/// <summary>
		/// 暗号化キーを初期化する。アプリ起動時に一度だけ呼ぶ。
		/// <paramref name="keyFilePath"/> にキーストア（key.dat）の絶対パスを渡す。
		/// キーは static 単一のため、別パスでの再初期化はプロセス全体の鍵を差し替える
		/// （以後、元の鍵で暗号化した値が復号できなくなる）。意図しない差し替えを検知できるよう警告を出す。
		/// </summary>
		/// <exception cref="CryptographicException">
		/// 鍵はあるが使えない（復号できない・読めない・長さが不正）。鍵ファイルも、使用中の鍵も変更しない。
		/// </exception>
		public static void Init(string keyFilePath)
		{
			if (_key != null && !string.IsNullOrWhiteSpace(keyFilePath) && !PathsEqual(_keyFilePath, keyFilePath))
				CpLog.Warn($"CryptoUtil: 初期化済みの鍵（{_keyFilePath}）を別の鍵（{keyFilePath}）で置き換えます。既存の暗号文が復号できなくなる可能性があります。");

			var previousPath = _keyFilePath;
			if (!string.IsNullOrWhiteSpace(keyFilePath))
				_keyFilePath = keyFilePath;

			try
			{
				_key = ResolveKey();
			}
			catch
			{
				_keyFilePath = previousPath; // 使用中の鍵とパスの対応を保つ
				throw;
			}
			CpLog.Info($"CryptoUtil: キーを読み込みました ({KeySource()})");
		}

		/// <summary>鍵ファイルパスの同一性判定（フルパス正規化・Windows は大文字小文字無視）。</summary>
		public static bool PathsEqual(string a, string b)
		{
			try
			{
				return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b),
					OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
			}
			catch (Exception)
			{
				return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
			}
		}

		/// <summary>
		/// 平文パスワードを暗号化して Base64 文字列で返す。
		/// </summary>
		public static string Encrypt(string plainText)
		{
			if (string.IsNullOrEmpty(plainText))
				return plainText;

			var key        = GetKey();
			var nonce      = new byte[NonceBytes];
			var plainBytes = Encoding.UTF8.GetBytes(plainText);
			var cipherText = new byte[plainBytes.Length];
			var tag        = new byte[TagBytes];

			RandomNumberGenerator.Fill(nonce);

			using var aes = new AesGcm(key, TagBytes);
			aes.Encrypt(nonce, plainBytes, cipherText, tag);

			// [ Nonce | CipherText | Tag ] をひとつの byte[] に連結
			var blob = new byte[NonceBytes + cipherText.Length + TagBytes];
			Buffer.BlockCopy(nonce,      0, blob, 0,                              NonceBytes);
			Buffer.BlockCopy(cipherText, 0, blob, NonceBytes,                     cipherText.Length);
			Buffer.BlockCopy(tag,        0, blob, NonceBytes + cipherText.Length, TagBytes);

			return Convert.ToBase64String(blob);
		}

		/// <summary>
		/// Encrypt() で暗号化された Base64 文字列を復号して平文を返す。
		/// 「暗号文フォーマットでない」入力（非 Base64／Nonce+Tag 未満の長さ）は旧平文とみなし、
		/// 入力をそのまま返す（移行期の互換）。
		/// 暗号文フォーマットを満たすのに復号・認証に失敗した場合は、握り潰さず
		/// <see cref="CryptographicException"/> を投げる（鍵不一致・改ざんの黙殺を防ぐ。
		/// 暗号文文字列を平文として使わせない）。呼び出し側はフェイルセーフに処理すること。
		/// </summary>
		public static string Decrypt(string cipherBase64)
		{
			if (string.IsNullOrEmpty(cipherBase64))
				return cipherBase64;

			// 「暗号文の形式でない」（Base64 でない／短すぎる）→ 旧平文パスワードとみなして返す（移行期の互換）。
			byte[] blob;
			try
			{
				blob = Convert.FromBase64String(cipherBase64);
			}
			catch (FormatException)
			{
				return cipherBase64;
			}

			// フォーマット検証: 最低でも Nonce + Tag 分のバイト数が必要
			if (blob.Length < NonceBytes + TagBytes)
				return cipherBase64;

			try
			{
				var nonce      = new byte[NonceBytes];
				var cipherText = new byte[blob.Length - NonceBytes - TagBytes];
				var tag        = new byte[TagBytes];

				Buffer.BlockCopy(blob, 0,                              nonce,      0, NonceBytes);
				Buffer.BlockCopy(blob, NonceBytes,                     cipherText, 0, cipherText.Length);
				Buffer.BlockCopy(blob, NonceBytes + cipherText.Length, tag,        0, TagBytes);

				var plainBytes = new byte[cipherText.Length];

				var key = GetKey();
				using var aes = new AesGcm(key, TagBytes);
				aes.Decrypt(nonce, cipherText, tag, plainBytes);

				return Encoding.UTF8.GetString(plainBytes);
			}
			catch (Exception ex)
			{
				// ここに来るのは「Base64 として妥当かつ Nonce+Tag 以上の長さ」＝暗号文フォーマットを
				// 満たすのに復号できなかった場合。鍵不一致・改ざん・Init 未実行のいずれかであり、
				// 入力（暗号文）を平文として返すと、それがパスワード等として使われ完全性検証が黙殺される。
				// そのため入力を返さず例外化する（呼び出し側でフェイルセーフに処理する）。
				CpLog.Warn($"CryptoUtil: 暗号文の復号に失敗しました（鍵不一致・改ざん・Init 未実行の可能性）: {ex.GetType().Name}: {ex.Message}");
				throw new CryptographicException("暗号文の復号・認証に失敗しました。", ex);
			}
		}

		// ===== private =====

		private static byte[] GetKey()
		{
			if (_key == null)
				throw new InvalidOperationException("CryptoUtil.Init() が呼ばれていません。");
			return _key;
		}

		/// <summary>DPAPI 保護した鍵ファイルのパス（key.dat.dpapi）。</summary>
		private static string KeyDpapiFilePath => KeyFilePath + ".dpapi";

		/// <summary>
		/// 優先順位に従ってキーを解決する。
		///   1. 環境変数 CUPPERMAIL_ENCRYPTION_KEY（移行・本番向け）
		///   2. key.dat.dpapi（DPAPI 保護・通常運用）
		///   3. 旧 key.dat（平文）→ 自動で DPAPI へ移行
		///   4. 新規生成（DPAPI 保護で保存）。1〜3 のどれも存在しない場合だけ
		/// 2・3 のファイルがあるのに使えない場合は例外にし、ファイルは変更しない。
		/// 非 Windows では DPAPI 不可のため key.dat（平文）で従来どおり動作する。
		/// </summary>
		private static byte[] ResolveKey()
		{
			// 1. 環境変数
			var envValue = Environment.GetEnvironmentVariable(EnvVarName);
			if (!string.IsNullOrEmpty(envValue))
			{
				try
				{
					var key = Convert.FromBase64String(envValue);
					if (key.Length == KeyBytes)
						return key;

					CpLog.Warn($"環境変数 {EnvVarName} のキー長が不正です ({key.Length} bytes)。key.dat にフォールバックします。");
				}
				catch
				{
					CpLog.Warn($"環境変数 {EnvVarName} のBase64デコードに失敗しました。key.dat にフォールバックします。");
				}
			}

			// 2. key.dat.dpapi（DPAPI 保護・通常運用）
			if (OperatingSystem.IsWindows() && File.Exists(KeyDpapiFilePath))
			{
				try
				{
					var blob = File.ReadAllBytes(KeyDpapiFilePath);

					byte[] key;
					try
					{
						key = DpapiUnprotect(blob);
					}
					catch (CryptographicException)
					{
						// 旧形式（エントロピー無し）の可能性 → 復号できたらエントロピー付きへ自動移行する。
						// 鍵バイトは不変（暗号化済みデータの互換維持）。移行失敗時は旧形式のまま使用する。
						key = DpapiUnprotectLegacy(blob);
						if (key.Length == KeyBytes)
						{
							try
							{
								SaveKey(key);
								CpLog.Info("key.dat.dpapi をエントロピー付き DPAPI 保護へ移行しました（鍵バイト不変）。");
							}
							catch (Exception mex)
							{
								CpLog.Warn($"key.dat.dpapi のエントロピー移行に失敗しました（旧形式のまま使用）: {mex.Message}");
							}
						}
					}

					if (key.Length == KeyBytes) return key;
					throw new CryptographicException($"鍵の長さが不正です ({key.Length} bytes)");
				}
				catch (Exception ex)
				{
					// 新しい鍵で上書きすると元の鍵を失い、保存済みのパスワードを二度と復号できなくなる。
					throw UnusableKeyFile(KeyDpapiFilePath, ex.Message, ex);
				}
			}

			// 3. 旧 key.dat（平文）。あれば使い、Windows では DPAPI 保護へ移行する。
			if (File.Exists(KeyFilePath))
			{
				byte[] stored;
				try
				{
					stored = File.ReadAllBytes(KeyFilePath);
				}
				catch (Exception ex)
				{
					throw UnusableKeyFile(KeyFilePath, ex.Message, ex);
				}
				if (stored.Length == KeyBytes)
				{
					if (OperatingSystem.IsWindows())
					{
						try
						{
							SaveKey(stored);
							ClearFileAttributes(KeyFilePath); // ReadOnly 属性が付いていると削除に失敗する
							File.Delete(KeyFilePath);
							CpLog.Info("key.dat を DPAPI 保護（key.dat.dpapi）へ移行しました。");
						}
						catch (Exception ex)
						{
							CpLog.Warn($"key.dat の DPAPI 移行に失敗しました（平文のまま使用）: {ex.Message}");
						}
					}
					return stored;
				}
				throw UnusableKeyFile(KeyFilePath, $"鍵の長さが不正です ({stored.Length} bytes)");
			}

			// 環境変数の書き間違いを、鍵がない状態と取り違えない。
			if (!string.IsNullOrEmpty(envValue))
				throw new CryptographicException(
					$"環境変数 {EnvVarName} の鍵が正しくありません（Base64 で表した {KeyBytes} バイトが必要です）。正しい値に直すか、設定を外してください。");

			// 4. 新規生成
			return CreateAndSaveKey();
		}

		/// <summary>鍵ファイルがあるのに使えないことを、復旧の手順とともに伝える例外を作る。</summary>
		private static CryptographicException UnusableKeyFile(string path, string reason, Exception? inner = null)
			=> new($"暗号鍵のファイルを使えません: {path}（{reason}）。保存済みのパスワードを守るため、鍵は変更していません。"
				+ "ほかのプログラムが使用中の場合や、読み取りの権限がない場合は、解消してからやり直してください。"
				+ "`cupper key export` で書き出した鍵がある場合は、このファイルを別の場所へ移してから `cupper key import <file>` を実行してください。"
				+ "書き出した鍵がない場合は、このファイルを別の場所へ移すと次の起動で新しい鍵を作りますが、メールのパスワードは登録し直しになります。", inner);

		private static byte[] CreateAndSaveKey()
		{
			var key = new byte[KeyBytes];
			RandomNumberGenerator.Fill(key);
			SaveKey(key);
			CpLog.Info($"新しい暗号化キーを生成しました: {(OperatingSystem.IsWindows() ? KeyDpapiFilePath : KeyFilePath)}");
			return key;
		}

		/// <summary>鍵を保存する。Windows は DPAPI 保護（key.dat.dpapi）、それ以外は平文 key.dat。</summary>
		private static void SaveKey(byte[] key)
		{
			// 既定値 "key.dat"（ディレクトリ無しの相対パス）でも落ちないよう、フルパス化してから親を作る
			var dir = Path.GetDirectoryName(Path.GetFullPath(KeyFilePath));
			if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

			if (OperatingSystem.IsWindows())
			{
				ReplaceKeyFile(KeyDpapiFilePath, DpapiProtect(key));
			}
			else
			{
				ReplaceKeyFile(KeyFilePath, key);
			}
		}

		/// <summary>
		/// 鍵ファイルを書き込む。別名で書き終えてから置き換え、途中で失敗しても、
		/// 元の鍵を失ったり、読めない鍵ファイル（次の起動が止まる）を残したりしない。
		/// </summary>
		private static void ReplaceKeyFile(string path, byte[] content)
		{
			var temp = $"{path}.{Guid.NewGuid():N}.tmp";
			try
			{
				using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write))
				{
					stream.Write(content);
					stream.Flush(flushToDisk: true);
				}
				SetKeyFilePermissions(temp);
				ClearFileAttributes(path); // ReadOnly 属性が付いたままだと置き換えられない
				File.Move(temp, path, overwrite: true);
			}
			catch
			{
				ClearFileAttributes(temp);
				File.Delete(temp);
				throw;
			}
		}

		/// <summary>ReadOnly 等の属性を外す（上書き・削除の前処理。失敗は無視して本処理の例外に委ねる）。</summary>
		private static void ClearFileAttributes(string path)
		{
			try
			{
				if (File.Exists(path))
					File.SetAttributes(path, FileAttributes.Normal);
			}
			catch
			{
				// 属性変更の失敗は無視（後続の書き込み/削除が失敗すればそちらの例外で顕在化する）
			}
		}

		/// <summary>
		/// 現在の鍵を平文 key.dat として書き出す（Web/別PC への移行用）。
		/// 移行後は速やかに削除すること（平文鍵はそのままだと保護されない）。
		/// </summary>
		public static void ExportPlainKey(string destPath)
		{
			var key = GetKey();
			var dir = Path.GetDirectoryName(Path.GetFullPath(destPath));
			if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
			File.WriteAllBytes(destPath, key);
			SetKeyFilePermissions(destPath);
			CpLog.Info($"移行用に平文鍵を書き出しました: {destPath}（使用後は削除してください）");
		}

		// DPAPI 追加エントロピー（G5）。
		// エントロピー無し（null）だと、同一PC上の任意ユーザー/プロセスが
		// ProtectedData.Unprotect(blob, null, LocalMachine) を呼ぶだけでマスター鍵を復元できる。
		// この値はバイナリに埋め込まれるため機密ではない（バイナリ解析で取得可能＝難読化の底上げ。
		// 根本対策は鍵ラップ/キー預託設計＝SPEC の将来項目）。
		// サービス（LocalSystem）とユーザー実行 Agent が同じバイナリ定数を共有するため、双方で復号できる。
		private static readonly byte[] DpapiEntropy =
			SHA256.HashData(Encoding.UTF8.GetBytes("Cupper.Core.CryptoUtil.key.dat.dpapi.v1"));

		// LocalMachine スコープ：別PCでは復号不可（移行防止の目的）かつ、同一PC内なら
		// サービス(LocalSystem)とユーザー実行 Agent の双方で復号できる（CurrentUser だと不可）。
		[System.Runtime.Versioning.SupportedOSPlatform("windows")]
		private static byte[] DpapiProtect(byte[] data)
			=> ProtectedData.Protect(data, DpapiEntropy, DataProtectionScope.LocalMachine);

		[System.Runtime.Versioning.SupportedOSPlatform("windows")]
		private static byte[] DpapiUnprotect(byte[] data)
			=> ProtectedData.Unprotect(data, DpapiEntropy, DataProtectionScope.LocalMachine);

		/// <summary>旧形式（エントロピー無し）の復号。読み込み時の自動移行（ResolveKey）専用。</summary>
		[System.Runtime.Versioning.SupportedOSPlatform("windows")]
		private static byte[] DpapiUnprotectLegacy(byte[] data)
			=> ProtectedData.Unprotect(data, null, DataProtectionScope.LocalMachine);

		private static void SetKeyFilePermissions(string path)
		{
			try
			{
				if (OperatingSystem.IsWindows())
				{
					File.SetAttributes(path, FileAttributes.ReadOnly | FileAttributes.Hidden);
					TrySetKeyFileAcl(path);
				}
				else
				{
					// Linux / macOS: 所有者のみ読み書き可 (600)
					File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
				}
			}
			catch
			{
				CpLog.Warn($"キーファイルのパーミッション設定に失敗しました: {path}");
			}
		}

		/// <summary>
		/// 鍵ファイルの ACL を SYSTEM / Administrators / 現在のユーザーに限定する（ベストエフォート）。
		/// ReadOnly|Hidden 属性は機密性に寄与しないため、DACL で他ローカルユーザーの読み取りを断つ。
		/// 継承を切り、明示 ACE のみにする。失敗しても鍵の保存自体は続行する（警告ログのみ）。
		/// 注意: 鍵を作成したユーザーと別の非管理者ユーザーで Agent を実行する構成では、
		/// そのユーザーに読み取り許可を追加する運用が必要。
		/// </summary>
		[System.Runtime.Versioning.SupportedOSPlatform("windows")]
		private static void TrySetKeyFileAcl(string path)
		{
			try
			{
				var fileInfo = new FileInfo(path);
				var security = fileInfo.GetAccessControl();

				// 親フォルダからの継承を断ち、以後は明示 ACE のみを適用する
				security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
				foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
					security.RemoveAccessRule(rule);

				var system = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
				var admins = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
				security.AddAccessRule(new FileSystemAccessRule(system, FileSystemRights.FullControl, AccessControlType.Allow));
				security.AddAccessRule(new FileSystemAccessRule(admins, FileSystemRights.FullControl, AccessControlType.Allow));

				using var identity = WindowsIdentity.GetCurrent();
				if (identity.User != null)
					security.AddAccessRule(new FileSystemAccessRule(identity.User, FileSystemRights.FullControl, AccessControlType.Allow));

				fileInfo.SetAccessControl(security);
			}
			catch (Exception ex)
			{
				CpLog.Warn($"鍵ファイルの ACL 設定に失敗しました（続行します）: {path}: {ex.Message}");
			}
		}

		private static string KeySource()
		{
			if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable(EnvVarName)))
				return $"環境変数 {EnvVarName}";
			if (OperatingSystem.IsWindows() && File.Exists(KeyDpapiFilePath))
				return $"key.dat.dpapi ({KeyDpapiFilePath})";
			if (File.Exists(KeyFilePath))
				return $"key.dat ({KeyFilePath})";
			return "新規生成";
		}
	}
}
