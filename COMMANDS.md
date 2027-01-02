# Cupper コマンド・ビルド・実行・発行

AI が自己検証する際の正コマンドと、`cupper` CLI / 運用コマンドをまとめる。**警告0・エラー0**を完了条件とする（個人共通ルール準拠）。
本リポジトリ（OSS）はエンジン＋`cupper` CLI＋トレイで構成する。サーバ/クライアントアプリ・運用 GUI のビルド・発行は別リポジトリの製品が持ち、本書の対象外。

# ビルド・テスト
> パスはすべて**リポジトリルートからの相対**で記載する。コマンドはリポジトリルートをカレントディレクトリにして実行する。

| 操作 | コマンド |
| :--- | :--- |
| **ソリューションビルド** | `dotnet build Cupper.sln` |
| **単一プロジェクト** | `dotnet build src\CupperCommand\CupperCommand.csproj` |
| **クリーン** | `dotnet clean Cupper.sln` |
| **テスト** | `dotnet test Cupper.sln`（テストは `tests\Cupper.Data.Tests`） |

# 実行（開発環境）
> ℹ️ **ルート `$ROOT` は実行ファイルの位置から相対**で決まる（`cupper.exe`＝`$ROOT\bin` の 1 つ上、各コンポーネント＝`$ROOT\bin\<name>` の 2 つ上）。**発行済みバイナリ（`$ROOT\bin\...`）で実行すれば設定は不要**。`dotnet run` や VS からの起動（出力が `bin\Debug\...`）では相対が `$ROOT` にならないため、**開発時は発行済みバイナリで動かす**。どうしても `dotnet run` / VS でルートを固定したい場合は、環境変数 `CUPPER_HOME` に自分のインストール先を設定する（`launchSettings.json` には固有パスを持たせない）。

- **cupper（CLI）**: `CupperCommand` をビルドして使用。下記のバックエンド制御・データ操作を行う。
  - `dotnet run --project src\CupperCommand\CupperCommand.csproj -- status`

# cupper CLI
`cupper`（実体は `CupperCommand`、`exe` 名は `cupper`）でバックエンドサーバを制御する。

| コマンド | 役割 |
| :--- | :--- |
| `cupper start` | バックエンドサーバを起動 |
| `cupper stop` | バックエンドサーバを停止（グレースフル） |
| `cupper status` | 稼働状態の確認 |
| `cupper kill` | 強制停止 |

- Windows では CLI とトレイのどちらからも同じユーザーの受信サーバーを操作できる。
- CupperStorm とは名前付きパイプで通信する（TCP ポートは使わない）。接続先は CupperStorm の配置先（`$ROOT`）ごとに決まる。詳細は `CONFIG.md`。

# cupper CLI 全機能リファレンス（仕様）
`cupper` はバックエンドの**全機能を CLI から実行できる**ことを目標とする（画面の描画以外のすべて）。GUI に依存せずヘッドレスで運用・自動化・他フロント連携できることを保証する。

> 本書に載せるコマンドとオプションは、すべて実装済み（2026-12-27 に実装と照合）。

