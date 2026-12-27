# SoundRoute

Windowsの音まわり——出力デバイス切替、アプリごとの音量、マイク、配信・通話への音のミックス——を、ひとつの画面で見て・触れるようにするデスクトップアプリです。

「今どこから音が出ていて、どのアプリがどれくらいの音量で、マイクの音はどこへ送られているか」を、線でつないだ配線図として視覚的に管理できます。

| 聞く（出力切替・アプリ音量） | 録音・送信（マイク切替） | 音のミックス（配線図） |
|---|---|---|
| <img src="screenshot-listen.png" width="280"> | <img src="screenshot-record.png" width="280"> | <img src="screenshot-mix.png" width="280"> |

## 機能

| 機能 | 内容 |
|---|---|
| 出力デバイス切替 | アイコンをクリックして既定の出力先を切替。音量バーとミュートは選択中デバイスに追従 |
| アプリ音量 | アプリごとの音量・ミュート・レベルメーター。表示は現在の出力デバイス上のセッション基準 |
| マイク切替 | 既定マイクの切替と音量・ミュート |
| ショートカットキー | 出力切替／マイク切替／マイクミュートを任意のキー組み合わせに割当（既定: `Ctrl+Alt+Shift+P` / `R` / `M`） |
| トレイ常駐 | タスクトレイのアイコンから、出力切替＋アプリ音量のクイックポップアップ |
| 音のミックス（任意） | Voicemeeter連携で、2本のマイク・PCの音・キャプチャーボードの音などをドラッグ配線でDiscord／OBS等へ送る。送信先の名前・アイコンは変更可能 |
| アプリ別の送り先 | アプリごとにVoicemeeterの仮想入力へ振り分け、相手の声とゲーム音などを分離 |
| マイク調整 | Voicemeeter経由でマイクごとのゲイン／コンプレッサーを調整 |
| キャプチャ音 | キャプチャーボードの音をそのままPCの出力で聞く（モノラル→ステレオ変換つき） |
| INZONE Buds自動切替 | イヤホンをケースから出す／戻すのに合わせて出力先を自動切替し、元のデバイスへ復帰（バッテリー残量表示つき） |
| 表示のカスタマイズ | デバイス・アプリの並べ替え、名前変更、非表示、録音・送信エリアの表示／非表示。ウィンドウ幅で1列⇔2列に切り替わるレスポンシブレイアウト |
| 更新チェック | 起動時と常駐中3時間ごとにGitHub Releasesを確認し、新しいバージョンがあれば通知。通知をクリックするとダウンロード・置き換え・再起動まで自動で行います |

Voicemeeter連携とINZONE自動切替は、該当するソフト／機器がない環境では自動的に無効になり、他の機能はそのまま使えます。

## 動作環境

