# 設定ファイル仕様（CONFIG.md）

Cupper（OSS：エンジン＋`cupper` CLI＋トレイ）が参照する設定・データファイルの配置とフォーマットをまとめる。
CLI とトレイは自分専用の設定ファイルを持たない。CupperStorm とは名前付きパイプで通信し、接続先は CupperStorm の配置先から決まる（[4. 環境変数](#4-環境変数開発検証用)）。CupperStorm の設定のうち4項目は、`cupper config` で表示・変更できる（[1. cupperstorm.json](#1-cupperstormjsoncupperstorm-の設定)）。

> 3.x の $ROOT は Storm 側のデータルート。CUPPER_HOME 指定時はその配下の bin\storm だけを使う（絶対パスで指定する）。未指定時は実行ファイルと同じフォルダー、配下の storm、隣接する storm、スタートメニューの CupperAgent.lnk のリンク先に隣接する ..\storm の順で CupperStorm.exe を探す。
>
> ℹ️ サーバ/クライアントアプリの設定ファイル（`cupperagent.json` / `ui_state.json`、`cupperstorm.json` の `cupper config` で扱わない項目）は別リポジトリの製品が持つもので、**本書の対象外**。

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
├── cupper_compose.json        # 作成中のメール（`cupper newmail`。作成中だけ存在）
├── DB\                        # メールDB（バックエンドが単独所有）
│   └── cupper_mail.db         #   メール本体（自動生成）
└── Storm\
    ├── config\
    │   └── cupperstorm.json   # CupperStorm の設定
    ├── logs\                  # CupperStorm のログ（既定の出力先）
    ├── DB\
    │   └── reputation.db      # ドメイン評判DB（Pro 管理・本書対象外）
    └── dat\
        ├── storm_proc.dat     # 起動ポート/トークンの受け渡し（暗号化・自動）
        └── key.dat.dpapi      # 暗号鍵（自動・共有。Windows 以外は key.dat）
```

- MSI で導入した CLI とトレイは `%LOCALAPPDATA%\Programs\Akatsukisoft\Cupper\bin`（トレイは配下の `tray`）に入る。データは置かず、上記の探索で見つけた CupperStorm の `$ROOT` を使う。

## 設定・データファイル一覧
| ファイル | 配置 | 役割 | 編集 |
| :-- | :-- | :-- | :-- |
| `cupperstorm.json` | `$ROOT\Storm\config\` | CupperStorm の設定 | `cupper config set`、または手動 |
| `cupper_mail.db` | `$ROOT\DB\` | メール本体DB（バックエンドが単独所有・自動生成） | 自動 |
| `reputation.db` | `$ROOT\Storm\DB\` | ドメイン評判DB（Pro＝CupperStorm が配布・更新・参照。OSS 単体では未使用） | 自動（Pro） |
| `storm_proc.dat` | `$ROOT\Storm\dat\` | バックエンドの起動ポート/トークンの受け渡し（暗号化・自動生成） | 自動 |
| `key.dat.dpapi` | `$ROOT\Storm\dat\` | 暗号鍵（Windows。DPAPI で保護・自動生成・共有） | 自動 |
| `key.dat` | `$ROOT\Storm\dat\` | 平文の暗号鍵（Windows 以外の保存形式。Windows では `cupper key import` の直後と旧版だけで、次の起動時に `key.dat.dpapi` へ移行して削除） | 自動 |
| `cupper_compose.json` | `$ROOT\` | `cupper newmail` で作成中のメール（宛先・本文・添付を平文で保持）。送信または `newmail clear` で削除 | 自動 |
| `cupperstorm_<yyyyMMdd>.log` | `LogDirectory`（既定 `$ROOT\Storm\logs\`） | CupperStorm のログ。通信別のログは `cupperstorm_pop3_` / `cupperstorm_imap4_` / `cupperstorm_smtp_` で始まる | 自動 |
| `tray.log` | `%LOCALAPPDATA%\Akatsukisoft\Cupper\logs\` | トレイの障害ログ | 自動 |

---

## 1. cupperstorm.json（CupperStorm の設定）
CupperStorm が起動時だけ読む JSON ファイル。変更は CupperStorm の再起動後に有効になる。`cupper config get` / `set` / `path` は CupperStorm の停止中でも使える（[COMMANDS.md](COMMANDS.md)）。

- 配置: `$ROOT\Storm\config\cupperstorm.json`。ここに無く `$ROOT\bin\storm\cupperstorm.json` があれば、そちらを読む。その場合 `config set` は中止するので、標準の場所へ移してから変更する。
- ファイルは無くてもよい（全項目が既定値になる）。`config set` は、無ければ標準の場所に作成し、ほかの項目は残して書き換える。
- コメントは使えない。項目名は `.` で区切った階層を表す（`Server.Ports.AsCommand` は `Server` → `Ports` → `AsCommand`）。値はすべて文字列で書く。

| 項目 | 必須 | 既定値 |
| :-- | :-- | :-- |
| [`LogDirectory`](#logdirectory) | 任意 | `$ROOT\Storm\logs` |
| [`Server.Ports.AsCommand`](#serverportsascommand) | 任意 | `65498` |
| [`Server.Ports.AsService`](#serverportsasservice) | 任意 | `65498` |
| [`Logging.LogLevel.Default`](#logginglogleveldefault) | 任意 | `Information` |

### LogDirectory
- CupperStorm のログの出力先フォルダ。絶対パスで指定する（`config set` に渡した相対パスは絶対パスに直して保存）。既存のファイルのパスは指定できない。
- 書き込めない場合は、`$ROOT\Storm\logs`、`$ROOT\bin\storm\logs`、`$ROOT\bin\storm` の順に使われる。`cupper log tail` と `config path` は、この順で実在する最初のフォルダを対象にする。
- ログにはメールアドレスや件名が含まれることがある。ほかのユーザーが読めないフォルダを指定する。
- 例: `cupper config set LogDirectory D:\CupperLogs`

### Server.Ports.AsCommand
- CupperStorm を通常のプロセスとして起動した場合の、HTTP の待ち受けポート（`localhost` のみ）。CLI とトレイの接続には使わない。
- 値は 1〜65535。1つ（`65498`）、カンマ区切りの複数候補（`45441,45442`）、範囲（`49500-49599`）、その組み合わせで指定できる。実際に使われたポートは `cupper status` の `port` で確認する。
- 例: `cupper config set Server.Ports.AsCommand 45441,49500-49599`

### Server.Ports.AsService
- CupperStorm を Windows サービスとして起動した場合の待ち受けポート。形式と範囲は `Server.Ports.AsCommand` と同じ。
- 例: `cupper config set Server.Ports.AsService 65498`

### Logging.LogLevel.Default
- 出力するログの最低レベル。`Trace`（最も詳細）/ `Debug` / `Information` / `Warning` / `Error` / `Critical` / `None`（出力しない）。`config set` では大文字と小文字を区別しない。
- 例: `cupper config set Logging.LogLevel.Default Warning`

### サンプル
```json
{
  "LogDirectory": "D:\\CupperLogs",
  "Server": {
    "Ports": {
      "AsCommand": "45441,49500-49599",
      "AsService": "65498"
    }
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information"
    }
  }
}
```

## 2. storm_proc.dat（自動生成・暗号化）
CupperStorm が起動時に確保したポートとトークンを書き込み、HTTP で接続するクライアント（CupperAgent など）が復号して接続先を得る受け渡しファイル。`cupper` CLI とトレイは名前付きパイプで通信するため、使わない。フォーマットは `Cupper.Core.StormProcDat`。**手動編集不可**。

- 配置: `$ROOT\Storm\dat\storm_proc.dat`
- 復号後の内容: `Port` / `UpdatedAt` / `Pid` / `ExePath` / `Version` / `Token`
- 暗号鍵: 同ディレクトリの鍵（次節。AES-GCM、全プロセス共有）
- 読み手は **PID 実在＋ExePath 一致**を照合し、クラッシュ残骸を無効化（PID 再利用耐性）。

## 3. key.dat.dpapi / key.dat（自動生成）
暗号鍵ファイル（32バイトの鍵）。`Cupper.Core.CryptoUtil`（AES-256-GCM）が使用し、保存済みのパスワードと `storm_proc.dat` の暗号化に使う。Windows では DPAPI(LocalMachine) で保護した `key.dat.dpapi`、それ以外では平文の `key.dat` に保存する。詳細は [SECURITY.md](SECURITY.md)。

- 読み込みの優先順: 環境変数 `CUPPERMAIL_ENCRYPTION_KEY` → `key.dat.dpapi`（Windows のみ）→ `key.dat`（Windows では `key.dat.dpapi` へ移行して削除）→ 新規生成。
- 新規生成するのは、鍵がどこにもない場合だけ。鍵ファイルがあるのに読めない場合（破損、別の PC の鍵、権限不足など）は、上書きせずにエラーで止まる。CupperStorm も起動せず、理由をログに書く（`cupper log tail` で確認できる）。
  - `cupper key export` で書き出した鍵がある場合: 読めない鍵ファイルを別の場所へ移し、`cupper key import <file>` を実行する。
  - 書き出した鍵がない場合: 読めない鍵ファイルを別の場所へ移して起動すると、新しい鍵ができる。メールのパスワードは登録し直す。
- ⚠️ 鍵を失うか、別の鍵に変わると、保存済みのパスワードを復号できない。別の PC へ移す場合は `cupper key export` / `import` を使う。
- どの鍵が使われるかは `cupper key status` で確認できる。

## 4. 環境変数（開発・検証用）
通常運用（発行済みバイナリ）では**いずれも設定不要**。開発時のパス上書きや、実運用プロセスと衝突させない隔離実行（スモークテスト等）で使う。未設定・空白のみの値は無視され、既定動作になる。

| 変数 | 役割 | 未設定時（既定） |
| :-- | :-- | :-- |
| `CUPPER_HOME` | `$ROOT` を絶対パスで上書きする（`Cupper.Core.CupperHome`）。解決順は (1) コードによる明示指定 → (2) 本変数 → (3) 実行ファイル相対 → (4) 実行ディレクトリ。CLI の `key` / `config` / `log` / `db migrate` / `db restore` は、見つけた CupperStorm の `$ROOT` を (1) で指定する（本変数があればその配下だけを探す） | CLI とトレイは見つけた CupperStorm の `$ROOT`。CupperStorm は実行ファイル位置から相対で決定 |
| `CUPPER_MAILDB` | メールDB ファイルのパスを絶対パスで上書きする（`Cupper.Data.MailDbConnection`）。DB 切り替えは再起動方式（起動中の切り替えは不可）。CLI の `db migrate` / `db restore` / `config path` にも効くため、CupperStorm と同じ値にする | `$ROOT\DB\cupper_mail.db` |
| `CUPPER_PIPE_SUFFIX` | 名前付きパイプ名に「`.サフィックス`」を付与する（`Cupper.Core.Ipc.CupperPipe`。例: `smoke1` → `cupper.storm.cmd.smoke1`）。実運用の CupperStorm と衝突しない隔離ペア（CupperStorm＋CLI）の起動用 | 配置先ごとの名前（`cupper.storm.cmd.<$ROOT のハッシュ>`） |
| `CUPPERMAIL_ENCRYPTION_KEY` | 暗号鍵を直接指定する（Base64 にした32バイト）。鍵ファイルより優先する。形式が正しくなければ警告を記録し、鍵ファイルを使う | 鍵ファイル（前節）を使用 |

> ⚠️ `CUPPERMAIL_ENCRYPTION_KEY` は秘密情報。同じデータを使うすべてのプロセスに同じ値を設定する。値を文書やログに残さない。
> ⚠️ `CUPPER_PIPE_SUFFIX` は**接続する側（`cupper` CLI）と待ち受ける側（CupperStorm）の両方に同じ値**を設定すること。片側だけに設定すると CLI がサービスに接続できない。
> ⚠️ 隔離実行では `CUPPER_HOME`（または `CUPPER_MAILDB`）も併せて隔離先へ向け、実運用 DB を共有しないこと（DB はバックエンドの単独所有が前提）。
> 未設定時のパイプ名は CupperStorm の `$ROOT` から決まり、別の配置先（Standard と Free など）の CupperStorm には接続しない。トレイと CLI は `CUPPER_HOME`、なければ見つけた `CupperStorm.exe` の2つ上のフォルダーを `$ROOT` とする。
> 固定名 `cupper.storm.cmd` で待ち受ける旧版の CupperStorm（0.3.0.1 以前）には接続できない。更新の前に旧版のトレイまたは CLI で停止し、CupperStorm・CupperAgent・トレイ・CLI を同時に更新する。
> トレイと CLI は同じパイプの status / stop を共有。隔離用サフィックスは対応する Storm でのみ使用する。
> 接続は Windows の CurrentUserOnly を使う。
> トレイのメニュー「サインイン時にトレイと CupperStorm を起動」は、レジストリの `HKCU\Software\Microsoft\Windows\CurrentVersion\Run` の値 `CupperTray` に保存する。
> 旧 2.x の Windows 版は CLI と受信サーバーのデータルートを %LOCALAPPDATA%\Akatsukisoft\Cupper\data に置く。開発用 CUPPER_HOME があれば優先する。旧受信サーバーの警告とエラーは `$ROOT\Storm\Logs\service.log` に残る（起動時に 5 MB を超えていれば `service.log.1` へ退避）。