## 共通規約
- 形式：`cupper <群> <動作> [引数] [--オプション]`（git 風サブコマンド）。
- **出力形式**：データコマンドの結果は常に JSON で標準出力に出す（形式を選ぶオプションはない）。エラーは標準エラーに出す。`start` / `stop` / `version` / `help` / `key` / `log tail` は文字列で出力する。
- **破壊的操作**（`account remove`、`view remove`、`attr remove`、`mail delete --hard`、`db restore` など）は、`-y`（`--yes`）がなければ実行せずに中止する。対話式の確認は出さない。
- **オプションの順序**：値を取らないオプション（`--hard`、`--dry-run`、`--add` など）の直後に語を書くと、そのオプションの値とみなしてエラーにする。値を取らないオプションは最後に書く（例：`newmail to <addr> --add`）。`-y` はどこに書いてもよい。
- ⚠️ 3.1.7.0 以前の CLI では、`-y` も直前のオプションの値として扱われる。`send newmail --dry-run -y` は**実際に送信され**、`mail delete <id> --hard -y` はごみ箱への移動になる。3.1.7.0 以前では `-y` を前に書く。
- 未対応のオプション、余分な引数、値を取らないオプション（`--dry-run` / `--hard` など）に付けた値は、何も実行せずエラーにする（終了コード `1`）。
- 値を取るオプションの値を省いた場合もエラーにする（例：`send ... --subject --body x`）。空にするには `""` を書く。値を省けるのは `--text`（`newmail body`）、`--password`、`--recv-ssl`、`--smtp-ssl` だけ。
- ⚠️ 3.1.7.2 以前の CLI では、`send` などで値を省くと、値が `true` になる（件名が「true」のメールが送信される）。
- ⚠️ 3.1.7.1 以前の CLI では、多くのデータコマンドがこれらを無視する。`send newmail --dryrun` のように `--dry-run` を打ち間違えると**実際に送信される**。
- **対象解決**：環境変数 `CUPPER_HOME`、なければ見つけた CupperStorm の配置先を対象にする（`CONFIG.md`）。コマンドのオプションでは指定できない。
- **実行モデル**：データコマンドは**常駐サービス `CupperStorm` に転送**して実行する（CupperStorm が DB を単一所有＝単一ライタで競合なし）。**CupperStorm が未起動ならエラー**（`cupper start` で起動）。stdin やローカルファイルパスは CLI 側で読み込み・絶対パス化してから転送する。
- **終了コード**：`0` 成功、`1` 失敗（引数の誤りを含む）、`3` CupperStorm に接続できない、`4` 通信エラー、`6` `kill` の失敗、`7` メールDB が使用中（`db migrate` / `db restore`）。`status` と `kill` は、停止中でも `0` を返す。起動処理中などで応答できないとき、`status` は `Unresponsive` を表示して `0`、`kill` は停止できず `6` を返す。
- AI/RAG・要約・意味検索などの拡張機能は本 CLI の対象外（別レイヤ＝API スキルとして提供）。

## プロセス制御
| コマンド | 役割 |
| :--- | :--- |
| `cupper start` | バックエンドサーバを起動 |
| `cupper stop` | グレースフル停止 |
| `cupper kill` | 強制停止 |
| `cupper status` | 稼働状態＋ping 往復ms。停止中は `Stopped`、起動処理中や高負荷で応答できないときは `Unresponsive`（3.1.7.4 以前は `Stopped`） |
| `cupper ping` | 疎通確認 |
| `cupper version` / `-v` / `--version` | バージョン表示 |
| `cupper help` / `-h` / `--help` | ヘルプ |

## CupperStorm とトレイ（3.x）

旧 service start / stop / status は start / stop / status と同じ Storm 操作を行う。トレイ起動時に Storm が応答すれば再利用し、未起動なら起動する。右クリックで状態更新・起動・停止・再起動を選べる。「トレイのみ終了」は Storm を停止しない。
左ダブルクリックは Storm の status 応答を確認してからスタートメニューの CupperAgent を開く。既存の Storm に接続した Agent は終了時にその Storm を停止しない。Agent から直接起動した場合の終了処理、起動画面の表示時間、定期受信は別配布の Agent と Storm の版に依存する。
「サインイン時にトレイと CupperStorm を起動」は任意。ユーザーの Run キーに登録し、更新時は維持、アンインストール時に削除する。
データコマンドには Storm 側で Cupper.App.CliData.App に既存ファサードを設定し、DataHandler に CliData.HandleAsync を登録する必要がある。未対応の版は未知のコマンドを返す。
## account（アカウント管理）
| コマンド | 役割 |
| :--- | :--- |
| `cupper account list` | アカウント一覧 |
| `cupper account show <id>` | 詳細表示（パスワードは表示しない） |
| `cupper account add --name <n> --email <a> --recv pop3\|imap --recv-host <h> --smtp-host <h> --password [<pw>] [--recv-port <p>] [--recv-ssl [方式]] [--smtp-port <p>] [--smtp-ssl [方式]]` | アカウント追加（受信トレイ/送信済み/ごみ箱を自動生成） |
| `cupper account edit <id> [--任意項目...]` | 指定した項目だけを変更（受信方式 `--recv` は変更不可） |
| `cupper account remove <id> -y` | 削除（受信済みメールは残る） |
| `cupper account test <id>` | 受信/送信サーバへの接続・認証テスト（メールの取得・送信はしない） |
| `cupper account options <id> [--set key=value ...]` | 保存期限・表示・署名の設定を表示。`--set` を付けると、指定した項目だけを変更 |

