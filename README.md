# ActivityLogger

Windowsで前面にあるアプリとウィンドウタイトルを時刻付きで記録します。日報を作成するときは、選んだ日のCSVをCopilotに添付できます。

## ダウンロード

1. [GitHub Releasesの最新版](https://github.com/yuma1nu/ActivityLogger/releases/latest)を開きます。
2. 通常のIntel・AMD製64ビットPCでは `ActivityLogger-win-x64.zip`、Arm版Windowsでは `ActivityLogger-win-arm64.zip` をダウンロードします。PCの種類は Windows の「設定 → システム → バージョン情報 → システムの種類」で確認できます。
3. ZIPを「すべて展開」して、展開先の `ActivityLogger.exe` を起動します。配布版には .NET ランタイムが含まれています。

## 起動と操作

1. `ActivityLogger.exe` を起動すると、通知領域のアイコンから状態を確認できます。アイコンが隠れている場合は通知領域の上向き矢印を開きます。
2. アイコンの右クリックメニューから、記録の一時停止・再開、ログフォルダーの表示、終了ができます。
3. 「設定」で離席の判定時間を変更できます。初期値は5分です。タイトルを伏せたいアプリは `outlook.exe` のような実行ファイル名を1行に1つ指定します。変更はそれ以降の記録に適用されます。
4. 自動起動する場合は「Windowsへのサインイン時に自動起動する」をオンにします。実行ファイルを移動した場合は、移動先から起動して設定を入れ直してください。

## CSVと日報

- `%LOCALAPPDATA%\ActivityLogger\Logs` にPCのローカル日付で `activity-YYYY-MM-DD.csv` を保存します。1区間につき1行で、開始・終了時刻、使用秒数、アプリ名、実行ファイル名、ウィンドウタイトル、状態を出力します。
- `active` は前面ウィンドウの使用区間です。`idle`、`locked`、`sleeping`、`unavailable` の行では、アプリとタイトルの列は空欄です。一時停止中の時間は空白になります。
- 「今日のCSVを書き出す」で、進行中の区間を現在時刻まで含むコピーを `Exports` に作ります。Copilotに添付する際はこのコピーを使えます。過去の分は `Logs` にあります。
- 日報では `active` の秒数を集計し、タイトルを手がかりに作業別にまとめます。Copilotが参照できるメール、Teams、資料から作業内容を補い、会議情報は必要に応じて補足欄に載せます。
- CSVの時間は前面ウィンドウと入力状況に基づきます。バックグラウンドで聞いている会議や、入力せずに読んでいる時間は、実際の作業内容とずれる場合があります。

### OneDriveへアップロードする

1. 「設定」に、職場のOneDriveで使うサインインアカウントと、自分のOneDrive内に作成済みのフォルダーを入力します。フォルダーは `日報/受付` のように OneDrive ルートからのパスで指定します。
2. トレイの「日報用CSVをOneDriveに送る」を選びます。ActivityLoggerが日報用のCSVを作成し、バックグラウンドのPowerShellで `Connect-MgGraph` を使ってアップロードします。初回やサインインの期限切れ時にはMicrosoftのサインイン画面が開く場合があります。Graph PowerShell用モジュールがない場合は、PowerShell Galleryから現在のWindowsユーザーにインストールするか確認します。
3. 成功すると通知が表示されます。失敗した場合は「送信待ちのCSVを再送」で同じCSVを再送できます。「送信待ちを取り消す」を選ぶと再送を解除でき、ローカルのCSVは `Exports` に残ります。

新しい送信には日付と時刻付きの一意なファイル名が付きます。Copilotの日報作成を自動化する場合は、同じOneDriveフォルダーの新規ファイルをトリガーにして、職場のMicrosoft 365側でワークフローを設定します。

## ビルド

Windowsで .NET 10 SDKを使います。次のコマンドで、配布版と同じランタイム同梱の実行ファイルを作成できます。

```powershell
dotnet publish .\ActivityLogger.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:DebugType=embedded
```

`bin\Release\net10.0-windows\win-x64\publish` に `ActivityLogger.exe` が作成されます。Arm版Windows向けにビルドする場合は、`win-x64` を `win-arm64` に置き換えてください。
