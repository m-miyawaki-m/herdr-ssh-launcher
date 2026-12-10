# herdr SSHランチャー

WindowsからSSHでWSL2のherdrセッションに接続する1画面のランチャーです。

## 起動

- Windowsに Windows Terminal、Windows OpenSSH Client、.NET 8 Desktop Runtimeを用意します。ソースから起動・ビルドする場合は .NET 8 SDK が必要です。
- WSL2に Python 3.9 以降とherdrを用意します。herdrはSSHコマンドのPATHまたは `~/.local/bin/herdr` に配置します。
- WindowsのSSH設定に `desktop-wsl2` を用意し、通常の端末で接続先の指紋を確認します。一覧の取得には `ssh -T -o BatchMode=yes desktop-wsl2 true` が成功する認証設定が必要です。

```powershell
dotnet run --project HerdrLauncher.csproj
```

配布用にビルドする場合は `dotnet publish -c Release -r win-x64 --self-contained false` を実行します。

別名と検索ルートを変更する場合は、`%LOCALAPPDATA%\HerdrSshLauncher\settings.json` を作成します。

```json
{
  "host": "desktop-wsl2",
  "root": "~/dev"
}
```

## 操作

- 稼働中の行を選択して「再接続」します。
- プロジェクトを選択して「新規作成」します。端末が開いたらGUIを更新し、セッションの稼働を確認できます。作成結果が不明な場合は、端末の出力を確認してから再作成します。

再接続にはherdrの既存ソケット専用クライアントを使用します。リリースソースで入口を照合した安定版は 0.6.10、0.7.0、0.8.0、0.9.0、0.9.4、0.9.5 です。実機版での挙動は下記の手順で確認してください。その他の版では再接続を無効にしています。

新規名にはランダムな接尾辞を使い、WSL側で名前ごとのロックを取得してから、稼働中・保存済みの名前を再確認します。同じロックを使うランチャー同士が保証範囲です。手動CLIが、その短い間に同じ生成名を指定した場合の厳密な排他はherdr側の新規限定APIが必要です。

## 検証

WSLでリモート処理のテストを実行できます。

```bash
python3 -m unittest discover -s tests
```

WindowsとWSLをつないだ状態で、一覧、別端末での再接続、停止・消失したセッションへの再接続拒否、新規ペインの `pwd`、切断後の再接続を確認します。異常系と実機確認の手順は [要件定義書](docs/requirements.md) を参照してください。