- `--password` は値を省略すると、画面に表示せずに入力を求める（リダイレクト時は標準入力の1行を読む）。値を直接書くとコマンド履歴に残る。
- SSL の方式は `ssl`（値を省略した場合）/ `starttls` / `auto` / `none`。追加時の既定は受信が `ssl`（IMAP 993・POP3 995）、送信が `starttls`（587）。方式だけを変えると、ポートもその方式の標準になる。
- ログイン名には受信・送信ともメールアドレスとパスワードを使う。`--user` / `--smtp-user` はメールアドレスと同じ値だけを受け付け、送信専用のパスワードには対応しない。
- 追加したアカウントは次の定期受信から受信する。起動中の CupperAgent の画面には、アカウントを読み直すまで反映されない。

`account options` の項目（`--set` は `--set a=1 b=2` とも `--set a=1 --set b=2` とも書ける）:

| 項目 | 値 |
| :--- | :--- |
| `saving` | メールサーバーに残すメール。`by-date`（`saving-days` 日を過ぎたら削除）/ `by-count`（新しい `saving-mails` 通だけ残す）/ `starred`（スター付きだけ残す）/ `none`（残さない） |
| `saving-days` / `saving-mails` | 0〜100。0 は削除しない |
| `junk-days` | 迷惑メールを自動で削除するまでの日数。0〜365。0 は削除しない（削除は CupperAgent が行う） |
| `view-format` | 本文の表示形式。`text` / `html` |
| `header-fields` | メール詳細に表示する項目（カンマ区切り）。`subject` `from` `to` `cc` `date` `message_id` `reply_to` `return_path` `list_id` `references` `in_reply_to` `x_priority` `importance` |
| `list-columns` | メール一覧の列（カンマ区切り・表示順）。`starred` `id` `subject` `from` `to` `date` と、拡張属性の `attr:<属性ID>` |
| `signature` | 署名。改行を含められる。`signature=` で消去 |

- メールサーバーや迷惑メールの自動削除につながる変更には `-y` が必要。付けない場合は、何が削除されるかを表示して中止する。
- 誤りのある項目が1つでもあれば、何も変更しない。

## receive（受信 POP3/IMAP）
| コマンド | 役割 |
| :--- | :--- |
| `cupper receive --account <id>` / `--all` | 単発受信（1サイクル。ヘッダ先行同期＋本文/添付はオンデマンド） |
| `cupper receive --account <id> --full` / `--all --full` | 受信した後、本文が未取得のメール（以前に受信した分を含む）の本文と添付まで取得する |
| `cupper sync-log list [--limit <n>]` | 全アカウントの受信サイクルのサマリ（`sync_logs`）。既定は100件 |

受信に失敗したアカウント（接続・認証の失敗、オフライン）があれば、理由を表示して終了コード 1 を返す。`--all` では残りのアカウントの受信を続け、最後にまとめて報告する。

`--full` の動作:

- 結果は `received`（新着）、`bodies`（本文を保存した件数）、`remaining`（未取得のまま残った件数）、`timedOut`、`note` で返す。
- 約4分で区切る。`timedOut` が true なら、もう一度実行すると続きから取得する。
- 次のメールは取得できず `remaining` に残る: サーバーから消えたメール、IMAP の受信トレイ以外（送信済み・迷惑メール）にあるメール。ごみ箱のメールは対象に含めない。
- 受信に失敗したアカウントは、本文の取得へ進まない。

> Agent 終了後の定期受信には、Storm 側のバックグラウンド受信機能が必要。

## tasks（プロセッサ監視）
| コマンド | 役割 |
| :--- | :--- |
| `cupper tasks list` | 全プロセッサのキュー残件数（writer / smtp / DB reader / アカウント別 pop3・imap）を表示。`CupperStorm` 稼働中に有効 |

## newmail（新規メール作成＝ステートフル）
引数を一度に並べず、**作成モードでフィールドを積み上げる**。**「現在の作成中メール」は CupperStorm が下書きとして保持**し、横断して編集する（ルートごとに1通。複数同時作成は将来 `--id` で対応）。

