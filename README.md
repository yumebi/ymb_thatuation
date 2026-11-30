# YMB Thatuation

Ferdium 代替の軽量マルチサービス・メッセンジャーランチャー。
C# + WPF + WebView2(Microsoft Edge WebView2 Runtime)製。
Chromium を同梱せず OS の WebView2 を共有するため、Electron系ツールより省メモリ。

## 主な機能

- **マルチインスタンス**: 左サイドバーにサービスアイコンが並ぶ。同一サービスを
  複数アカウントで同時利用可能(プロファイル分離)。
- **対応レシピ**: Gmail / Google Calendar / Google Chat / Chatwork / Slack / Microsoft Teams /
  Messenger / Discord / Notion / YouTube / X (Twitter) / deck.blue / Misskey / WhatsApp /
  Telegram / LinkedIn / Instagram / Reddit / Trello / GitHub / Twitch / Zoom / Google Drive /
  Google Keep / Threads / Linear / ChatGPT / Claude / Google Gemini / Perplexity /
  Microsoft Copilot / Outlook(メール) / Google Meet / Google ドキュメント・スプレッドシート・スライド /
  Todoist / Figma / DeepL / Spotify / YouTube Music / Bluesky / Facebook / その他(URL指定)。
  サービスごとにブラウザUA偽装の既定/有効/無効を切り替え可能。
  追加時、URL指定サービスはfaviconを自動取得してアイコンに使用。
- **未読バッジ + デスクトップ通知**: ページタイトルの「(N)」表記を検知して
  サイドバー・タスクバーにバッジ表示、通知音つきデスクトップ通知。
  サービス単位で通知ミュート可能。
- **隠れたままでも通知音が鳴る**: 別のサービスを表示している間も、Slack のハドルの着信音などが
  遅れずに鳴るようにしている。隠れたページのタイマーの間引き（Chromium の IntensiveWakeUpThrottling）を止め、
  ページの読み込みが終わるたびに消音の短い無音を1回鳴らして、隠れたページで音の読み込みが
  表示まで保留されないようにしている（Chromium の仕様の回避で、効果は実測で確認）。
- **自動スリープ**: 非アクティブが続いたサービスのWebViewを破棄してメモリ解放。
  サービスごとに「スリープさせない」指定が可能。音声/動画再生中のサービスは
  自動スリープの対象外。サービスごとに「スリープ中にアイコンを押したら、すぐスリープを解除する」も
  選べる(既定はオフ。オフのときは、待機画面のボタンで解除)。
- **メモリ使用量表示**: 各サービス・本体プロセス群の実メモリ使用量を設定画面に表示。
- **Chrome拡張機能**: 展開済み拡張の読み込み、Chromeウェブストアからの直接インストール、
  更新チェック、初期設定のリセット(1Password等)に対応。サービスごとに有効にした拡張だけを
  読み込み、有効にしていない拡張は、起動時にそのサービスのプロファイルから外す(メモリ節約)。
  拡張の一覧には、使用中のサービスを表示する。
- **トレイ常駐 / 自動起動 / 二重起動防止 / ウインドウ状態の保存復元**
  (マルチモニタ構成が変わっても画面外に出ないよう補正)。
- **多言語対応 (i18n)**: 日本語 / English。言語切替は即時反映。
- **設定のエクスポート/インポート**: サービス一覧・各種設定をJSONで移行可能。
- **本体の更新確認**: GitHub上の `version.json` と現在バージョンを比較し、
  起動時に自動チェック+設定画面から手動チェックも可能。
- **新規ウインドウ/OAuthポップアップ**: サービス内の `window.open()` / `target="_blank"` は、
  親と同じプロファイル(ログイン状態)の別ウインドウで開く。`window.opener` や `window.close()` が
  通常のブラウザと同じように動くため、「Googleでログイン」などの弾窓がそのまま完了する。
  開けなかった場合は既定の外部ブラウザで開く。別ウインドウは、親と同じブラウザ本体を共有するので、
  プロセスは増えない。
- **Basic 認証**: 認証が必要なページ(別ウインドウ・サービス本体の画面)で、ユーザー名とパスワードの
  入力窓を出す。窓にホスト名を表示し、http のときは警告を出す。ページの中の別ホストからの要求には
  窓を出さない。パスワードは保存しない。

## 使い方

- 左サイドバー: クリックでサービス起動/切り替え。半透明=スリープ中、
  虹色枠=表示中、赤バッジ=未読数。
