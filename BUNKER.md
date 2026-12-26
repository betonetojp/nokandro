# NIP-46 Bunker / Remote Signer 機能 詳細ガイド

nokandro の **Signer** 機能は、[NIP-46 (Nostr Connect)](https://github.com/nostr-protocol/nips/blob/master/46.md) および [NIP-55 (Android Nostr Signer)](https://github.com/nostr-protocol/nips/blob/master/55.md) に準拠したリモート署名サービスです。外部の Nostr クライアント（Webアプリや他のAndroidアプリ等）に秘密鍵を渡すことなく、イベントの署名や暗号化/復号を代行します。

2つのリモート接続方式をサポートしています:
- **`bunker://`** - 署名者起点: nokandro が URI を生成し、クライアントに共有します。
- **`nostrconnect://`** - クライアント起点: クライアントが URI を生成し、nokandro で読み取ります。

---

## 目次

- [概要](#概要)
- [仕組み](#仕組み)
- [セットアップ手順 (bunker://)](#セットアップ手順-bunker)
- [nostrconnect:// での接続](#nostrconnect-での接続)
- [クライアントアイコンと表示名の管理](#クライアントアイコンと表示名の管理)
- [NIP-55 Signer と権限管理](#nip-55-signer-と権限管理)
- [対応メソッド](#対応メソッド)
- [セキュリティモデル](#セキュリティモデル)
- [シークレットの管理](#シークレットの管理)
- [技術的な詳細](#技術的な詳細)
- [Webクライアントとの接続例](#webクライアントとの接続例)
- [トラブルシューティング](#トラブルシューティング)
- [制限事項](#制限事項)

---

## 概要

従来、Nostr クライアントで投稿やDMを行うには秘密鍵 (nsec) をクライアントに直接入力する必要がありました。NIP-46 Bunker を使うと、秘密鍵は nokandro 内に安全に保持したまま、外部クライアントからの署名リクエストに応答する形で動作します。

```
  bunker:// (署名者起点):
  nokandro (Signer)          --- bunker:// URI --->          外部クライアント
    秘密鍵を保持          <-- kind:24133 (リレー経由) -->      (Webアプリ等)
                                                               秘密鍵なし

  nostrconnect:// (クライアント起点):
  外部クライアント        --- nostrconnect:// URI --->   nokandro (Signer)
    (Webアプリ等)          <-- kind:24133 (リレー経由) -->   秘密鍵を保持
```

### メリット

- **秘密鍵が外部に漏れない**: クライアントに nsec を入力する必要がありません。
- **複数クライアント対応**: 同時に複数のクライアントからの接続を受け付けます。
- **Web アイコン自動取得**: 接続先クライアントの Favicon や PWA apple-touch-icon を自動取得し、視覚的に認識しやすく表示します。
- **暗号化対応**: NIP-04 / NIP-44 による暗号化・復号をリモートで実行できます。

---

## 仕組み

### 通信フロー

#### bunker:// （署名者起点）

1. nokandro が Bunker リレーに WebSocket 接続し、`kind:24133`（NIP-46 リクエスト）を購読します。
2. 外部クライアントが `bunker://` URI を使って接続リクエスト (`connect`) を送信します。
3. nokandro がシークレットを検証し、接続を承認します (`ack`)。
4. 以降、クライアントは `sign_event` や `nip04_decrypt` などのメソッドをリクエストでき、nokandro が秘密鍵を使って処理・応答します。

#### nostrconnect:// （クライアント起点）

1. クライアントアプリが `nostrconnect://` URI（クライアントの公開鍵 + リレー + シークレット）を生成します。
2. nokandro で URI を貼り付けるか、QR コードをスキャンします。
3. nokandro が指定されたリレーに接続し、`connect` レスポンスをクライアントに送信します。
4. 以降のフローは bunker:// と同様です。

### プロトコル概要

- **通信チャネル**: リレー経由の `kind:24133` イベント
- **リクエスト暗号化**: NIP-44（NIP-46 準拠）
- **認証**: `bunker://` URI に含まれるシークレットによる接続認証
- **方向**: クライアント -> Bunker（リクエスト）、Bunker -> クライアント（レスポンス）

---

## セットアップ手順 (bunker://)

### 1. nsec の入力

**Main タブ**で `nsec`（秘密鍵）を入力します。nsec を入力すると npub が自動的に導出されます。

[注意]: nsec が未入力の状態では Bunker を起動できません。

### 2. Bunker リレーの設定

**Signer タブ**を開き、Bunker リレーの URL を設定します（カンマ区切りで複数指定可能、デフォルト: `wss://ephemeral.snowflare.cc/, wss://relay.nip46.com/, wss://nrs.primal.net/`）。

- Bunker リレーは nokandro と外部クライアントの通信を中継するためのリレーです。
- 1 つだけ指定した場合（Citrine などのローカルリレーを含む）は単一リレー接続で動作し、カンマ区切りで複数指定した場合はすべてのリレーへ同時接続して応答をブロードキャスト（重複イベントは自動除外）します。
- メインのリレー（Main タブ）とは別のリレーを使用できます。
- リレーの編集は Bunker が停止している間のみ可能です。

### 3. Bunker の起動

**NIP-46 Bunker** スイッチを ON にします。

起動すると以下が表示されます：
- **Bunker URI**: `bunker://` で始まる URI（複数リレー設定時は `relay=` パラメータが複数含まれます）
- **Status**: 接続状態（`Connected to ...` -> `Subscribed (kind:24133)` の順に表示）

### 4. URI の共有

**Copy URI** ボタンで URI をクリップボードにコピーするか、**Show QR** ボタンで白背景付き QR コードを表示して接続先のクライアントで読み取ります。

URI の形式:
```
bunker://<pubkey_hex>?relay=<relay_url_1>&relay=<relay_url_2>&secret=<secret>
```

### 5. クライアントからの接続

クライアント側で bunker URI を入力すると、`connect` リクエストが送信されます。nokandro がシークレットを検証し、成功すると Status に `Client connected: xxxx... (total: N)` と表示されます。また、`connect` の第 4 パラメータ（`optional_client_metadata` JSON: `name` / `url` / `image`）が送られた場合は、クライアントの表示名（未設定時）や Web アイコンが自動反映されます。

---

## nostrconnect:// での接続

`nostrconnect://` はクライアント側が URI を生成し、署名者（nokandro）がそれを読み取って接続する方式です。

### 1. nsec の入力

**Main タブ**で `nsec`（秘密鍵）を入力します（bunker:// と共通）。

### 2. クライアントが URI を生成

クライアントアプリ（Webアプリ等）が以下の形式の URI を生成します：

```
nostrconnect://<client_pubkey_hex>?relay=wss://...&secret=xxx
```

または、直接クエリパラメータ形式：

```
nostrconnect://<client_pubkey_hex>?name=AppName&relay=wss://...&secret=xxx
```

### 3. nokandro で接続

**Signer タブ**で以下のいずれかの方法で接続します：

- **貼り付け**: URI 入力欄に `nostrconnect://` URI を貼り付け、**Connect** ボタンをタップ。
- **ディープリンク**: 他アプリやブラウザから `nostrconnect://` を開くと、nokandro本体へ画面遷移せずに呼び出し元の画面上に**オーバーレイ接続確認ダイアログ**（Connect / Cancel）を表示します。あわせて通知も発行されるため、通知バーからも確認ダイアログを再表示できます。
- **QR スキャン**: **Scan QR** ボタンをタップし、クライアントが表示する QR コードをスキャン。URI を入力欄に入れたうえで、ディープリンクと同様の**接続確認ダイアログ**が表示されます。

### 4. セッション管理

接続済みのクライアントは **クライアントリスト** に表示されます：

- クライアントの Web サイトアイコンが自動的に取得・表示されます。
- クライアント名をタップするとラベル（表示名）を直接インライン編集できます。
- **Remove** ボタンで切断・削除できます。
- セッションはアプリ再起動後も自動的に復元されます。

### nostrconnect:// の必須パラメータ

NIP-46 に従い、URI には **relay**（1つ以上）と **secret** が必須です。

### Switch relays（切り替え先リレー）の設定

nostrconnect カード内の **Switch relays** 欄で、接続完了後にクライアントへ切り替え提案（`switch_relays`）として返すリレーを設定できます。

- **カンマ区切りで複数指定可能**: デフォルトは `wss://ephemeral.snowflare.cc/, wss://relay.nip46.com/, wss://nrs.primal.net/`。
- **Bunker relay との分離**: Bunker リレー（ローカルリレー等も設定可）とは独立して管理されるため、Bunker 待受にローカルリレーを使っていても外部 Web アプリがブラウザの Mixed Content 制約（HTTPS からの ws 遮断）等で通信不能になる心配がありません。
- **冗長化**: 複数指定しておくことで、いずれかのリレーがダウン・メンテナンス中であっても安全に通信が継続されます。
- **Web クライアント（nokakoi / Streets / nostr-login 等）の永続化**: クライアントが接続完了後に `switch_relays` を呼び出すと、サイナーから提案されたリレーをセッションに永続化してリロード後の再接続にも使用します。高速でブロックされていない専用リレーを返すことで、リロード時にも確実にセッションが復元されます。
- **旧リレーの自動切断と切替状態の永続化**: クライアントが `switch_relays` を呼び出した後、切り替え先リレー経由での通信を確認した時点（または 10 秒経過時点で切り替え先リレーが 1 本以上 OPEN の場合）で、初期 `nostrconnect://` URI に含まれていた旧リレー接続を自動的に切断します。切り替え完了状態（`RelaysSwitched`）と実際に切り替えたリレー一覧（`SwitchedRelays`）は `BunkerClientStore` にクライアント単位で保存されるため、後からグローバルの Switch relays を変更しても既存の切替済みセッションは維持され、アプリ再起動時も切替済みリレーのみに接続します。

---

## クライアントアイコンと表示名の管理

- **Web アイコン自動解決 (`ClientIconLoader`)**:
  - クライアントの接続メタデータや URL から、Favicon、PWA Manifest、HTML ヘッダー内の `apple-touch-icon` などを自動取得します。
  - GitHub Pages などのサブパス構成（例: `https://username.github.io/project/`）にも対応し、相対パスアイコンも正確にダウンロード・キャッシュされます。
  - アイコンが取得できない場合やオフライン時は、フォールバックアイコンが安全に表示されます。
- **クライアント詳細ダイアログ（表示名・権限・危険 kind 常時許可）**:
  - 各クライアント行に権限サマリー（`Perms: Full access` や許可メソッド/kind 一覧、常時許可済みの危険 kind）を表示します。
  - クライアント行をタップすると **Client details** ダイアログが開き、表示名の編集・付与された NIP-46 権限一覧の確認・`nostrconnect://` の切替済みリレー確認・危険 kind（`0`, `3`, `10000`, `10002`）ごとの常時許可 ON/OFF を行えます。
- **危険 kind の確認ガード（デフォルト ON）**:
  - Signer タブの **Confirm sensitive kinds** が ON のとき、プロフィール（`kind: 0`）・フォローリスト（`kind: 3`）・ミュートリスト（`kind: 10000`）・リレーリスト（`kind: 10002`）の `sign_event` を受信すると即座に署名せず、イベント内容要約付きのヘッドアップ通知（**Approve** / **Deny** アクション付き）および承認ダイアログ（`Always allow kind X for this client` チェック付き）でユーザー確認を行います（60 秒タイムアウト）。
- **活動履歴トラッキングと優先度整列**:
  - 各クライアントカードに、直近の利用日時（`5m ago`、`2d ago` 等の相対時間表記。未活動の場合はペアリング日時 `Never active • Paired 3d ago`）と直近に実行されたメソッド（例: `sign_event (kind 1)`）が表示されます。
  - 1時間以内に活動があったクライアントは緑色アクセントで強調されます。
  - クライアント一覧は「表示名順」に加えて「直近利用日時順」で自動整列されるため、ブラウザデータ消去等により再接続されなくなった古い重複クライアント（ゴーストエントリ）が下位に集まり、**Remove** で容易に整理・破棄できます。
- **ステータスログ履歴ダイアログ**:
  - Bunker および NostrConnect のステータスバッジ（緑色/赤色コンテナ）をタップすると、直近の送受信および状態遷移ログ（インメモリ最大100件）を等幅フォントダイアログで確認できます。
  - ログの「Copy（クリップボードへコピー）」および「Clear（履歴消去）」に対応しています。

---

## NIP-55 Signer と権限管理

nokandro は、Android 端末上の他アプリから安全に署名を行うための [NIP-55](https://github.com/nostr-protocol/nips/blob/master/55.md) 規格に対応しています。

- **`nostrsigner:` Intent & ContentProvider**:
  - 外部クライアントアプリからの署名呼び出し（`SIGN_EVENT`、`GET_PUBLIC_KEY`、`NIP04_DECRYPT`、`NIP44_DECRYPT` など）を受信し、呼び出し元アプリの上に**オーバーレイ確認ダイアログ**（Approve / Deny / Remember my choice）を表示するとともに、通知からもダイアログを再表示できるようにします。
- **Signer タブの権限マネージャー ＆ ログ履歴**:
  - カード上部のステータスチップから、ContentProvider・`nostrsigner:` Intent 双方の直近 100 件の永続化済み NIP-55 署名ログ履歴（Copy / Clear 対応）を確認できます。
  - 「Remember my choice」で保存された許可・拒否設定を、呼び出し元アプリごとにカードでグループ化して一覧表示します。
  - 各アプリカードにはアプリアイコンとアプリ名、展開/折りたたみ可能なアコーディオンが備わっています。
  - 各項目には要求の種類、わかりやすいイベント種別注釈（`Note (kind 1)`, `Reaction (kind 7)` 等）、ステータスバッジ（Allowed / Rejected）が表示されます。
  - 個別の **Remove** ボタンによる権限の個別削除、およびアプリ単位の **Clear** ボタンによる全権限の一括削除が可能です。

---

## 対応メソッド

| メソッド | 説明 | パラメータ | 戻り値 |
|---|---|---|---|
| `connect` | クライアントの接続認証 | `[remote_signer_pubkey, secret?, perms?, metadata_json?]` | `"ack"` またはシークレット |
| `get_public_key` | Bunker の公開鍵を取得 | なし | hex 公開鍵 |
| `sign_event` | イベントに署名 | `[unsigned_event_json]` | 署名済みイベント JSON |
| `nip04_encrypt` | NIP-04 暗号化 | `[third_party_pubkey, plaintext]` | 暗号化文字列 |
| `nip04_decrypt` | NIP-04 復号 | `[third_party_pubkey, ciphertext]` | 復号平文 |
| `nip44_encrypt` | NIP-44 暗号化 | `[third_party_pubkey, plaintext]` | 暗号化文字列 |
| `nip44_decrypt` | NIP-44 復号 | `[third_party_pubkey, ciphertext]` | 復号平文 |
| `ping` | 接続確認 | なし | `"pong"` |
| `get_relays` | セッションのリレー一覧を取得 | なし | リレー URL 配列 JSON |
| `switch_relays` | 推奨リレーへの切り替え提案（変更不要時は `"null"`） | なし | リレー URL 配列または `"null"` |
| `describe` | サポートメソッド一覧の取得 | なし | メソッド名配列（`logout` / `switch_relays` / `get_relays` 等を含む） |
| `logout` | セッション終了・サイナー側の登録削除（`"ack"` 返却後に永続登録・セッションを削除） | なし | `"ack"` |
| `disconnect` | セッションの一時切断（互換用・メモリ上の接続状態のみ解除） | なし | `"ack"` |

### sign_event の動作

1. クライアントから未署名のイベント JSON を受信
2. イベントの `pubkey` は常に署名者自身の公開鍵で上書きし、整合する `id`（SHA-256 ハッシュ）を計算
3. 秘密鍵で BIP-340 Schnorr 署名を生成
4. 署名済みイベント JSON を返却

### 暗号化メソッドの動作

- `nip04_*`: AES-256-CBC ベースの暗号化/復号（`?iv=` 形式）
- `nip44_*`: XChaCha20 + HKDF ベースの暗号化/復号
- リクエスト自体の暗号化方式はクライアントが送信した形式から自動判定します（`?iv=` の有無）

---

## セキュリティモデル

### シークレット認証

- **bunker://**: Bunker URI にはランダム生成されたシークレット（128ビット / 32桁hex）が含まれます。クライアントは `connect` リクエスト時にこのシークレットを提示する必要があります。
- **nostrconnect://**: クライアントが生成した URI にシークレットが含まれます。nokandro が `connect` レスポンスを返す際にシークレットを提示します。
- **bunker://** では、一度ペアリングしたクライアント（`BunkerClientStore` に保存）が再接続する場合、シークレットチェックをスキップして接続を許可します（Amber と同様の UX）。**新規クライアント**は bunker URI のグローバル secret が一致すれば自動的にペアリングされます。
- **nostrconnect://** では、接続応答の `result` に URI の `secret` を返します。クライアント側で検証が必要です。ディープリンクはオーバーレイ確認ダイアログ（および通知）を経て接続します。
- **bunker://** のグローバル secret は **新規ペア成功時**と **Remove** 時にローテします（**1 URI = 1 新規オンボード**。古い／不正な secret での新規 `connect` は NIP-46 に従い応答せず無視されます）。画面上の bunker URI とコピーは `ACTION_BUNKER_URI_CHANGED` で即更新。既知クライアントは新 URI なしで再接続可能（再接続時に権限の無断昇格は不可）。**Reset Secret** で全ペア削除＋次回起動時に新 URI。
- **イベント検証と未接続拒否**: 受信した `kind: 24133` イベントは NIP-01 の `id`（SHA-256）および BIP-340 Schnorr 署名を検証したうえで処理します。未認証・未接続クライアントからの `connect` 以外のメソッド（`get_public_key` 等を含む）はすべて拒否されます。
- **`logout` による自動削除**: クライアントから NIP-46 の `logout` を受信すると、`"ack"` を返却したうえで `bunker://` の永続ペア情報や `nostrconnect://` のセッション・保存済み URI を自動削除し、以降の要求を拒否します。

### 接続クライアント管理

- **bunker://** では、認証済みクライアントの公開鍵・表示名・権限文字列は `BunkerClientStore`（SharedPreferences）に永続化されます。アプリ再起動後もペアリング状態が維持されます。
- 接続セッション自体は Bunker 再起動で切れますが、既知クライアントは secret なしで自動再接続できます（新規ペアリング時のみ現在の bunker URI の secret が必要）。
- `Nip46Handler` が接続済みクライアントのみ NIP-46 メソッドを処理します。
- **nostrconnect://** では、各セッションが個別に管理され、クライアントの認証状態はセッションごとに保持されます。

### 秘密鍵の保護

- 秘密鍵（`nsec`）は Android Keystore および Jetpack Security (`EncryptedSharedPreferences`) を用いて、暗号化された安全な状態で端末内にのみ保存されます。
- 旧バージョンから移行する場合は、初回起動時に自動的かつ透過的に平文から暗号化領域へマイグレーションされます。
- 外部に秘密鍵が送信されることはありません。
- 署名や暗号化/復号の処理は常に nokandro アプリ内で行われ、結果（署名データや暗号文）のみが返却されます。

### 通信用鍵（remote-signer-pubkey）の分離

- Signer タブの **Separate NIP-46 transport key**（デフォルト ON）が有効な場合、`kind: 24133` の送受信・暗号化・復号に端末固有の通信用秘密鍵（`EncryptedSharedPreferences` の `pref_nip46_transport_key` に保存）を使用します。
- `get_public_key` の返却値・`sign_event` の署名・`nip04_*` / `nip44_*` の処理には引き続きユーザー本来の `nsec` を使用します。
- これにより、同じ `nsec` と同じリレー（`relay.nip46.com` 等）を使用する他サイナー（Amber や Clave 等）との応答衝突を防ぎ、リレー上のメタデータ露出も低減します。
- 新規ペアリング（`bunker://`・`nostrconnect://`）から適用され、既存のペア済みクライアントは互換フォールバックによりそのまま維持されます（未知のクライアントには `user-pubkey` 側では一切応答しません）。

---

## シークレットの管理

### bunker:// のシークレット

#### 自動生成と永続化

- 初回起動時、ランダムなシークレットが生成されます。
- シークレットは SharedPreferences に保存され、Bunker の再起動時にも同じ URI が維持されます（ペアリングの合間では secret は変わりません）。
- **既知クライアント**の再接続では bunker URI の再入力は不要です。**新規**を追加するたびに secret がローテするため、次の新規クライアントには画面の最新 URI を共有してください（下記「新規ペア成功時のローテ」）。

#### 新規ペア成功時のローテ

**新規クライアント**が初回 `connect` でペアリングに成功すると：

1. `BunkerClientStore` に pubkey が保存されます（既知クライアント化）。
2. 直後に **グローバル secret** がローテし、`pref_bunker_secret` と表示 URI が更新されます。
3. **同じ URI（古い secret）** を別の新規 pubkey が使っても新規ペアできません。次の新規クライアントには画面の **最新 bunker URI** を共有してください。
4. 今ペアしたクライアントは既知のため、secret なしで再接続できます。

#### クライアント削除（Remove）時のローテ

**Remove** で 1 クライアントを削除すると：

1. 当該クライアントのみ `BunkerClientStore` から削除され、接続が切断されます。
2. **グローバル secret** が新規生成され、`pref_bunker_secret` と稼働中 Bunker のメモリ上 secret が更新されます。
3. `ACTION_BUNKER_URI_CHANGED` により、画面上の bunker URI と **Copy** でコピーされる URI が新 secret と一致します。
4. **他の認証済みクライアント**はリストに残り、既知クライアントとして secret なしで再接続できます。削除したクライアントは古い URI では新規接続できません。

#### シークレットのリセット（Reset Secret）

**Reset Secret** ボタンを押すと：

1. 確認ダイアログが表示されます（全ペア削除・Bunker 停止・再起動後の URI 再共有について）。
2. 「Reset」を選択すると、保存されたシークレットと **すべてのペアリング情報**（認証済みクライアント）が削除されます。
3. **Bunker が自動的に停止**します。
4. 次回起動時に新しいシークレットで新しい URI が生成されます。

[注意]: リセット後は **すべてのクライアント**に新しい URI の再共有が必要です。

### nostrconnect:// のシークレット

- nostrconnect:// URI に含まれるシークレットはクライアントが生成します。
- nokandro は接続時にシークレットを `connect` レスポンスに含めてクライアントに返します。
- シークレットはセッション情報の一部として SharedPreferences に永続化されます。

---

## 技術的な詳細

### アーキテクチャ

```
MainActivity (Signer タブ)
    │
    ├── BunkerService (Android フォアグラウンドサービス: NIP-46)
    │       │
    │       ├── NostrBunker (bunker:// プロトコル処理)
    │       │       │
    │       │       ├── WebSocket -> Bunker リレー
    │       │       ├── NostrCrypto.Decrypt / Encrypt (NIP-04/44)
    │       │       ├── NostrCrypto.Sign (BIP-340 Schnorr)
    │       │       └── NostrCrypto.GetPublicKey (secp256k1)
    │       │
    │       └── NostrConnectSession (nostrconnect:// セッション管理)
    │               │
    │               ├── WebSocket -> クライアント指定リレー (複数可)
    │               ├── NostrConnectUri (URI パース: pubkey, relay, secret, metadata)
    │               ├── セッション永続化 (SharedPreferences)
    │               └── NostrCrypto (共通の暗号化・署名処理)
    │
    ├── ClientIconLoader (Web / PWA アイコン非同期ローダー)
    │       ├── Favicon / PWA apple-touch-icon / Manifest パース
    │       └── ディスク＆メモリキャッシュ
    │
    ├── NIP-55 署名コンポーネント (Android プロセス間通信)
    │       ├── Nip55SignerActivity (nostrsigner: Intent 受信・承認UI)
    │       ├── Nip55ContentProvider (ContentProvider クエリ処理)
    │       └── Nip55PermissionStore (アプリ別権限保存・一括管理)
    │
    └── LocalBroadcast (UI 更新)
            ├── ACTION_BUNKER_STARTED  -> URI 表示
            ├── ACTION_BUNKER_LOG      -> ステータス更新
            ├── ACTION_BUNKER_STOPPED  -> UI リセット
            └── ACTION_NC_SESSION_*    -> nostrconnect セッション更新
```

### フォアグラウンドサービス

- `BunkerService` は Android のフォアグラウンドサービスとして動作します。
- サービスタイプ: `remoteMessaging`（Android 14+ 対応）
- 通知領域に常駐し、「Stop」アクションで停止可能です。
- bunker:// と nostrconnect:// の両方のセッションを同一サービス内で管理します。
- メインの TTS サービス (`NostrService`) とは独立して動作します。
- OS がプロセスを殺して Sticky 再起動した場合、Intent extras が無いことがあります。そのときは `pref_bunker_enabled` が ON ならセキュア保存の nsec / リレー / secret から自動復元します。
- 長時間放置後も止まりやすい端末では、Signer タブの **Exclude from battery optimization** でバッテリー最適化から除外してください（Bunker 有効化時に一度だけ案内ダイアログも出ます）。

### 再接続

- リレーとの接続が切断された場合、`NostrWebSocketClient` が**指数バックオフ自動再接続**を試みます（初期 5秒、失敗するごとに2倍にし最大 60秒まで引き上げ）。接続成功時にディレイは 5秒 にリセットされます。
- WebSocket の `KeepAliveInterval`（30秒）と、受信が長時間（約 10分）止まる場合のフォールバック再接続により、半開き接続の放置を防ぎます。アプリケーションメッセージが無いアイドル状態でも、プロトコル ping で生存確認します。
- 受信バッファには `ArrayPool<byte>` によるメモリレンタル構造を適用しており、頻繁な接続やメッセージ受信におけるヒープ割り当てアロケーションを抑え、GC負荷を大幅に削減しています。
- bunker:// は再接続時も同じシークレット・URI が維持されます。
- nostrconnect:// セッションは SharedPreferences に永続化されており、アプリ再起動時に自動復元・再接続されます。

### 暗号化の自動検出

kind:24133 のリクエストペイロードは `?iv=` の有無で NIP-04 / NIP-44 を自動判別して復号し、レスポンスもクライアントが使用した方式（NIP-44 または NIP-04）に合わせて暗号化して返却します。`nostrconnect://` の初回接続応答（secret 返却）は NIP-44（NIP-46 準拠）で暗号化します。

### JSON 処理

.NET の `TrimMode=link` によるリフレクション削除に対応するため、`System.Text.Json.JsonSerializer` ではなく手動 JSON 構築 (`EscapeJsonString`) を使用しています。

---

## Webクライアントとの接続例

### bunker:// での接続

1. **nokandro 側**
   - Main タブで nsec を入力
   - Signer タブで NIP-46 Bunker スイッチを ON
   - 表示された `bunker://...` URI をコピー

2. **Web クライアント側**
   - ログイン方法として「NIP-46 / Remote Signer / Bunker」を選択
   - コピーした URI を貼り付け
   - 接続を開始

3. **接続後**
   - nokandro の Status に `Client connected` が表示される
   - Web クライアントから投稿やDM送信を行うと、nokandro が署名を行い結果を返す
   - nokandro の Status に `sign_event -> OK` 等のログが表示される

### nostrconnect:// での接続

1. **Web クライアント側**
   - ログイン方法として「NIP-46 / Remote Signer」等を選択
   - クライアントが `nostrconnect://...` URI または QR コードを表示

2. **nokandro 側**
   - Main タブで nsec を入力
   - Signer タブで `nostrconnect://` URI を貼り付けて **Connect** をタップ、または **Scan QR** で QR コードをスキャン

3. **接続後**
   - nokandro のクライアントリストにクライアントアイコンと名称が表示される
   - Web クライアントから投稿やDM送信を行うと、nokandro が署名を行い結果を返す
   - クライアント名をタップしてラベルをインライン編集可能

---

## トラブルシューティング

### Bunker が起動しない

- **Main タブで nsec が入力されているか確認してください。**
  - nsec が未入力だと "nsec required for bunker" のトーストが表示されます。
  - nsec の形式が不正な場合は "Invalid nsec" と表示されます。

### クライアントが接続できない (bunker://)

- **シークレットの一致を確認**
  - 新規クライアントの場合、URI を正確にコピー&ペーストしてください（末尾の空白や改行に注意）。
  - Status に `connect → ignored (invalid or expired secret)` が表示される場合、URI（とくに `secret=`）が古い可能性があります（NIP-46 に従い、古い／不正な secret にはエラー応答を返さず無視します）。Signer タブの **Copy bunker URI** で表示中の最新 URI を使ってください（新規ペア成功後・**Remove** 後に secret は変わります）。
  - すべてのペアをやり直す場合のみ **Reset Secret** -> Bunker 再起動で新しい URI を配布してください。
  - 既に認証済みのクライアントが再接続する場合、シークレットチェックは省略されます。

- **リレーの到達性を確認**
  - Bunker リレーがクライアント側からもアクセス可能か確認してください。
  - Status が `Connected to relay` にならない場合、リレー URL に誤りがあるか、リレーがダウンしている可能性があります。

- **暗号化方式の不一致**
  - Status に `Failed to decrypt NIP-46 request` と表示される場合、クライアントの暗号化ライブラリに問題がある可能性があります。

### クライアントが接続できない (nostrconnect://)

- **URI の形式を確認**
  - `nostrconnect://` で始まる URI であることを確認してください。`bunker://` とは異なります。
  - クライアント公開鍵（64文字 hex）が正しいことを確認してください。

- **リレーの到達性を確認**
  - URI に含まれるリレーが双方からアクセス可能か確認してください。
  - 実装上、URI にリレー情報が含まれていない場合はパースエラーとなり接続できません（NIP-46に従い、少なくとも1つ以上のリレー指定が必須です）。

- **QR スキャンが失敗する**
  - カメラ権限が許可されているか確認してください。
  - QR コードが `nostrconnect://` URI をエンコードしていることを確認してください。

### Status に "Relay rejected" と表示される

- リレーが nokandro からのイベント送信を拒否しています。
- 別のリレーを試してください。

### 「Restricted Settings」で通知が出せない

- Android 13 以降で GitHub から APK をインストールした場合、通知権限の「制限付き設定」が有効になることがあります。
- README.md の「Android 13以降をお使いの方へ」の手順に従って制限を解除してください。

---

## 制限事項

- **単一秘密鍵**: 1つの nsec のみサポートします。複数アカウントの同時使用はできません。
- **自動承認と危険 kind ガード**: bunker:// では新規クライアントは現在の secret で自動ペアリングされ、成功直後に secret をローテ（1 URI = 1 新規）。既知クライアントはシークレットなしで再接続。**Remove** でもローテ。**Reset Secret** で全ペア削除＋次回起動で新 URI。通常イベント（ノート・リアクション等）は自動署名されますが、**Confirm sensitive kinds** が ON（デフォルト）の場合、危険 kind（`0`, `3`, `10000`, `10002`）の `sign_event` のみリアルタイム確認ダイアログ／通知で承認を求めます（クライアント＆kind ごとに常時許可も可能）。
- **bunker:// クライアント管理**: `BunkerClientStore` に pubkey・表示名・perms・活動履歴（ペアリング日時・最終利用日時・直近メソッド）・`RelaysSwitched` / `SwitchedRelays`・`AlwaysAllowedSensitiveKinds` 等を保存します（per-client secret は保持しません）。Bunker 停止後もペアリングは残り、既知クライアントは secret なしで再接続可能です。
- **nostrconnect:// セッション永続化**: nostrconnect:// セッションは SharedPreferences に保存され、アプリ再起動後も自動復元・再接続されます（`switch_relays` 完了済みのセッションは Switch relays のみに再接続）。クライアントリストからの手動削除は即座に反映されます。
- **メソッド制限**: `create_account` などの一部 NIP-46 メソッドは未実装です。
- **ネットワーク依存**: リレーが利用できない場合、クライアントとの通信はできません。