| コマンド | 役割 |
| :--- | :--- |
| `cupper newmail init [--account <id>] [-y]` | **新規メール作成モード開始**。新しい下書きを作り「現在の作成中メール」にする（差出人＝指定 or 先頭のアカウント）。作成中のメールが既にある場合は中止する。`-y` を付けると、保存済みの下書きも含めて破棄し、作り直す |
| `cupper newmail from <account-id>` | 差出人アカウントを変更 |
| `cupper newmail to <addr,..>` | 宛先 **To** を設定（再実行で上書き。追記は `newmail to <addr> --add` のように `--add` を最後に付ける。`cc` / `bcc` も同じ） |
| `cupper newmail cc <addr,..>` / `cupper newmail bcc <addr,..>` | **Cc / Bcc** を設定 |
| `cupper newmail subject <text>` | **件名**を設定 |
| `cupper newmail body --text` | **本文**を複数行入力（標準入力・改行可）。**先頭が `..` の行で入力終了**（その行は本文に含めない）。`--file <path>` でファイルから、`--text "<一行>"` で一行だけ即指定。HTML 本文にするには、これらに `--html` を併用する |
| `cupper newmail attach <file> [...]` | 添付を追加（画像は本文へ `cid:` 挿入も可。`--list` で添付一覧、`--remove <name>` で除去） |
| `cupper newmail show` | **現在の作成中メールを表示**（差出/宛先/Cc/Bcc/件名/本文/添付） |
| `cupper newmail save` | 下書きとして DB 保存（送信しない） |
| `cupper newmail clear`（=`cancel`） | 作成中メールを破棄（`save` で保存した DB の下書きも削除） |

## send（送信・確定）
| コマンド | 役割 |
| :--- | :--- |
| `cupper send newmail [--dry-run]` | **作成中の新規メールを DB 保存＋SMTP送信**。成功で送信済みフォルダにコピー保存（`is_sent`）し、作成状態をクリア。`--dry-run` は送信前バリデーションのみ（実送信しない）。**送信前の確認は出ない** |
| `cupper send --account <id> --eml <file.eml> [--dry-run]` | 既製 .eml をそのまま送信（自動化用） |
| `cupper send --account <id> --to <a,..> --subject <s> --body <text\|->` | 引数一発送信（スクリプト用の最小形）。`--body` は本文テキストまたは `-`（標準入力） |
| `cupper send --account <id> --to <a,..> --subject <s> --body-file <path>` | ファイルの内容を本文として送信（ファイル指定は `--body-file` のみ。`--body` にパスを渡すとエラー） |

- 送信前バリデーション（差出/宛先/件名の必須・宛先書式）に失敗したら送信せずエラー。`cid:` 添付はファイル名ベースで解決（HTML本文から参照ありはインライン、未参照は通常添付）。
- 一発送信も `--dry-run` を付けると、内容を検査するだけで送信しない。
- `send` に `-y` は不要（付けても動作は変わらない）。
- 一発送信では `--cc <a,..>`、`--bcc <a,..>`、`--html`（本文を HTML として送る）も使える。
- `--eml` は、宛先（To / Cc / Bcc）・件名・本文・添付に .eml の内容を使う。`--to` などとは併用できない。差出人は `--account` のアドレスと同じでなければ送信しない（From がなければ補う）。Bcc の宛先にも届き、ヘッダーには残らない。ファイルの上限は 50 MB。
- `--eml` で Date と Message-ID がない場合は補う。ある場合は変えないため、同じファイルを2回送ると同じ Message-ID のメールになる。

## mail（一覧・本文・状態）
| コマンド | 役割 |
| :--- | :--- |
| `cupper mail list --account <id> [--folder <種別>] [--limit <n>] [--offset <n>]` | 一覧（送信日時の新しい順。既定は100件）。種別は `inbox`（既定）/ `sent` / `trash` / `junk` / `draft` |
| `cupper mail show <mail-id>` | ヘッダーの主な項目と本文（text / html の両方）を表示。本文が未取得なら `bodyFetched` が false |
| `cupper mail read <mail-id>` / `unread <mail-id>` | 既読/未読 |
| `cupper mail star <mail-id>` / `unstar <mail-id>` | スター付与/解除 |
| `cupper mail delete <mail-id>` | ごみ箱へ（ソフト削除。`-y` は不要） |
| `cupper mail delete <mail-id> --hard -y` | 完全削除（復元不可）。サーバーに同じメールが残っていても、次の受信で取り込み直さない。この判定のため、識別番号（UID。POP3 で UID がないメールは Message-ID）と送信日時だけを DB に残す |
| `cupper mail restore <mail-id>` | ごみ箱から復元 |

