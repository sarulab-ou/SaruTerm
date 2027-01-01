# SaruTerm のビルドと検証

Windows x64、.NET 10 SDK、PowerShell 7、WebView2 Runtime を使用します。インストーラー作成だけは WSL Ubuntu 24.04 x64 が必要です。通常の利用には WSL は任意です。

## 開発

リポジトリのルートで PowerShell から実行します。

```powershell
./scripts/Restore-Xterm.ps1
dotnet build SaruTerm.slnx -c Release
./scripts/Test.ps1
./scripts/Publish.ps1
```

`Restore-Xterm.ps1` は npm の固定バージョンの tarball と個別の配布ファイルをハッシュ照合します。Node や npm の実行は不要です。アプリはローカルの xterm.js を WebView2 に読み込み、ConPTY に接続します。開発版の GUI を単独ビルドすると MCP の EXE は別ディレクトリに出力されます。接続の確認には両方をまとめた発行先を使用します。

`Test.ps1` は ConPTY、MCP、GUI、更新処理を検証します。GUI テストでは短時間ウィンドウを開きます。WSL を既定にしたユーザーは `./scripts/Test.ps1 -DefaultWsl Ubuntu-24.04-WSL1` のように追加検証できます。設定ファイルはテストで変更しません。

GUI テスト中の操作ログは環境変数 `SARUTERM_LOG_ROOT` でテスト用の一時フォルダーに分離します。通常起動時の保存先は Windows のデスクトップにある `SaruTerm` フォルダーです。テストでは同時起動時の連番、書き込み失敗、終了時の書き出し、MCP 権限、一時停止を検証します。WSL の追加テストでは、エコーを無効にした入力がログに残らないことも確認します。

## WSL の tmux 記録をテストする

`WindowSmoke` は通常の試験で Control Mode のエスケープ、UTF-8 の分割と不正データを検証します。実際の tmux を使う追加試験では、SaruTerm の `wslDistribution` に設定したディストリビューション名を指定します。WSL に `/usr/bin/tmux`、`/usr/bin/perl`、Bash があり、ペイン別記録が有効な環境で実行します。

```powershell
./scripts/Test.ps1 -DefaultWsl Ubuntu-24.04-WSL1 -TmuxWsl Ubuntu-24.04-WSL1
# ビルド後に tmux の結合テストだけを再実行する場合
dotnet run --no-build --project tests/WindowSmoke -c Release -- --tmux Ubuntu-24.04-WSL1
```

テストは通常のシェルから専用のランダムな `-L` ソケットと `-f /dev/null` を指定して tmux を起動します。2 分割・4 分割、ペインの移動と削除、最大化、タイトル、別セッション、同時出力、記録停止と再開、再接続、サーバー再起動、端末終了後の後始末を実際の JSONL で確認します。開発用の `Tmux/discover.pl` はビルド時にアセンブリへ埋め込みます。WSL 内にスクリプトは配置しません。

仕様は [tmux-log-format.md](tmux-log-format.md)、SaruJL 開発用の依頼文は [sarujl-tmux-prompt.md](sarujl-tmux-prompt.md) にあります。

## Windows 向けの配布

```powershell
./scripts/Install-InstallerTools.ps1
./scripts/Build-Installer.ps1
./scripts/Test-Installer.ps1
./scripts/Test-Codex.ps1
./scripts/Test.ps1 -UpdateZip artifacts/release/SaruTerm-0.1.5-Update-x64.zip
```

- NSIS は Ubuntu のパッケージをハッシュ確認して `.tools` に展開します。システムへのインストールは行いません。
- `Build-Installer.ps1` は発行、更新 ZIP、セットアップ EXE と検証用チェックサムをまとめて生成します。`artifacts/release` のバージョン別発行先には配布対象だけを置いてください。
- `Test-Installer.ps1` は専用の一時ディレクトリでレジストリとショートカットの登録を省いてインストール、再インストール、アンインストールを確認します。
- `Test-Codex.ps1` は Windows 版 codex.exe のローカル app-server で 4 ツールの検出と一覧取得を検証します。作業用の CODEX_HOME だけに登録します。モデルへの依頼は行いません。
- `UpdateSmoke` は模擬の GitHub 応答と実際の更新用 PowerShell を使い、ZIP の検証、置き換え、失敗時の復旧、テスト用アプリの再起動を確認します。実際の ZIP も指定できます。

## リリース

`src/SaruTerm/SaruTerm.csproj` の Version を 3 要素の番号にし、開発用 MCP のバージョンも合わせます。公開時は GitHub の `sarulab-ou/SaruTerm` にタグ `vX.Y.Z` の正式リリースを作り、次の 4 点を同じリリースに添付します。ビルドスクリプトは自動公開しません。

- `SaruTerm-X.Y.Z-Setup-x64.exe`
- `SaruTerm-X.Y.Z-SHA256SUMS.txt`
- `SaruTerm-X.Y.Z-Update-x64.zip`
- `SaruTerm-X.Y.Z-Update-SHA256SUMS.txt`

公開済みの最新版が手元のバージョンより新しい場合だけ、更新ボタンが表示されます。更新対象は公開された正式版です。インストーラー版とポータブル版は同じ ZIP を利用します。変更前のファイルは差し替え用の一時ディレクトリに退避します。旧版の MCP プロセスが実行中だと、その終了後まで退避したファイルが残ることがあります。

## 同梱物

xterm.js 6.0.0、Addon Fit 0.11.0、Addon Search 0.16.0 のライセンスは配布物の `Web/vendor` にあります。WebView2 SDK と .NET ランタイムのライセンスは配布フォルダー直下に同梱しています。
