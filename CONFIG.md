# 設定ファイル仕様（CONFIG.md）

Cupper（OSS：エンジン＋`cupper` CLI＋常駐サービス）が参照する設定・データファイルの配置とフォーマットをまとめる。
本リポジトリはヘッドレス構成で、固有のユーザー設定ファイルを持たない（`cupper` CLI は接続先を `storm_proc.dat` から自動取得する）。

> 3.x の $ROOT は Storm 側のデータルート。CUPPER_HOME 指定時はその配下の bin\storm を使う。未指定時は実行ファイルと同じフォルダー、配下の storm、隣接する storm、スタートメニューの CupperAgent.lnk のリンク先に隣接する ..\storm の順で CupperStorm.exe を探す。
>
> ℹ️ サーバ/クライアントアプリの設定ファイル（`cupperstorm.json` / `cupperagent.json` / `ui_state.json`）は別リポジトリの製品が持つもので、**本書の対象外**。

## 配置構成
設定・データファイルは実行バイナリ（`bin`）とは分離し、`$ROOT` 配下に永続化する（`bin` 内に置くとリビルド／再発行で消えるため）。

```text
$ROOT\
├── bin\                       # 実行ファイル
│   ├── cupper.exe             #   cupper CLI（ルートの 1 つ上）
│   ├── tray\                  # CupperTray
│   ├── ctl\                   #   CupperControl 運用 GUI（別リポジトリ・2 つ上）
│   ├── storm\                 #   CupperStorm（非公開・2 つ上）
│   └── agent\                 #   CupperAgent（非公開・2 つ上）
├── DB\                        # メールDB（バックエンドが単独所有）
│   └── cupper_mail.db         #   メール本体（自動生成）
└── Storm\
    ├── DB\
    │   └── reputation.db      # ドメイン評判DB（Pro 管理・本書対象外）
    └── dat\
        ├── storm_proc.dat     # 起動ポート/トークンの受け渡し（暗号化・自動）
        └── key.dat            # 暗号鍵（自動・共有）
```

## 設定・データファイル一覧
| ファイル | 配置 | 役割 | 編集 |
| :-- | :-- | :-- | :-- |
| `cupper_mail.db` | `$ROOT\DB\` | メール本体DB（バックエンドが単独所有・自動生成） | 自動 |
| `reputation.db` | `$ROOT\Storm\DB\` | ドメイン評判DB（Pro＝CupperStorm が配布・更新・参照。OSS 単体では未使用） | 自動（Pro） |
| `storm_proc.dat` | `$ROOT\Storm\dat\` | バックエンドの起動ポート/トークンの受け渡し（暗号化・自動生成） | 自動 |
| `key.dat` | `$ROOT\Storm\dat\` | 暗号鍵（自動生成・共有） | 自動 |

---

## 1. storm_proc.dat（自動生成・暗号化）
バックエンドサーバが起動時に確保ポート/トークンを書き込み、`cupper` CLI 等のクライアントが復号して接続先を得る受け渡しファイル。フォーマットは `Cupper.Core.StormProcDat`。**手動編集不可**。

- 配置: `$ROOT\Storm\dat\storm_proc.dat`
- 復号後の内容: `Port` / `UpdatedAt` / `Pid` / `ExePath` / `Version` / `Token`
- 暗号鍵: 同ディレクトリの `key.dat`（AES-GCM、全プロセス共有）
- 読み手は **PID 実在＋ExePath 一致**を照合し、クラッシュ残骸を無効化（PID 再利用耐性）。
- `cupper --port <n>` で接続ポートを上書き可能（既定は本ファイルの値）。

## 2. key.dat（自動生成）
暗号鍵ファイル。`Cupper.Core.CryptoUtil`（AES-256-GCM）が使用し、Windows では DPAPI(LocalMachine) で保護（`key.dat.dpapi`）。詳細は [SECURITY.md](SECURITY.md)。

## 3. 環境変数（開発・検証用）
通常運用（発行済みバイナリ）では**いずれも設定不要**。開発時のパス上書きや、実運用プロセスと衝突させない隔離実行（スモークテスト等）で使う。未設定・空白のみの値は無視され、既定動作になる。

| 変数 | 役割 | 未設定時（既定） |
| :-- | :-- | :-- |
| `CUPPER_HOME` | `$ROOT` を絶対パスで上書きする（`Cupper.Core.CupperHome`）。解決順は (1) コードによる明示指定（テスト用）→ (2) 本変数 → (3) 実行ファイル相対 → (4) 実行ディレクトリ | 実行ファイル位置から相対で決定 |
| `CUPPER_MAILDB` | メールDB ファイルのパスを絶対パスで上書きする（`Cupper.Data.MailDbConnection`）。DB 切り替えは再起動方式（起動中の切り替えは不可） | `$ROOT\DB\cupper_mail.db` |
| `CUPPER_PIPE_SUFFIX` | 名前付きパイプ名に「`.サフィックス`」を付与する（`Cupper.Core.Ipc.CupperPipe`。例: `smoke1` → `cupper.storm.cmd.smoke1`）。実運用の CupperStorm と衝突しない隔離ペア（CupperStorm＋CLI）の起動用 | 配置先ごとの名前（`cupper.storm.cmd.<$ROOT のハッシュ>`） |

> ⚠️ `CUPPER_PIPE_SUFFIX` は**接続する側（`cupper` CLI）と待ち受ける側（CupperStorm）の両方に同じ値**を設定すること。片側だけに設定すると CLI がサービスに接続できない。
> ⚠️ 隔離実行では `CUPPER_HOME`（または `CUPPER_MAILDB`）も併せて隔離先へ向け、実運用 DB を共有しないこと（DB はバックエンドの単独所有が前提）。
> 未設定時のパイプ名は CupperStorm の `$ROOT` から決まり、別の配置先（Standard と Free など）の CupperStorm には接続しない。トレイと CLI は `CUPPER_HOME`、なければ見つけた `CupperStorm.exe` の2つ上のフォルダーを `$ROOT` とする。
> 固定名 `cupper.storm.cmd` で待ち受ける旧版の CupperStorm（0.3.0.1 以前）には接続できない。更新の前に旧版のトレイまたは CLI で停止し、CupperStorm・CupperAgent・トレイ・CLI を同時に更新する。
> トレイと CLI は同じパイプの status / stop を共有。隔離用サフィックスは対応する Storm でのみ使用する。
> 接続は Windows の CurrentUserOnly を使う。
> トレイの障害ログは %LOCALAPPDATA%\Akatsukisoft\Cupper\logs\tray.log。
> 旧 2.x の Windows 版は CLI と受信サーバーのデータルートを %LOCALAPPDATA%\Akatsukisoft\Cupper\data に置く。開発用 CUPPER_HOME があれば優先する。旧受信サーバーの警告とエラーは `$ROOT\Storm\Logs\service.log` に残る（起動時に 5 MB を超えていれば `service.log.1` へ退避）。