> ℹ️ `mail move`（フォルダ移動）は**仕様から廃止**（2026-07-26）。Cupper のフォルダはすべて「フィルタで見えるメールが決まるビュー」であり、メールを物理的に動かす操作は持たない。手動分類は属性付与（`attr set`）＋属性を条件にしたビューフォルダで行う。

## attachment（添付）
| コマンド | 役割 |
| :--- | :--- |
| `cupper attachment list <mail-id>` | 添付一覧（番号/名前/種別/サイズ/スキャン状態） |
| `cupper attachment save <mail-id> (--index <n>\|--all) --out <dir>` | 保存（フォルダが無ければ作る。既存ファイルは上書きしない） |
| `cupper attachment scan <mail-id> [--index <n>]` | ウイルススキャン（`scan_status` 更新。スキャナは Pro 版の CupperStorm が提供） |

- `--index` は `attachment list` が返す番号（1 から）。
- 本文が未取得のメールは、サーバーから本文と添付を取得して DB に保存してから実行する。取得できなければエラーにする。
- `save` で同名のファイルがある場合は `名前 (2).拡張子` のように番号を付ける。ファイル名に使えない文字は `_` に置き換える。
- `save` は、スキャナが使える場合に未スキャンの添付を先にスキャンする。検出済み（`Detected`）の添付が対象に含まれるときは、1件も保存せずエラーにする。スキャナが無い場合は `NotScanned` のまま保存する。
- `scanStatus` は `NotScanned` / `Clean` / `Detected`。判定済みの添付は再スキャンせず、保存済みの結果を返す。スキャナが無い、または判定できなかった場合はエラーにする。

## folder（フォルダの参照）
| コマンド | 役割 |
| :--- | :--- |
| `cupper folder list --account <id>` | フォルダ一覧（システムフォルダ＋ビューフォルダ）。階層は `parentId` で表す |

> ℹ️ `folder add/rename/remove`（ユーザフォルダの書き込み）は**仕様から廃止**（2026-07-26）。ユーザーが作るフォルダはすべてビューフォルダであり、作成・編集・削除は `view create / edit / remove` で行う（下記）。システムフォルダ（受信トレイ等）も実体はフラグを条件とするフィルタで、追加・削除の対象ではない。

## view（ビューフォルダ＝保存検索）
| コマンド | 役割 |
| :--- | :--- |
| `cupper view list --account <id>` | ビューフォルダ一覧 |
| `cupper view create --account <id> --name <n> [--parent <id>] --rule <expr\|@file.json>` | 作成（条件はDSL文字列 or JSONファイル。下記「条件式」参照）。`--parent` を省くと受信トレイの下に作る |
| `cupper view show <id> --account <id>` | 条件表示（祖先ビューからの継承条件も含む） |
| `cupper view edit <id> --rule <expr\|@file.json>` | 条件編集 |
| `cupper view count <id> --account <id>` | 該当件数の試算（0件確認用） |
| `cupper view remove <id> -y` | 削除 |

### 条件式（rule DSL）
- 形式：`field op value` を `AND`/`OR` で連結。例：`--rule 'is_read=false AND from contains "@example.com"'`
- 組み込みフィールド：`subject` `from` `to` `date` `is_read` `is_starred` `has_attachment` `replied`、拡張属性は `attr:<id>`。
- 演算子：`=` `!=` `contains` `starts_with` `ends_with` `>` `<` `>=` `<=` `between` `is_empty`。
- 複雑な条件は `@rules.json`（同じ JSON 構造）で渡す。矛盾（充足不能）・値未入力は保存時にエラー（`view create` / `view edit` の両方で、祖先ビューの条件を継承したうえで検査する）。
- フィールドの型として読み取れない値と、末尾に残った `AND`/`OR` は保存時にエラーにする（`@rules.json` の値も同じ）。
  - 真偽（`is_read` `is_starred` `has_attachment` `replied` と `bool` の属性）：`true` / `false`（`1` `yes` `on` `y` `t` と `0` `no` `off` `n` `f` も可）。
  - 日付：`date` は `2026-12-31`、`"2026-12-31 10:30"` など。`date` 型の属性は `yyyy-MM-dd` だけ（`contains` `starts_with` `ends_with` では `2026-12` のような一部も可）。
  - 数値：`int` と `decimal` の属性。
  - `between` は `下限,上限` の2つを指定する（例：`date between 2026-01-01,2026-12-31`）。1つだけ書くと、下限と上限に同じ値を使う。
  - `enum` の属性の値が選択肢にあるかどうかは検査しない。
