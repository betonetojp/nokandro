# Zapstore 公開ガイド（nokandro）

## 概要

本ドキュメントは、リポジトリルートの [`zapstore.yaml`](zapstore.yaml) を用いて `nokandro`（`com.nokakoi.nokandro`）を Nostr ネイティブの分散型アプリストア **[Zapstore](https://zapstore.dev)** へ公開・運用するための手順メモです。

- **公開ページ**: [https://zapstore.dev/apps/com.nokakoi.nokandro](https://zapstore.dev/apps/com.nokakoi.nokandro)
- **開発者証明（C1 Proof）**: 検証済み（有効期限: `2028-12-20`）
- **自動更新（Zapstore delegate）**: 有効（「Let Zapstore publish them for you」設定済み）

`zapstore.yaml` には、GitHub Releases 上の署名済み APK（`nokandro-v*.apk`）を参照する設定、アプリメタデータ、アイコン（`assets/icon-512.png`）、対応 NIP 一覧を記述しています。

---

## 前提条件 & `zsp` CLI のインストール（Windows）

### 1. `zsp` CLI の用意

`zsp` v2.2.0 の公式リリース（[github.com/zapstore/zsp/releases](https://github.com/zapstore/zsp/releases)）には macOS / Linux 向けバイナリのみが含まれており、Windows では **Go + CGO（MinGW-w64 / `w64devkit`）** でソースからビルドして使用します。

- この開発環境ではビルド済みバイナリを **`%USERPROFILE%\.local\bin\zsp.exe`**（`PATH` 済み）に配置済みです。
- 別の Windows 環境でビルドする場合は、Go と `w64devkit`（`gcc.exe`）を用意し、`CGO_ENABLED=1` を指定して `go install github.com/zapstore/zsp/v2/cmd/zsp@latest` を実行してください。

### 2. 準備するもの

- **Nostr 鍵**（イベント署名用）
  - 秘密鍵（`nsec1...`）
  - リモート署名（`bunker://...`）※推奨。**`nokandro` 自身の Bunker 機能（`bunker://...`）をそのまま利用できます**
  - または NIP-07 ブラウザ拡張（対話実行時）
- **Android Keystore ファイル（初回のみ / C1 Proof 用）**
  - GitHub Releases の APK 署名に使用している本番用リリース Keystore ファイルとパスワード。

---

## 初回公開（対話ウィザード & C1 Proof）

リポジトリルート（`zapstore.yaml` があるフォルダ）で対話ウィザードを実行します。

```powershell
zsp
```

1. ウィザードの案内に従って `zapstore.yaml` の内容を確認します。
2. Android 署名証明書と自身の Nostr 公開鍵（`npub`）を暗号学的に紐づける **C1 Proof** を作成・署名します。
3. 初回のリリースイベントが Zapstore のリレー（`wss://relay.zapstore.dev` など）へ発行されます。

> 補足: `zsp` v2 では `zapstore.yaml` 内の `pubkey` キーは非推奨（無視される項目）のため、設定ファイルには記述していません。

---

## 本番署名ビルド（v3 Signing Lineage）

`v0.33.1` 以降、`nokandro` は Android の **APK Signature Scheme v3 Signing Lineage** を用いて本番用証明書（`CN=nokandro`）へ移行しています。旧 `debug.keystore` との継承情報を含めることで、既存ユーザーもアンインストール不要で上書き更新できます。

- **本番用 Keystore**: `%USERPROFILE%\.nokandro-keys\nokandro-release.jks`（alias: `nokandro`）
- **Signing Lineage**: `%USERPROFILE%\.nokandro-keys\signing-lineage`
- **旧 Keystore（Android 7〜8 互換用）**: `%LOCALAPPDATA%\Xamarin\Mono for Android\debug.keystore`

※ 上記のファイルおよびパスワードはリポジトリ外で管理し、必ず安全な場所へバックアップしてください。

### リリース APK の作成手順

```powershell
.\scripts\build-release.ps1
```

`nokandro.csproj` のバージョンを読み取り、`dotnet build -c Release` → `zipalign` → `apksigner sign --lineage` → `apksigner verify` → `zsp utils extract-apk` 検証まで自動実行し、`release\nokandro-vX.Y.Z.apk` と `release\nokandro-vX.Y.Z.sha256` を出力します（ビルド済みなら `-SkipBuild` を付けて署名のみ再実行できます）。

> **初回移行時**: 本番署名版（`v0.33.1`）を GitHub Releases に公開したあと、リポジトリルートで `zsp` を 1 回実行し、新しい本番証明書に対する C1 Proof を発行・更新してください。

---

## 新バージョンの継続公開手順

### 通常フロー（自動更新・設定済み）

`nokandro` は Zapstore の自動公開（「Let Zapstore publish them for you」）を有効化済みです。

1. 通常どおり `nokandro-vX.Y.Z.apk` を GitHub Releases に公開します。
2. Zapstore 側が新しいリリースを自動で取り込み、公開を更新します。
3. 反映状況を確認したい場合は、リポジトリルートで読み取り専用チェックを実行できます。
   ```powershell
   zsp check
   ```

### 手動公開・Proof 更新が必要な場合

手動で `zsp publish` を実行する場合や、C1 Proof の有効期限（`2028-12-20`）前に更新する場合の手順です。

> **Windows での注意**: `zsp` v2.2.0 は `.env` ファイルに対して POSIX 形式の権限チェック（`chmod 600` 相当）を行うため、Windows では `.env` を置かずに PowerShell セッションの環境変数 `SIGN_WITH` で渡してください。

```powershell
# 1. 事前に nsec1... または bunker://... をクリップボードへコピーしてから実行
$env:SIGN_WITH = (Get-Clipboard).Trim()

# 2. 公開（または更新）を実行
zsp publish

# 3. 終わったら必ず環境変数を削除（クリップボードも適当な文字で上書き推奨）
Remove-Item Env:SIGN_WITH
```

### ローカル APK から直接公開したい場合

GitHub Releases を経由せず手元の APK をアップロードして公開する場合は、`zapstore.yaml` の `release_source` のコメントを外してパスを指定します。

```yaml
release_source: ./release/nokandro-v0.33.0.apk
```

その上で上記の `zsp publish` を実行してください。

---

## ストア掲載の見栄え向上（任意）

スクリーンショット画像を `assets/` ディレクトリに配置し、`zapstore.yaml` の `images:` セクションのコメントを外して有効化すると、Zapstore のアプリ詳細画面に表示されます。

```yaml
images:
  - ./assets/screenshot-main.png
  - ./assets/screenshot-signer.png
```

---

## その他の配布・登録先メモ

- **Obtainium**
  - [`README.md`](README.md) にワンタップ追加リンクを掲載済みです。ユーザーはそのまま GitHub Releases を追跡・更新できます。
  - 共有カタログ（[ImranR98/apps.obtainium.imranr.dev](https://github.com/ImranR98/apps.obtainium.imranr.dev)）へ申請する場合の主な目安は、GitHub **Star 35 以上** かつ **公開から 4 ヶ月以上** 経過していることです。
- **Nostr アプリディレクトリ**
  - 認知・検索の入り口として、[nostrapps.com](https://nostrapps.com)、[nostr.net](https://nostr.net)、[usenostr.org](https://usenostr.org) 等への掲載登録もあわせて検討してください。
