# auto zenstudy

ZEN Studyの動画・確認テスト・レポートを、同じ章の中で順に進める個人制作のWindows向けツールです。TampermonkeyスクリプトがZEN Study上の教材と結果を判定して次の教材を開き、Windows補助アプリがMuseへ解答・入力などの依頼を送ります。

## 構成

このツールは、次の2つの要素を組み合わせて動作します。

- **`auto-zenstudy.user.js`（Tampermonkeyスクリプト）**: ZEN Study上の教材一覧と進捗・結果を確認し、同じ章で直後に解放された次の教材を開きます。
- **`AutoZenStudy.exe`（Windows補助アプリ）**: 現在の教材を指定し、Museのサイドパネルへ作業依頼を送ります。

## 手元で試した環境

- Windows 11 Home（64ビット）
- Brave
- Tampermonkey
- Muse from Meta
- .NET 8 Desktop Runtime（x64）

## 導入

> 旧版の「ZEN Study × Muse」から移行する場合は、先に旧スクリプトをオフにし、旧補助アプリを閉じてから導入してください。

1. [v1.0.0のリリース](../../releases/tag/v1.0.0)から `auto-zenstudy-1.0.0.zip` をダウンロードして展開します。
2. Tampermonkeyに `auto-zenstudy.user.js` を登録します。
3. `AutoZenStudy.exe` を起動します。

## 旧版スクリプト 1.3.3

[ZEN-Study-Muse.user.js（1.3.3）](legacy/ZEN-Study-Muse.user.js) は、以前の「ZEN × Muse」を使い続けるためのスクリプトです。手元にある旧版の補助アプリ `ZenMuse.exe` または `ZenMuse-1.3.4.exe` と組み合わせて使います。

1. Tampermonkeyに旧版スクリプトを登録し、`auto-zenstudy.user.js` をオフにします。
2. `AutoZenStudy.exe` を閉じ、旧版の補助アプリを起動します。
3. ZEN Studyを再読み込みし、「ZEN × Muse」の「開始」を押します。


## 実行手順

1. `AutoZenStudy.exe` を起動した状態にします。
2. ZEN Studyの教材を開き、Museのサイドパネルを表示したままにします（スクリプトの登録直後は、ZEN Studyのページを再読み込みしてください）。
3. ページの「auto zenstudy」で「開始」を押します。

## 停止方法

- ページの「停止」を押すと、自動進行が止まります。
- Museがすでに作業中の場合は、Muse側でも停止してください。
- 補助アプリのウィンドウを閉じると、監視が終了します。

## 動作仕様

### 教材ごとの進み方

- **動画**: 再生終了と視聴済み表示を確認してから、次の教材へ進みます。
- **確認テスト**: Museに解答・入力・答え合わせを依頼し、合格を確認してから次の教材を開きます。
- **レポート**: Museに解答・入力・提出を依頼し、提出完了または採点待ちの表示を確認してから次の教材へ進みます。

### 実行中の挙動

- **依頼対象の指定**: Museへの依頼には教材名と教材番号を添え、サイドパネルで選択されているZEN Studyのタブを読み直して、対象が一致する場合に作業するよう指定します。
- **ボタンの一時非表示**: 自動化中は、教材パネルの「×」と拡大・縮小ボタンが非表示になります。「停止」や自動化の終了で表示が戻ります。
- **フォーカスが外れたときの再開**: Museへの入力中にフォーカスが外れた場合は、マウスボタンを離したあと、同じ教材と入力欄の状態を確認して再開します。依頼文が途中まで入っていた場合は入れ直し、別の下書きが入っている場合はその内容を保持します。

## 検証の範囲

- **模擬ページで確認済み**: 教材の切り替えと提出結果の判定
- **未検証**: v1.0.0でMuseが実際の教材を連続して読み直し、レポートを提出する一連の動作

## 補助アプリのビルド

ソースコードからビルドする場合は、Windowsの .NET 8 SDK を使い、リポジトリのルートから以下を実行します。

```powershell
dotnet publish .\AutoZenStudy.csproj -c Release -r win-x64 --self-contained false -p:PublishSingleFile=true -o .\dist
.\dist\AutoZenStudy.exe --self-test
```

## AIの使用について

このツールの開発にはAIを使用しました。実装とデバッグの補助にCodexを使い、READMEの添削にはGemini 4 Neonを使いました。また、ツールの実行時には確認テストやレポートの解答・入力などをMuseに依頼します。
