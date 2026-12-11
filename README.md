# herdr SSHランチャー

WindowsからデスクトップPCのWSL2にSSHで接続し、herdrの作業を再開したり、設定した検索ルートのプロジェクトで新しいセッションを始めたりできます。操作画面はWindowsで開き、herdr本体は接続先のWSL2で動きます。

## 初回の起動

### 1. WindowsからSSH接続を確認する

**Windows側のPowerShell** で確認します。ここではダミーの SSH 別名 `example-wsl` と検索ルート `~/example-projects` を使います。自分の環境の値に置き換えてください。

```powershell
ssh example-wsl
```

WSLのシェルが開いたら、そこで次を実行します。

```bash
python3 --version
herdr --version
ls -1 ~/example-projects
exit
```

WSLにはPython 3.9以降とherdrが必要です。ランチャーはherdrをSSH先の `PATH` または `~/.local/bin/herdr` から探します。初回接続でホスト鍵の確認が出たら、接続先の指紋と照合して登録してください。

続けてWindows側のPowerShellで、入力なしの認証を確認します。成功時はWSL側のユーザー名が表示されます。

```powershell
ssh -T -o BatchMode=yes -o StrictHostKeyChecking=yes example-wsl whoami
```

### 2. Windowsに .NET 8 SDK を入れる

WindowsにGit、Windows Terminal、Windows OpenSSH Client、**.NET 8 SDK** が必要です。 `dotnet --list-sdks` で `8.0.` から始まるSDKが表示されることを確認してください。

SDKの一覧が空か、`dotnet run` で `No .NET SDKs were found` と表示された場合は、WindowsのコマンドプロンプトまたはPowerShellで次を実行します。

```powershell
winget install --id Microsoft.DotNet.SDK.8 --exact
```

インストール後に端末を開き直し、`dotnet --list-sdks` に `8.0.xxx` が表示されることを確認します。

### 3. コードを取得して起動する

PowerShellで、保存したい親フォルダーに移動して実行します。GitHubで認証を求められた場合は、リポジトリにアクセスできるアカウントで認証してください。

```powershell
git clone https://github.com/m-miyawaki-m/herdr-ssh-launcher.git
cd herdr-ssh-launcher
dotnet run --project .\HerdrLauncher.csproj
```

すでにクローン済みなら、再取得は不要です。作業中の変更を確認したうえで、リポジトリのフォルダーで `git switch main`、`git pull --ff-only` の順に実行してから起動します。

SDK導入後の初回実行では「.NET 8.0 へようこそ!」と表示されることがあります。HTTPS開発証明書を信頼する操作は、このランチャーの起動には不要です。ウィンドウが開いている間は、コマンドの入力待ちは戻りません。

## 画面の使い方

| やりたいこと | 操作 |
| --- | --- |
| 接続先を切り替える | セッション一覧の上のタブを選びます。タブは接続先（SSH の Host 別名）と検索ルートの組み合わせで、「＋」から追加できます。同じ接続先のタブ同士ではセッション一覧は共通で、プロジェクト候補だけが切り替わります。 |
| 以前の作業に戻る | 「稼働中」の行を選び、「再接続」を押します。行のダブルクリックでも開けます。別のWindows Terminalに以前のペインが戻ります。 |
| 作業を終えてセッションを停止する | 「稼働中」の行を選び、「セッションを閉じる」を押します。確認画面で対象名を確認し、「はい」を選ぶと、対象のペインと実行中のプロセスが終了します。herdr の保存データは残ります。停止には herdr 0.9.5 が必要です。 |
| 停止済みセッションを一覧から消す | 停止済みの名前付きセッションを選び、「セッションを削除」を押します。確認画面で接続先と名前を確認してください。herdrの保存状態が削除され、プロジェクトのファイルは残ります。herdr 0.9.5 に対応し、`default` は対象外です。 |
| プロジェクトを開く | 下の選択欄でプロジェクトを選び、「新規作成」を押します。自動生成名でherdrが立ち上がります。最初のペインで `pwd` を実行すると作業場所を確認できます。 |
| セッション一覧とプロジェクト候補を更新する | 「更新」を押すと、セッション一覧と検索ルート直下のディレクトリを取得します。WSL側でプロジェクト用フォルダーを追加した場合も、この操作でプルダウンに反映されます。 |
| 作業を続けたまま離れる | herdrの既定のキー設定では `Ctrl+B`、続けて `Q` でデタッチできます。後で「更新」して同じセッションに再接続します。 |

プロジェクトの候補は、SSH先で設定した検索ルートの直下にあるディレクトリです。ランチャーを閉じた後も、すでに開いた端末とWSL上のセッションは利用できます。

## 2回目以降はEXEから起動する

Windows x64で、リポジトリのフォルダーから一度実行します。

```powershell
dotnet publish .\HerdrLauncher.csproj -c Release -r win-x64 --self-contained false -o .\publish
```

生成された `publish\HerdrLauncher.exe` をダブルクリックします。デスクトップから起動するには、EXEの右クリックメニューから「その他のオプションを表示」→「送る」→「デスクトップ（ショートカットを作成）」を選びます。別の場所に置く場合は `publish` フォルダーごと移してください。実行先のWindowsには .NET 8 Desktop Runtimeが必要です。