- `@rules.json` の `field` と `operator` は DSL と同じ規則で検証・正規化する。未知のフィールド・演算子はエラー、`attr:01` のような表記ゆれは `attr:1` へ正規化して保存する。
- 各ビューの**先頭条件の `conj` は保存時に `AND` へ正規化**する。先頭条件は「直前の条件との結合」を持たず、祖先ビューの条件とは必ず `AND` で合成するため（`OR` を保存できると `(祖先) OR (自身)` になり、上記「祖先条件を AND 合成」に反する）。2件目以降の `OR` は指定どおり保持する。
- 矛盾の検査は、条件列を `OR` で分割した単位（`AND` だけで連結された並び）ごとに行い、**すべての単位が充足不能なときだけ**エラーにする。`OR` はどれか1つ成立すれば足りるため（例：`subject="a" OR subject="b"` はエラーにならない）。
- `!=` は値が設定されているメールのみを対象とする。属性値が未設定のメールは `attr:<id> != <v>` に一致しない（未設定を選ぶには `is_empty` を使う）。空白のみの値は「設定済み」として扱う（`is_empty` に一致せず、`!=` の対象に入る）。
- 存在しない拡張属性を指す条件（`attr:<id>` の属性が未作成または削除済み）は保存時にエラー。参照先が無い条件は等値なら無言で0件、`is_empty` なら全件に一致してしまい、原因が見えないため。属性の削除側も、条件から参照されていれば拒否する（`attr remove`）。

## attr（拡張属性）
| コマンド | 役割 |
| :--- | :--- |
| `cupper attr list` | 属性定義一覧 |
| `cupper attr add --name <n> [--type int\|decimal\|bool\|date\|text\|enum] [--options a,b,c]` | 属性定義の追加（`--type` の既定は `text`） |
| `cupper attr edit <id> [--name <n>] [--type <型>] [--options a,b,c]` | 指定した項目だけを変更 |
| `cupper attr remove <id> -y` | 削除 |
| `cupper attr set <mail-id> --attr <id> --value <v>` | メールに属性値を付与（`--value` を省くか空にすると未設定に戻す） |
| `cupper attr get <mail-id>` | メールの属性値をすべて取得 |

- 次の指定は保存せずにエラーにする：未知の型、ほかの属性と同じ名前（前後の空白は除いて比べる）、属性の型に合わない値、存在しない属性・メールの ID。
- `attr set` の値の形式：
  - `int`：整数。`decimal`：数値（桁区切りは不可）。
  - `bool`：`true` / `false`。`1` `yes` `on` `y` `t` は `true`、`0` `no` `off` `n` `f` は `false` として保存する。ビューの条件では `1` と `true`、`0` と `false` を同じ値として比べる。
  - `date`：`yyyy-MM-dd`（例：`2026-12-31`）。
  - `enum`：`--options` に設定した選択肢のどれか（大文字と小文字を区別する）。
  - `text`：制限なし。
- `attr edit` で型や選択肢を変えても、メールに設定済みの値は変換も検査もしない。
- `attr remove` は、その属性をビューの条件（`attr:<id>`）から参照しているビューが1つでもあると**削除を拒否**し、該当ビュー名をエラーに含めて返す。先にビューの条件を変更するか、ビューを削除してから実行する。
- 参照が無い属性を削除した場合は、その属性の全メール値も連動して削除される。
- 属性に種別の区分は無い（すべて同じ拡張属性として扱う）。2026-07-30 に導入した由来区分 `origin` は 2026-07-31 に廃止し、`attr list` の JSON からも除いた。

## search（全文検索 FTS5）
| コマンド | 役割 |
| :--- | :--- |
| `cupper search "<query>" [--account <id>] [--limit <n>]` | 全文検索（表記ゆれ正規化・複数語AND）。`--account` を省くと全アカウントが対象。既定は200件で、ごみ箱のメールは含まない。該当メールの一覧を返す（ヒット箇所は返さない） |