- 右クリックで個別メニュー(スリープ/再読込/編集)。
- `⚙`: 設定画面(サービス管理 / 拡張機能 / 一般設定)。
- 設定画面の「サービス」タブ: 行の左の「⋮⋮」をドラッグして並べ替え(↑↓ ボタンも使える)。
  「＋ サービスを追加」と、各行の「編集」は、ダイアログで開く。

## 開発環境のセットアップ

```
cd src-csharp/YmbThatuation
dotnet build
dotnet run
```

## 技術スタック

- **言語/フレームワーク**: C# / .NET 11 (`net11.0-windows`) + WPF
- **WebView2 SDK**(`Microsoft.Web.WebView2`): 1つの `CoreWebView2Environment` を共有し、
  サービス(インスタンス)ごとに `CoreWebView2ControllerOptions.ProfileName` を分けることで
  Cookie / LocalStorage / 拡張機能設定を分離。ランタイムはOS共有のEvergreen版を使用(同梱なし)。
- **フロントエンド**: `wwwroot/` 配下の静的HTML/CSS/バニラJS(フレームワーク不使用)。
  IPCは `window.chrome.webview.hostObjects.ymb` 経由のホストオブジェクト呼び出し。
- **WMI連携**: `System.Management` でプロセスメモリ使用量を集計。
- **テスト**: xUnit(`YmbThatuation.Tests`)。
- **脆弱性検査**: OSV-Scanner(NuGet の依存を毎週検査)。
- **インストーラー**: Inno Setup(`installer/setup.iss`)。
- **CI/CD**: GitHub Actions(`.github/workflows/release.yml`)、masterへのpushで
  publish→インストーラービルド→GitHub Release公開まで自動化。
- **設定/データ永続化**: JSON(`config.json`)、`%APPDATA%`配下に保存(DB不使用)。

データ保存先: `%APPDATA%\jp.yumebi.thatuation-cs\`
(`config\config.json`、`webview2\`(プロファイル)、`extensions\`、`logs\crash.log` 等)

## 備考

`src-tauri/` (Tauri + Rust による試作版)は未完成のため本リポジトリには含めていない。
Tauri 2 + wry の `with_profile_name`(WebView2のProfileName指定、マルチインスタンスの
プロファイル分離に必須)が現状devブランチのみで未リリースのため開発を一時保留している。
これが正式リリースされ、マルチインスタンス関連機能を実装できるようになった時点で
開発を再開する予定。

着信音が鳴らない問題を調べるため、`%APPDATA%\jp.yumebi.thatuation-cs\logs\diagnostic.log` に、
Slack の音の再生、Web 通知、WebSocket の接続状態、サービスの表示切り替えを記録している
（メッセージの本文は記録しない。2MB を超えると `diagnostic.log.old` に切り替える）。
原因の確認が終わったら外す予定。

## セキュリティと依存関係の更新

- **脆弱性の検査**: 依存ライブラリの既知の脆弱性を、[OSV-Scanner](https://google.github.io/osv-scanner/) で、push・プルリクエスト・毎週月曜(10:00 JST)に自動で検査します(`.github/workflows/osv-scanner.yml`)。見つかるとこのワークフローが失敗します(リリースのワークフローとは独立で、リリースは止めません)。
- **更新の提案**: [Dependabot](https://docs.github.com/ja/code-security/dependabot) が、毎週月曜に依存の更新をプルリクエストで提案します(`.github/dependabot.yml`)。公開から 14 日未満のバージョンは対象にしません(供給網攻撃への備え)。
- **緊急の修正**: 実際に影響のある脆弱性の修正など、緊急性が高いものは、14 日未満でもすぐに取り込みます。
- **失敗が残る場合**: 修正版がない、または上流(WebView2 や NuGet のパッケージ)の更新待ちの検出は、検査が失敗のまま残ることがあります。

## ダウンロード

ビルド不要で使う場合は [Releases](https://github.com/yumebi/ymb_thatuation/releases/latest) から
`YmbThatuation-Setup-<version>.exe` をダウンロードして実行するだけでインストールできる
(self-contained、.NETランタイム別途インストール不要)。

> **注意**: このインストーラーはコード署名されていません。ダウンロード・実行時に
> Windows SmartScreenが「不明な発行元」として警告を表示する場合があります。
> 「詳細情報」→「実行」で続行できます。

## ライセンス

[MIT License](LICENSE) © 2026 ymb
