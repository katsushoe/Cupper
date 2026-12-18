# Cupper

**Cupper のオープンソース・メールエンジン＋CLI。** 複数のメールアカウント（POP3 / IMAP / SMTP）をローカル SQLite に保存し、全文検索・ビューフォルダ（保存検索）・拡張属性を提供する、画面を持たないヘッドレスのメール基盤。

- ライセンス: **Apache License 2.0**
- 提供形態: 再利用可能なエンジン SDK ＋ `cupper` CLI ＋ 非表示の受信サーバー ＋ Windows 用トレイアプリ。GUI クライアント・Web UI・運用 GUI・AI/RAG は別途提供。

## ドキュメント
| ファイル | 内容 |
|---|---|
| [DOCUMENTS.md](DOCUMENTS.md) | ディレクトリ構成とドキュメント正本配置の一覧 |
| [PACKAGES.md](PACKAGES.md) | パッケージ（プロジェクト/アセンブリ）一覧と詳細・依存関係 |
| [CONFIG.md](CONFIG.md) | 設定ファイル仕様（`$ROOT` 配置 / `key.dat` / `storm_proc.dat` ほか） |
| [COMMANDS.md](COMMANDS.md) | ビルド・実行・発行・`cupper` CLI |
| [SECURITY.md](SECURITY.md) | セキュリティ方針・注意事項 |

> 製品ビジョン・仕様・進捗などの設計ドキュメントは非公開で別管理しています（本リポジトリには含みません）。

## 構成（概要）
Windows ではスタートメニューの「Cupper」から受信サーバーを非表示で起動し、通知領域のアイコンから起動・停止・再起動できます。
- **Cupper.Core / Cupper.Data / Cupper.Http / Cupper.Mail / Cupper.App** — 共有基盤（ログ/DI/JSON/並行処理/IPC契約・DB接続・HTTPサーバ基盤・メールドメイン・データ層ファサード）。
- **CupperCommand** — `cupper` CLI（薄いパイプクライアント。データコマンドを CupperService へ取り次ぎ、プロセス/サービス制御も担う）。
- **CupperTray** — ログオンユーザーのメール受信サーバーを操作するトレイアプリ。
- **CupperService** — OSS バックエンドの常駐サービス（DB を所有し全データコマンドを実行＋バックグラウンド定期受信。名前付きパイプで `cupper` から制御）。

### `Cupper.Http` の利用契約

`LocalHttpServer` はWindows URL ACLを必要としないKestrelを使用し、`127.0.0.1`と`::1`だけで待ち受ける。利用側の実行プロジェクトには次の共有フレームワーク参照が必要になる。

```xml
<FrameworkReference Include="Microsoft.AspNetCore.App" />
```

- 起動: `await server.StartAsync(cancellationToken)`。両ループバックの待受開始に成功した場合だけ`true`を返す。
- 起動失敗: `false`を返し、部分的に開始したリスナーを破棄する。利用側は成功確認後に稼働情報を永続化する。
- 停止: `await server.StopAsync(cancellationToken)`。未起動時および起動失敗後も安全に呼び出せる。
- request gate: `Func<HttpRequestInfo, int>`。`0`は許可、その他はルーティング前に返すHTTPステータスコードを表す。

## クイックスタート（開発）
```powershell
# リポジトリルートで実行する（パスはリポジトリルートからの相対）
# ビルド
dotnet build Cupper.sln
# CLI（cupper）でデータ操作・バックエンド制御
dotnet run --project src\CupperCommand\CupperCommand.csproj -- status
```
ランタイムのベース（ルート `$ROOT`＝インストール先）は**実行ファイルの位置から相対**で決まる（`cupper.exe`＝1つ上、各コンポーネント＝2つ上）。インストール先は利用者が決めるもので、固定の既定パスはない。発行済みバイナリで実行すれば環境変数の設定は不要。詳細は [COMMANDS.md](COMMANDS.md) / [CONFIG.md](CONFIG.md)。

## 保存オプション（サーバ側メール削除）の仕様と既知の制約
アカウントの保存オプション（保存しない／日数／件数／スター保護）に基づき、期限切れメールを**サーバから削除**して容量を確保する（ローカル DB が正本。削除前に本文・添付をローカルへ保存してから消す）。POP3 / IMAP の両方に対応。

- **IMAP の削除は全クライアント共通**: IMAP はサーバ上のメールボックスを全端末で共有するため、削除されたメールはスマホ等の他の IMAP クライアントからも見えなくなる（POP3 と違い他端末に波及する）。
- **対象は INBOX のみ**（現行 IMAP 実装のスコープ）。実装は標準の `\Deleted`＋EXPUNGE（UIDPLUS 対応サーバは対象 UID のみ確定。非対応サーバはフォルダ全体の EXPUNGE にフォールバック）。
- **既知の制約（Gmail）**: Gmail はラベルモデルのため、既定設定（自動消去 ON）では INBOX への `\Deleted`＋EXPUNGE が「受信トレイラベルを外す＝アーカイブ」と解釈され、メール実体は「すべてのメール」に残り**サーバ容量は減らない**。完全に削除するには Gmail 側の設定変更が必要:
  > Gmail 設定 →「メール転送と POP/IMAP」→ 自動消去を **OFF** にし、「最後の表示可能な IMAP フォルダから削除されたメールの扱い」を「**完全に削除する**」（またはゴミ箱へ移動）に変更。

  ベンダー固有の分岐（`[Gmail]/ゴミ箱` への MOVE 等）は実装しない方針。

## ライセンス
本プロジェクトは **Apache License 2.0** の下で提供されます。全文は [LICENSE](LICENSE) を参照してください。

```
Copyright 2026 Akatsukisoft

Licensed under the Apache License, Version 2.0 (the "License");
you may not use this file except in compliance with the License.
You may obtain a copy of the License at

    http://www.apache.org/licenses/LICENSE-2.0
```
