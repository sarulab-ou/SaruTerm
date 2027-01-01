# SaruTerm

Windows x64 用のターミナルです。ウィンドウごとに独立したシェルを起動し、選んだウィンドウを Codex と共有できます。タブはありません。

## 起動する

- インストーラー版は `SaruTerm-<バージョン>-Setup-x64.exe` を実行します。既定のインストール先は `%LOCALAPPDATA%\Programs\SaruTerm` です。現在のユーザー用で、管理者権限は不要です。
- ポータブル版は `SaruTerm-<バージョン>-Update-x64.zip` を専用の空フォルダーに展開し、`SaruTerm.exe` を起動します。ZIP は更新用と共通です。フォルダー内のファイルはまとめて保管してください。
- .NET ランタイムは同梱しています。画面表示には Microsoft Edge WebView2 Runtime が必要です。EXE は未署名です。

左上のシェル名を押すと、Windows PowerShell、コマンド プロンプト、WSL などを別ウィンドウで開けます。右隣の「＋」で同じ種類のシェルを新しく開きます。元のシェルで実行した `cd` や変数の変更は引き継ぎません。

英数字は Consolas、日本語は BIZ UDゴシック、ＭＳ ゴシックの順で利用します。黒背景で ANSI の通常色、256 色、24 ビットカラーに対応します。WSL の Bash では次のコマンドで色を試せます。

```bash
printf '\033[92m成功\033[0m  \033[38;5;214m注意\033[0m  \033[38;2;95;195;255mSaruTerm\033[0m\n'
```

| 操作 | キー |
| --- | --- |
| 新しいウィンドウ | Ctrl+Shift+N |
| コピー / 貼り付け | Ctrl+Shift+C / Ctrl+Shift+V |
| 検索 / 次 / 前 / 閉じる | Ctrl+Shift+F / Enter / Shift+Enter / Esc |
| 拡大・縮小 / 元の大きさ | Ctrl+マウスホイール / Ctrl+0 |
| スクロール履歴を消去 | Ctrl+Shift+K |
| MCP 共有を停止 | Ctrl+Shift+M |
| ヘルプ | F1 |

右クリックは選択中ならコピー、それ以外では貼り付けです。マウスを使う端末アプリではアプリ側の操作を優先します。選択なしの Ctrl+C はシェルに送ります。

## Codex と同じ端末を使う

1. SaruTerm の「ヘルプ」→「使い方・Codex との接続・バージョン情報」で登録コマンドをコピーします。
2. Windows の PowerShell で一度実行し、Codex を再起動します。既定のインストール先の場合は次のコマンドです。[Codex の MCP 設定ガイド](https://developers.openai.com/codex/mcp/)も参照してください。

```powershell
codex mcp add saruterm -- "$env:LOCALAPPDATA\Programs\SaruTerm\SaruTerm.Mcp.exe"
```

3. 共有したいウィンドウ右上の「MCP オフ」で「読み取りのみ」か「読み書き」を選びます。初期状態は毎回オフです。共有メニューに表示される ID の先頭 8 文字で、同じシェルを複数開いていても識別できます。
4. Codex に「SaruTerm の共有ウィンドウを一覧にして、ID が … で始まる端末の直近 20 行を読んで」と依頼できます。コマンドの提案を入力してもらい、人が確認して Enter を押す使い方もできます。

**赤い枠の点滅は MCP のアクセスを表します。** 一覧取得では共有中の各ウィンドウが点滅し、その他の操作では指定したウィンドウだけが点滅します。短いアクセスも見えるように約 1.65 秒点滅します。コマンドの実行時間とは一致しません。

- 共有中は、同じ Windows アカウントで動作するローカルプログラムが名前付きパイプを通して操作できます。Codex 専用の本人認証はありません。外部接続用ポートは開きません。
- 画面には共有開始前の履歴や秘密情報が含まれることがあります。「読み書き」では現在のシェル権限でコマンドを実行できます。秘密情報を扱う作業には独立した非共有ウィンドウを使ってください。
- 人と AI の入力は同じシェルに届きます。入力の途中では操作を交代しないでください。共有をオフにすると以前の ID は無効になります。すでに実行されたコマンドは取り消されません。
- 登録の解除は `codex mcp remove saruterm` です。ポータブル版を移動した場合は新しいパスで登録し直してください。

| MCP ツール | 操作 |
| --- | --- |
| `saruterm_list` | 共有ウィンドウの ID・シェル名・権限を取得 |
| `saruterm_read` | 指定 ID の端末から直近の表示行を取得。既定 80 行、最大 500 行 |
| `saruterm_send` | 指定 ID に 1 行分の文字を入力。`enter` の既定値は `false` |
| `saruterm_key` | Enter、Ctrl+C、Ctrl+D、Esc、Tab、矢印、Backspace を送信 |

## 既定のシェル

`%LOCALAPPDATA%\SaruTerm\settings.json` は Windows ユーザーごとの設定です。インストーラーや ZIP 更新はこの設定を上書きしません。未設定では利用可能な PowerShell を優先します。特定の WSL 環境を既定にする場合の例を示します。

```json
{
  "defaultProfile": "wsl",
  "wslDistribution": "Ubuntu-24.04-WSL1"
}
```

`wslDistribution` には `wsl.exe --list --verbose` に表示される空白なしの名前を指定します。省略すると WSL の既定のディストリビューションを使用します。Windows 全体の既定値は変更しません。`defaultProfile` は `wsl`、`pwsh`、`powershell`、`cmd` から選べます。`SaruTerm.exe -p cmd -d "C:\work"` のように起動時だけシェルや開始フォルダーを指定できます。

## ヘルプから更新する

「ヘルプ」→「更新を確認」で [GitHub Releases](https://github.com/sarulab-ou/SaruTerm/releases) の最新正式版を確認します。新しい版があれば作業を保存し、同じインストール先のほかのウィンドウを閉じて「ダウンロードして再起動」を押します。

ZIP と各ファイルの SHA-256 を照合し、端末を閉じてファイルを差し替えた後、同じ種類のシェルと起動時のフォルダーで自動的に再起動します。インストーラーの再実行は不要です。置き換え中に失敗した場合は元のファイルへの復旧を試みます。

実行中の処理、端末の履歴、入力途中の文字、MCP 共有状態は復元されません。Codex がすでに起動していた MCP サーバーは Codex の再起動時に新しい版に切り替わります。

開発と配布の手順は [開発ガイド](docs/development.md) を参照してください。
