# DOCUMENTS.md Version

2026.12.18

この文書は、Cupper（OSS）リポジトリのディレクトリ構成と、Git管理ドキュメントの正本配置を管理する正本である。
文書名だけで参照されたドキュメント（例: `CONFIG.md` を更新する）の正本パスは、本書で解決する。

パスはすべて**リポジトリルートからの相対**で記載する。開発マシン固有の絶対パスは記載しない。

## 配置方針

- Git管理ドキュメント（公開）は**リポジトリルート直下**に置く。
- Git管理外ドキュメント（仕様、進捗、計画、シナリオなどの内部資料）は `.local/` 直下に置き、`.gitignore` で除外する。中間の汎用 `docs/` フォルダは作らない。
- 進捗グラフなどの成果物は用途別サブフォルダ（`.local/progress/`）に置く。
- 公開ドキュメント（`README.md` / `CONFIG.md` / `PACKAGES.md` / `COMMANDS.md` / `SECURITY.md`）から `.local/` 配下の資料へリンクしない。
- 秘密情報の実値、実ホスト名、実ユーザー名、実顧客情報、鍵・DB などのバイナリはドキュメントへ記載しない。

## プロジェクト内ディレクトリ構成

| パス | Git管理 | 用途 |
| :--- | :--- | :--- |
| `.` | Yes | リポジトリルート。入口ドキュメント、公開ドキュメント、`Cupper.sln` を置く。 |
| `src/` | Yes | ソースコード。`Cupper.Core` / `Cupper.Data` / `Cupper.Http` / `Cupper.Mail` / `Cupper.App` / `CupperCommand` / `CupperService` / `CupperTray` の8プロジェクト。 |
| `installer/` | Yes | ユーザー別 MSI の WiX 定義、発行と検証スクリプト。 |
| `tests/` | Yes | テストプロジェクト。`Cupper.Data.Tests`。 |
| `.local/` | No | Git管理外の内部ドキュメント（製品方針、仕様、進捗、計画、シナリオ）を置く。 |
| `.local/progress/` | No | 進捗グラフなどの成果物を置く。 |
| `.local/change_requests/` | No | 本リポジトリのタスクが他プロジェクトへ出す変更依頼書（`CR-*.md`）を置く。 |
| `bin/` `obj/` `.vs/` `Logs/` | No | ビルド生成物、IDE 生成物、ログ。 |

## プロジェクト内ドキュメント一覧

| 文書名 | 正本パス | Git管理 | 用途 |
| :--- | :--- | :--- | :--- |
| `README.md` | `README.md` | Yes | 製品概要、構成、クイックスタート、公開ドキュメントへの入口。 |
| `DOCUMENTS.md` | `DOCUMENTS.md` | Yes | ディレクトリ構成とドキュメント正本配置の一覧（本書）。 |
| `CONFIG.md` | `CONFIG.md` | Yes | 設定ファイルの配置、項目、型、既定値、サンプル。 |
| `PACKAGES.md` | `PACKAGES.md` | Yes | 直接参照・推移的依存パッケージ、package source、更新ルール、確認コマンド。 |
| `COMMANDS.md` | `COMMANDS.md` | Yes | ビルド・実行・発行手順と `cupper` CLI の仕様・サンプル。 |
| `SECURITY.md` | `SECURITY.md` | Yes | セキュリティ方針、秘密情報の扱い、脆弱性報告窓口。 |
| `LICENSE` | `LICENSE` | Yes | Apache License 2.0 の本文。 |
| `NOTICE` | `NOTICE` | Yes | Apache License 2.0 に基づく告知。 |

## `.local/` の扱い（Git管理外）

- `.local/` は `.gitignore` により除外されており、OSS 配布物には**含まれない**。
- `.local/` 配下の各文書は「一時メモ」ではなく、それぞれの領域の**正本**として扱う（製品方針、仕様、進捗、短期タスク、テストシナリオ）。
- `.local/` 配下の文書一覧は `.local/DOCUMENTS.md` を正本とする。本書では個別の文書名を列挙しない。
- 秘密情報を含み得るため、`.local/` の内容を公開ドキュメントへ転記しない。

## 更新ルール

- 継続運用するドキュメントまたは成果物を追加、削除、移動、名称変更した場合は、**同じ作業で本書を更新**する。
- 更新時は先頭の `DOCUMENTS.md Version` を更新する。
- 配布対象ファイル（本書を含む Git管理ドキュメント）には、開発マシン固有の絶対パスを記載しない。