### ソースから作ったEXEを更新する

ランチャーを閉じてから、Windows側のクローンのフォルダーで実行します。

```powershell
git switch main
git pull --ff-only
dotnet publish .\HerdrLauncher.csproj -c Release -r win-x64 --self-contained false -o .\publish
```

同じ `publish` フォルダーに出力すれば既存のショートカットで起動できます。READMEや `.gitignore` だけの変更なら再ビルドは不要です。

## 接続先と検索ルートの設定

初回起動時に「接続オプション」が開きます。Windows OpenSSH の設定にある `Host` 別名と、WSL の検索ルートを入力します。検索ルートには `~/example-projects` や `/home/example-user/example-projects` のように WSL のパスを指定します。値は利用する環境に合わせてください。

「接続テスト」を押すと、入力中の設定でセッション一覧とプロジェクト一覧の取得を試します。失敗した場合は入力や SSH 設定を確認して再試行できます。「保存」を押すと設定が適用され、一覧を取得します。「キャンセル」すると編集中の変更は破棄されます。初回は、接続テストまたは保存を行うまでランチャーからの SSH 通信は発生しません。

### 接続タブ

接続先と検索ルートの組み合わせは、セッション一覧の上に名前付きのタブとして並びます。「＋」を押すと「接続タブを追加」が開き、表示名、Host 別名、検索ルートを入力して保存すると新しいタブが選択されます。表示名を空欄にすると Host 別名を表示名にします。選択中のタブの内容は「オプション」から編集・保存します。

- 同じ Host 別名で検索ルートだけが異なるタブ（例：WSL 側の `~/example-projects` と Windows 側の `/mnt/c/example-dev`）では、セッション一覧は共通のまま、プロジェクト候補だけを切り替えます。検索ルートは接続先の WSL から見たパスです。
- 別の Host 別名のタブに切り替えると、セッション一覧とプロジェクト候補の両方を取得し直します。
- 一覧の取得中でもタブを切り替えられます。切り替え前のタブ向けの応答が遅れて届いても、現在のタブの一覧には反映しません。
- セッションの停止・削除は、確認画面に接続先と対象名を表示し、処理が終わるまでタブの切り替えと追加を止めます。

タブの一覧と選択中のタブは Windows ユーザーごとの `%LOCALAPPDATA%\HerdrSshLauncher\settings.json` に保存され、再起動後も復元されます。タブ追加前の形式（接続先 1 件）の設定ファイルは、Host 別名を表示名とした最初のタブとして読み込まれ、次にタブを追加・切り替え・保存したときに新しい形式で保存されます。以前の既定値で起動していた場合は、初回に設定してください。

設定ファイルの例は以下のとおりです。

```json
{
  "profiles": [
    { "name": "WSL", "host": "example-wsl", "root": "~/example-projects" },
    { "name": "Windows", "host": "example-wsl", "root": "/mnt/c/example-dev" }
  ],
  "selected": 0
}
```

## うまくいかないとき

| 症状 | 確認すること |
| --- | --- |
| 普通のSSHは通るが、GUIの一覧取得は認証に失敗する | 一覧には入力なしの認証が必要です。パスフレーズ付きの鍵を使用している場合はWindowsのssh-agentに登録し、初回手順の `BatchMode=yes` のコマンドを再実行します。 |
| ホスト鍵エラーが出る | 通常の端末で接続先の指紋を確認します。以前と鍵が変わった場合は、接続先側で変更理由と新しい指紋を確認してください。 |
| 稼働中の行を選んでも再接続できない | `herdr --version` を確認します。再接続は既存ソケットにだけ接続する経路を上流ソースで確認した安定版 0.6.10、0.7.0、0.8.0、0.9.0、0.9.4、0.9.5 で有効です。 |
| Windows Terminalが開かない | PowerShellから `wt.exe` が起動できるか確認します。端末が開いてすぐエラーが出る場合は、端末内の出力を確認します。 |
| 「削除結果は不明」と表示される | 通信が回復したら「更新」を押し、対象が残っているかを確認します。削除要求は自動で再送されません。 |
| 「停止結果は不明」と表示される | 通信の回復後に「更新」を押し、対象の状態を確認します。まだ稼働中で停止する場合は、対象を選んで再度確認します。 |
| 「作成結果不明」と表示される | 端末に表示された名前を確認し、GUIを更新します。稼働が確認できなければ、端末で前回の起動が失敗したことを確認してから再作成します。 |

## 開発・検証

WSLでリモート処理のテストを実行するには、リポジトリ直下で `python3 -m unittest discover -s tests` を実行します。実機では、一覧、再接続、新規ペインの `pwd`、切断後の再接続を確認します。Windows ビルド、接続オプションのテスト、Linux テストは PR の GitHub Actions で確認できます。接続オプションのテストは Windows で `dotnet run --project tests/ConnectionOptionsChecks.csproj` を実行します。対象のWindows PCとWSL2をつないだ一連の動作は実機検証待ちです。

新規名の排他保証は、同じWSLユーザーでランチャーのロックを共有する起動同士に適用されます。手動CLIも含めて同名の新規作成を厳密に制御するには、herdr側の新規限定APIが必要です。 [要件定義書](docs/requirements.md)