## db / key / config / reputation / log（メンテ・基盤）
| コマンド | 役割 |
| :--- | :--- |
| `cupper db migrate` | スキーマ初期化/マイグレーション（**バックエンド不要**・冪等。応答 `{ path, created, elapsedMs }`） |
| `cupper db backup --out <file>` | メールDB を1ファイルに書き出す（要バックエンド起動。受信中も実行できる）。応答 `{ path, bytes, elapsedMs }`。既存のファイルは上書きしない |
| `cupper db restore <file> -y` | メールDB をバックアップの内容に置き換える（**バックエンドの停止が必要**）。応答 `{ path, restoredFrom, previousDb, elapsedMs }`。`-y` がなければ対象を表示して中止する |
| `cupper db vacuum` | DB を最適化して実ディスクを回収（本文圧縮後の縮小。要バックエンド起動） |
| `cupper db stats` | DB サイズ/空きページ/本文圧縮済み件数（回収要否の判断用。要バックエンド起動） |
| `cupper key status` | キーストア状態（DPAPI 保護状況） |
| `cupper key export --out <file>` | 平文鍵の書き出し（別PC移行用＝`ExportPlainKey`）。鍵を読めない場合は中止し、鍵ファイルは変更しない |
| `cupper key import <file>` | 鍵の取り込み。鍵（`key.dat.dpapi` または `key.dat`）が既にある場合は中止する（先に退避が必要）。32バイト以外のファイルも拒否する |
| `cupper config get [<key>]` | CupperStorm の設定を表示する（**バックエンド不要**）。応答 `{ key, value, isDefault }`、項目を省くと全項目の配列 |
| `cupper config set <key> <value\|--default>` | 設定を変更する（**バックエンド不要**）。CupperStorm の再起動後に有効。`--default` で既定値に戻す |
| `cupper config path` | 設定/DB/ログの実パス表示（**バックエンド不要**）。応答 `{ root, config, configExists, mailDb, logs }` |
| `cupper reputation update` | 互換用。評判DB は廃止され、更新するものはない。Pro・OSS 単体とも案内を表示し、終了コード1で終わる |
| `cupper reputation check <domain\|url>` | リンク先の評判照会。Pro スキャナが、URL（`http://`・`https://`）をハッシュ値にして公式サーバーで照合する（CupperAgent でリンク先の確認を有効にしている場合だけ）。ドメインだけの指定・確認が無効・OSS 単体では `Unknown`（安全という意味ではない） |
| `cupper log tail [--type pop3\|imap\|smtp] [--lines <n>] [--follow]` | CupperStorm のログの末尾を表示する（**バックエンド不要**）。既定は50行、上限は10000行。`--follow` は Ctrl+C まで続きを表示する |

`config` の項目（設定ファイルは `$ROOT\Storm\config\cupperstorm.json`。ファイル内のほかの項目は変更しない）:

| 項目 | 既定値 | 値 |
| :--- | :--- | :--- |
| `LogDirectory` | `$ROOT\Storm\logs` | ログのフォルダ |
| `Server.Ports.AsCommand` | `65498` | 待ち受けポート。`45441,45442` や `49500-49599` のように複数の候補も指定できる |
| `Server.Ports.AsService` | `65498` | Windows サービスとして起動した場合の待ち受けポート |
| `Logging.LogLevel.Default` | `Information` | `Trace` / `Debug` / `Information` / `Warning` / `Error` / `Critical` / `None` |

`log tail` の注意:

- `--type` を省くと CupperStorm 全体のログ、指定するとその通信だけのログを表示する。CupperAgent が書くログは対象外。
- 出力は JSON ではなく、ログの行そのもの。メールアドレスや件名を含むことがあるため、他者へ渡す前に確認する。

`db backup` / `db vacuum` は DB 全体を書き直すため、DB の大きさとディスクの速さによっては何分もかかる。終わるまで待ち、途中で CupperStorm が終了した場合はエラーになる。待っている間に Ctrl+C で CLI を止めても、CupperStorm 側の処理は続く。

`db backup` / `db restore` の注意:

- バックアップには、メールの本文と添付、アカウントの設定（パスワードは暗号化済み）が入る。保管場所のアクセス権に注意する。
- 暗号鍵（`key.dat`）は含まない。別の PC で復元する場合は、`key export` で書き出した鍵も取り込む。鍵が違うと、保存済みのパスワードを読めない。
- `restore` は、CupperAgent を終了し、`cupper stop` で CupperStorm を停止してから実行する。使用中なら何も変更せずに中止する。
- `restore` はバックアップの複製を検査してから差し替える。元のDB は `cupper_mail.db.before-restore-<日時>` として残り、自動では削除しない。

