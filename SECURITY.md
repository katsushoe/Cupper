# Cupper セキュリティ要件（プロジェクト固有）

一般的なセキュリティ標準（秘密情報の扱い・入力検証・パラメータ化・破壊的操作の確認・
ローカルサーバの Host/Origin＋トークン保護・WebView 隔離・ブリッジのホワイトリスト化など）は
**共通 `SECURITY.md`（`~/.claude/SECURITY.md`）を正**とする。本書はそれを前提に、
本リポジトリ（OSS：エンジン＋`cupper` CLI＋常駐サービス）の**固有の脅威・実装・ファイル/クラスの具体**のみを記す。

## 脅威モデル・前提
- 既定は**スタンドアロン（ローカル完結）**。メール本文・認証情報・DB はユーザー PC 内に置く。
- 信頼境界：同一ユーザーで動く Cupper 各プロセスは相互に信頼。
- 主な懸念：同一PCの悪意あるWeb/プロセスからのローカルAPI悪用、DB・鍵の持ち出しによる復号。

## ローカル HTTP サーバ基盤（実装）
- バインドは `http://localhost:<port>/` のみ。ポートはスペックから選定し `storm_proc.dat`（暗号）に記録。
- `Cupper.Http.LocalHttpServer` の requestGate：
  - 全リクエストで `Host` を `localhost`/`127.0.0.1`/`::1` に限定（DNSリバインド対策）。
  - 静的ファイル・REST いずれも Host 検証を通す。
- API のトークン認証（Origin 同一＋ヘッダトークン）は、HTTP サーバ基盤上にアプリ側が実装する（本リポジトリの基盤はゲートのフックを提供）。

## 認証情報・暗号鍵（実装）
- メールパスワードは **AES-256-GCM**（`Cupper.Core.CryptoUtil`）。
- 鍵 at-rest：Windows は **DPAPI（LocalMachine）＋アプリ固有エントロピー**でラップした `key.dat.dpapi`（**別PCで復号不可**／同一PCはサービス・ユーザー双方で復号可）。非 Windows は平文 `key.dat`。
  - エントロピー付与により、同一PC上の他プロセスが素の `ProtectedData.Unprotect(…, null, LocalMachine)` を呼ぶだけでは鍵を復元できない（エントロピーはバイナリ埋め込みのため難読化の底上げ。根本対策は鍵ラップ設計＝将来項目）。
  - 併せて `key.dat.dpapi` に **SYSTEM / Administrators / 作成ユーザー限定の DACL** をベストエフォートで付与（別の非管理者ユーザーで Agent を実行する構成では読み取り許可の追加が必要）。
- 鍵解決順：環境変数 `CUPPERMAIL_ENCRYPTION_KEY` → `key.dat.dpapi`（旧エントロピー無し形式は読み込み時に自動移行・鍵バイト不変） → 旧 `key.dat`（起動時に自動で DPAPI 移行・鍵バイト不変） → 新規生成。
- 移行：`CryptoUtil.ExportPlainKey(path)` で平文鍵を書き出し db と移送、**移行後は平文鍵を削除**。
- `--dathash` は非機密ハッシュのみ（秘密は引数で渡さない）。

## storm_proc.dat（整合性）
- 暗号化 `$ROOT\Storm\dat\storm_proc.dat`（Port/UpdatedAt/Pid/ExePath/Version/Token）。フォーマットは `Cupper.Core.StormProcDat`。
- 読み手は **PID 実在＋ExePath 一致**を照合し、クラッシュ残骸を無効化（PID 再利用耐性）。起動時クリア・shutdown/stop 削除で「存在＝待ち受け中」を維持。

## データアクセス（実装）
- SQL は `DbParameter` バインド。**一覧カラム等の可変要素はホワイトリスト**経由で SQL へ文字列連結しない。

## プロセス / 単一起動
- CupperService は名前付き Mutex で多重起動防止（DB 単一所有・単一ライタの前提を守る）、バックエンドサーバはポート単位 Mutex。
- Windows サービス版（LocalSystem）のコマンドパイプは **DACL を SYSTEM／Administrators のみ**に限定する（他ユーザー・Everyone は不可）。CLI は接続後に**パイプの所有者が SYSTEM であること**を確認し、同名パイプの先取り（なりすまし）を拒否する。対話起動の CupperService は従来どおり `CurrentUserOnly`。
- 多重起動の排他 Mutex は `Global\`（全セッション共通）。サービスと対話セッションの CupperService が同一 DB を二重に開かない。
- サービス登録/解除・起動停止は**管理者実行前提**（`sc` 直接実行・権限不足は案内）。運用 GUI（別リポジトリの CupperControl）は非管理者ではサービス操作を無効化する。

## 将来（設計方針）
- オンライン基盤：アプリ＋セッションの2トークン、TLS、HttpOnly+Secure+SameSite Cookie、短命セッション。

## 既知の残課題（TODO 連動）
- `cupper_mail.db` は at-rest 平文（停止時保護は対象外）。移行用 CLI（`cupper key export` 等）の導線整備。