- Windows 10 / 11（64bit）
- 配布版（exe）は自己完結型のため、.NETランタイムの別途インストールは不要です
- 音のミックス機能を使う場合のみ [Voicemeeter Banana](https://vb-audio.com/Voicemeeter/banana.htm)（またはPotato）が必要です。未インストールの場合はアプリ内で案内が表示されます

## インストール

1. [Releases](../../releases) から最新の `SoundRoute.exe` をダウンロードします
2. ダウンロードした `SoundRoute.exe` を好きな場所に置いて実行します（インストーラーはありません）
3. 設定は `%APPDATA%\SoundRoute\config.json` に保存されます。アンインストールは `SoundRoute.exe` とこの設定フォルダを削除するだけです
4. 更新は、アプリ内の通知をクリックするだけです（ダウンロード・置き換え・再起動まで自動）。手動で新しい `SoundRoute.exe` に置き換えても構いません。設定はそのまま引き継がれます

### SmartScreenの警告が出た場合

配布exeにはコード署名を付けていないため、初回実行時にWindows SmartScreenの「WindowsによってPCが保護されました」という警告が表示されることがあります。内容を確認のうえ「詳細情報」→「実行」で起動できます。不安な場合はソースコードから自分でビルドしてください（下記）。

## 使い方

- **聞くエリア**（緑）: 出力デバイスのアイコンをクリックすると切替。音量バーは選択中デバイスの音量です。下のアプリ音量でアプリごとに調整できます
- **録音・送信エリア**（琥珀）: マイクの切替と音量。「送信する音をミックス」を開くと配線図が現れ、左の音源から右の送信先へドラッグしてつなぐ／外すことができます。つながっている線だけが表示されます
- **配線ウィンドウ**: 「配線を開く」で、アプリ単位の送り先やマイクのゲイン／コンプレッサーまで調整できる別ウィンドウが開きます
- **トレイ**: トレイアイコンを左クリックでクイック音量ポップアップ、右クリックでメニュー
- **設定**（⚙）: 表示項目／ショートカットキー／送信先／その他のタブで一括設定。ショートカットはFキーやメディアキーの単独割当も可能です
- デバイスやアプリはドラッグで並べ替え、✎または右クリックで名前変更・非表示ができます

## プライバシー

- テレメトリや利用状況の送信は一切ありません。広告もありません
- 設定・ログはすべてローカル（`%APPDATA%\SoundRoute\`）にのみ保存されます
- ネットワーク通信は、更新チェック（起動時と常駐中3時間ごとのGitHub Releases APIへの問い合わせ）と、更新ボタンを押したときの新版ダウンロードのみです。更新チェックは設定でオフにできます
- アプリのアイコンはローカルの実行ファイルから読み取って表示するだけで、外部に送信されません
- VoicemeeterのAバスやデバイスのフォーマット（サンプルレート等）には触れません。通常の再生経路を邪魔しない設計です

## トラブルシュート

- **起動しない／SmartScreenで止まる**: 上記のSmartScreen案内を参照してください
- **ショートカットキーが効かない**: 他のアプリと競合している可能性があります。設定→ショートカットキーで別の組み合わせに変更してください
- **ミックスの配線が反映されない**: Voicemeeterが起動しているか、Discord／OBS側の入力に `Voicemeeter Out B1`（または設定した送信先） が選ばれているかを確認してください。アプリの送信先名の下に、選ぶべき受け取り名が表示されます
- **INZONE Budsの自動切替が動かない**: INZONE Hub等がデバイスを掴んでいると検知できません。フッターの表示で状態を確認し、競合するアプリを終了してください
- **キャプチャ音が二重に聞こえる**: 旧来のモノラル→ステレオ変換ツールやVB-Cableの「このデバイスを聴く」が有効だと二重になります。どちらか一方を止めてください
- **設定を初期化したい**: アプリを終了し、`%APPDATA%\SoundRoute\config.json` を削除して再起動してください
- ログは `%APPDATA%\SoundRoute\logs\` にあります。不具合報告の際は添付していただけると助かります（個人情報が含まれる場合は伏せてください）

## ソースからビルド

[.NET 10 SDK](https://dotnet.microsoft.com/download) が必要です。

```powershell
# 実行（開発用）
dotnet run --project src/SoundRoute/SoundRoute.csproj

# 配布用 exe（自己完結・単一ファイル）
dotnet publish src/SoundRoute/SoundRoute.csproj -p:PublishProfile=win-x64
# 出力: publish/win-x64/SoundRoute.exe
```

プロファイルを使わない場合は次のコマンドでも同じです。

```powershell
dotnet publish src/SoundRoute/SoundRoute.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o publish/win-x64
```

## ライセンス

[MIT License](LICENSE) です。

同梱物:
- フォント「LINE Seed JP」— SIL Open Font License 1.1（© LY Corporation）。ライセンス文は `src/SoundRoute/Assets/Fonts/OFL.txt`
- [NAudio](https://github.com/naudio/NAudio) — MIT License

詳細は [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) を参照してください。

## 商標・免責

- 本アプリは非公式の個人開発ツールです。Voicemeeter／VB-Audio、Discord、OBS、INZONE／Sony、EarTrumpet、SoundSwitch等の各社・各プロジェクトとは関係ありません。各名称は互換性・連携先の説明のためにのみ使用しています
- 本ソフトウェアは現状有姿（AS IS）で提供され、動作の保証はありません。使用によって生じた損害について作者は責任を負いません。自己責任でご利用ください

## サポート

気に入っていただけたら、コーヒー代の応援をいただけると励みになります。

[![Buy Me A Coffee](https://cdn.buymeacoffee.com/buttons/v2/default-yellow.png)](https://buymeacoffee.com/yayodog7)