- `db migrate` は `key` 群と同じくローカル完結で、CupperStorm を起動せずに実行できる。対象 DB は `CUPPER_MAILDB` があればそのパス、無ければ `$ROOT\DB\cupper_mail.db`。
- ただし**その DB を使用中のプロセスがあるときは実行しない**（終了コード `7`）。メールDB 単位の排他名（CupperStorm が起動時に取るものと同じ）を取得できた場合だけ走る。多重ライタは DB をサイレントに破壊するため。
- 通常はスキーマ初期化が CupperStorm の起動時に自動で走るので、`db migrate` を明示的に叩く必要はない。サービスを起動せずに DB を用意したい場合や、`CUPPER_MAILDB` で切り替えた先の DB を先に整えたい場合に使う。
- 標準出力は JSON のみ。マイグレーションの詳細ログは出さない（必要なら CupperStorm 経由で実行する）。

## 使用例
```powershell
# アカウント追加→接続テスト→受信→一覧→検索（JSON出力で自動化）
cupper account add --name "営業" --email sales@example.com --recv imap --recv-host imap.example.com --smtp-host smtp.example.com --smtp-ssl --password
cupper account test 1
cupper receive --account 1
cupper mail list --account 1 --limit 20
cupper search "見積 田中"

# ビューフォルダ（未対応＝未読かつ未返信）を作成し件数確認
cupper view create --account 1 --name "未対応" --rule 'is_read=false AND replied=false'
cupper view count 5 --account 1

# 新規メール作成（ステートフル）→ 確認 → 送信
cupper newmail init --account 1
cupper newmail to taro@example.com
cupper newmail subject "ご連絡"
cupper newmail body --text
お世話になっております。
本日の件、下記の通りご連絡いたします。
..
cupper newmail show
cupper send newmail

# 自動化（一発送信）
"お世話になっております。" | cupper send --account 1 --to taro@example.com --subject "ご連絡" --body -
```

# 発行（デプロイ）
出力先はルート（`$ROOT` ＝ インストール先）の `bin\<component>` 配下。**インストール先は利用者が決めるものであり、固定の既定パスはない**。ルートは実行時に exe 位置から相対決定（本番で環境変数不要）。

| コンポーネント | 発行先 |
| :--- | :--- |
| cupper（CupperCommand） | `$ROOT\bin`（PATH に通す。`bin` 直下＝1つ上） |
| CupperTray | `$ROOT\bin\tray` |

```powershell
# リポジトリルートで実行する。$Root には Cupper のインストール先（$ROOT）を指定する。
# インストール先は利用者が決めるものであり、固定の既定パスはない。
$Root = "<インストール先>"
dotnet publish src\CupperCommand\CupperCommand.csproj -c Release -o "$Root\bin"
dotnet publish src\CupperTray\CupperTray.csproj -c Release -o "$Root\bin\tray"
```
- **コミット≠デプロイ**。稼働反映には再発行が必要。
- 中間ファイル（`obj`）を高速なドライブへ移すには、リポジトリルートに `Directory.Build.local.props`（Git 管理外）を作り、`<CupperIntermediateRoot>` に置き場所の絶対パスを指定する。ファイルが無ければ通常の `obj` を使う。RAM ディスクなら、消えた後の最初のビルドで復元からやり直すため `--no-restore` は付けない。

## MSI パッケージ（Windows トレイ版）
```powershell
# WiX Toolset（wix コマンド）が必要。出力: installer\bin\Cupper-<版>-x64.msi と .sha256
.\installer\Build.ps1
# MSI の内容検証（版・提供元・同梱ファイル・トレイのショートカット・アップグレード規則・SHA256）
.\installer\Test-Package.ps1 -Path .\installer\bin\Cupper-<版>-x64.msi
```
- x64 .NET 8 Desktop Runtime が必要。ユーザー別 MSI は %LOCALAPPDATA%\Programs\Akatsukisoft\Cupper に配置し、スタートメニューに Cupper を追加する。
- 1.x とは別製品としてインストールする。旧 Windows サービス（`CupperService`）が登録されている間は導入・更新を中止し、先にアンインストールするよう案内する。データは自動移行しないため、アカウントは新版で登録し直す。同一アカウントを新旧両方で受信しないこと。

- 3.x は CLI とトレイのみを配布する。2.x の受信プロセスは更新時に停止する。外部の Storm は削除・停止しない。旧 DB と鍵の自動移行は行わない。
