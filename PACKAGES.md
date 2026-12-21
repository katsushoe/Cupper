# PACKAGES.md Version
2026.12.21

# 変更履歴
- 2026.12.21 — MSI の終了処理用に `WixToolset.Dtf.CustomAction` 5.0.2 を追加（`installer/Actions`）。
- 2026.12.18 — Windows サービス制御の依存を削除し、CupperTray に Windows Forms を使用。
- 2026.12.17 — CupperService と CupperCommand に Windows サービス制御用の `System.ServiceProcess.ServiceController` 8.0.1 を追加（推移的依存は `System.Diagnostics.EventLog`）。
- 2026.07.05 — `SkiaSharp`（＋ネイティブアセット）を削除（`Cupper.Http` は画像/アイコンをファイル直送化）。`CupperControl` を Pro リポジトリへ移管し記述を除去。
- 2026.06.11

# Cupper パッケージ一覧
このファイルは Cupper（OSS リポジトリ）の NuGet パッケージ参照を棚卸しし、各パッケージの用途と更新方針の正本とする。
直接参照と推移的依存を分けて管理する。プロジェクト/アセンブリの役割・依存方向は `README.md`（構成）を参照。

# 対象プロジェクト
| プロジェクト | Target Framework | NuGet 直接参照 | 参照方式 |
| :--- | :--- | :--- | :--- |
| `Cupper.Core` | net8.0 | あり | `PackageReference` |
| `Cupper.Data` | net8.0 | あり | `PackageReference` |
| `Cupper.Http` | net8.0 | あり | `PackageReference` |
| `Cupper.Mail` | net8.0 | あり | `PackageReference` |
| `Cupper.App` | net8.0 | なし | `ProjectReference` のみ |
| `CupperTray` | net8.0-windows | なし | Windows Forms / `ProjectReference` |
| `CupperActions`（`installer/Actions`・MSI のカスタム処理） | net472 | あり | `PackageReference` |
| `CupperCommand`（`cupper`） | net8.0 | なし | `ProjectReference` のみ |
| `CupperService`（OSS バックエンド常駐） | net8.0 | なし | `ProjectReference` のみ |

- パッケージ version は各 `.csproj` の `PackageReference` で直接固定する（**中央管理 `Directory.Packages.props` は不使用**）。
- 非公開/商用版（別リポジトリ `CupperAgent` / `CupperStorm`）は本書の対象外。それらは OSS を**相対 `ProjectReference`** で参照する（依存 package は各リポジトリ側で管理）。

# Package Sources
- `nuget.config` は置かず、**既定の nuget.org**（`https://api.nuget.org/v3/index.json`）のみを使用する。
- private/local feed、社内ミラー、認証付き feed は使用しない（追加する場合は本節に場所・用途・正本リポジトリ・version 追従ルールを記載する。認証 token・社内 host 名は書かない）。

# 直接参照パッケージ
`PackageReference` で直接参照する package。

| package | version | source | 用途（プロジェクト内での使用） | 更新方針 | 参照プロジェクト |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `System.Security.Cryptography.ProtectedData` | 8.0.0 | nuget.org | `key.dat` を DPAPI(LocalMachine) で保護（Windows。`Cupper.Core` のキーストア/暗号ユーティリティ） | .NET メジャーに追従（8.x 固定。.NET 9/10 移行時に合わせる） | `Cupper.Core` |
| `Microsoft.Data.Sqlite` | 10.0.8 | nuget.org | SQLite への手書き SQL アクセス（`Cupper.Data` の接続/トランザクション、`Cupper.Mail` の DB サービス） | .NET ランタイムに合わせメジャー追従。**`Cupper.Data` と `Cupper.Mail` で同一 version に揃える** | `Cupper.Data`, `Cupper.Mail` |
| `WixToolset.Dtf.CustomAction` | 5.0.2 | nuget.org | MSI の更新・削除時に、導入先から起動したトレイと受信サーバーを終了させる処理。.NET ランタイムが無くても動くよう .NET Framework 4.7.2 を使用 | WiX の更新時に合わせて確認 | `CupperActions` |
| `MailKit` | 4.16.0 | nuget.org | POP3 / IMAP / SMTP のメール送受信（`Cupper.Mail` のプロトコル/サービス） | セキュリティ修正を優先追従。`MimeKit` と version を整合させる | `Cupper.Mail` |

# 推移的依存パッケージ
直接参照から解決される依存（`dotnet list package --include-transitive` で確認）。**通常は直接追加しない**（直接参照の更新で追従させる）。

| package | 解決 version | 主な由来 |
| :--- | :--- | :--- |
| `Microsoft.Data.Sqlite.Core` | 10.0.8 | `Microsoft.Data.Sqlite` |
| `SQLitePCLRaw.bundle_e_sqlite3` | 2.1.11 | `Microsoft.Data.Sqlite` |
| `SQLitePCLRaw.core` | 2.1.11 | `Microsoft.Data.Sqlite` |
| `SQLitePCLRaw.lib.e_sqlite3` | 2.1.11 | `Microsoft.Data.Sqlite` |
| `SQLitePCLRaw.provider.e_sqlite3` | 2.1.11 | `Microsoft.Data.Sqlite` |
| `System.Memory` | 4.5.3 | `Microsoft.Data.Sqlite` |
| `MimeKit` | 4.16.0 | `MailKit` |
| `BouncyCastle.Cryptography` | 2.6.2 | `MailKit` / `MimeKit` |
| `System.Formats.Asn1` | 8.0.1 | `MailKit` / `MimeKit` |
| `System.Security.Cryptography.Pkcs` | 8.0.1 | `MailKit` / `MimeKit` |
| `System.Security.Cryptography.ProtectedData` | 8.0.0 | 直接参照（`Cupper.Core`）。他プロジェクトでは推移的 |

- `Cupper.App` は NuGet を直接参照しないが、`ProjectReference`（`Cupper.Mail`/`Cupper.Data` 経由）により上記の推移的依存を取り込む。

# 更新ルール
- **直接参照のみを更新**し、推移的依存は直接追加しない（直接参照の更新で追従させる）。やむを得ず固定する場合のみ直接参照に昇格し、理由を本書に残す。
- `Microsoft.Data.Sqlite` は `Cupper.Data` と `Cupper.Mail` で**必ず同一 version**にする（不一致は NuGet が高い方へ統一するため、明示的に揃える）。
- `MailKit` 更新時は `MimeKit`・`BouncyCastle.Cryptography` の整合を確認する（MailKit が依存元）。
- .NET メジャー更新（8→9 等）時は `Microsoft.*` / `System.*` を一括で見直す。
- 依存更新後は `README.md` / `CONFIG.md` / `SECURITY.md` と矛盾がないか確認する。脆弱性対応・ライセンス判断が必要な package は `SECURITY.md` またはライセンス関連ドキュメントへ判断を分離する。

# 確認コマンド
```powershell
# リポジトリルートをカレントディレクトリにして実行する（パスは相対）。
# 直接参照パッケージ
dotnet list Cupper.sln package
# 推移的依存を含む全依存
dotnet list Cupper.sln package --include-transitive
# 更新可能（新しい version がある）パッケージ
dotnet list Cupper.sln package --outdated
# 更新後の検証（警告0・エラー0 を完了条件とする）
dotnet restore Cupper.sln
dotnet build   Cupper.sln
```
