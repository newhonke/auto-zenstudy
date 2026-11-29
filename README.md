# auto zenstudy

ZEN Studyの動画、確認テスト、レポートを、同じ章の中で順に進める個人制作のWindows向けツールです。

## AIの使用について

このツールの開発にはAIを使用しました。実装とデバッグの補助にCodexを使い、READMEの添削にはGemini 4 Neonを使いました。ツールを実行すると、確認テストやレポートの解答・入力などをMuseに依頼します。

## 構成

- Tampermonkeyの `auto-zenstudy.user.js` は、教材一覧と進捗を確認し、直後に解放された教材を開きます。
- 補助アプリの `AutoZenStudy.exe` は、Museのサイドパネルへ現在の教材を指定した依頼を送ります。

## 手元で試した環境

- Windows 11 Home（64ビット）
- Brave
- Tampermonkey
- Muse from Meta
- .NET 8 Desktop Runtime（x64）

## 導入

1. [v1.0.0のリリース](../../releases/tag/v1.0.0)から `auto-zenstudy-1.0.0.zip` をダウンロードして展開します。
2. Tampermonkeyで `auto-zenstudy.user.js` を登録します。
3. `AutoZenStudy.exe` を起動します。

旧版のZEN Study × Museから移行する場合は、旧スクリプトをオフにし、旧補助アプリを閉じてから導入してください。

## 実行手順

1. `AutoZenStudy.exe` を起動した状態にします。
2. ZEN Studyの教材を開き、Museのサイドパネルを表示したままにします。スクリプトの登録直後はZEN Studyを再読み込みします。
3. ページの「auto zenstudy」で「開始」を押します。

## 停止方法

- ページの「停止」を押すと、自動進行が止まります。
- Museがすでに作業中の場合は、Muse側でも停止してください。
- 補助アプリのウィンドウを閉じると、監視が終了します。

## 動作仕様

### 教材ごとの進み方

- 動画は、再生終了と視聴済み表示を確認してから次へ進みます。
- 確認テストでは、Museに解答・入力・答え合わせを依頼し、合格を確認してから次を開きます。
- レポートでは、Museに解答・入力・提出を依頼し、提出完了や採点待ちの表示を確認してから次へ進みます。

### 実行中の挙動

- Museへの依頼には教材名と教材番号を添えます。サイドパネルで選択されているZEN Studyのタブを読み直し、対象が一致する場合に作業するよう指定します。
- 自動化中は教材パネルの「×」と拡大・縮小ボタンが非表示になります。「停止」や自動化の終了で表示が戻ります。
- Museへの入力中にフォーカスが外れた場合は、マウスボタンを離したあと、同じ教材と入力欄の状態を確認して再開します。依頼文が途中まで入っていた場合は入れ直し、別の下書きが入っている場合はその内容を保持します。

## 検証の範囲

教材の切り替えと提出結果の判定は模擬ページで確認しました。v1.0.0でMuseが実際の教材を連続して読み直し、レポートを提出するところは未検証です。

## 補助アプリのビルド

Windowsの .NET 8 SDKで、リポジトリのルートから実行します。

```powershell
dotnet publish .\AutoZenStudy.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o .\dist
.\dist\AutoZenStudy.exe --self-test
```
