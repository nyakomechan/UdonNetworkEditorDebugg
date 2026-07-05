# Udon Network Debugger

VRChat ワールドの変数同期・ネットワークイベントを、ビルドせずに Unity エディター上 (ClientSim) だけでデバッグするためのエディター拡張です。

メニュー `Tools > Udon Network Debugger` からウィンドウを開き、Play Mode に入ると使用できます。

## 機能

- **同期変数 (`[UdonSynced]`) のライブ表示・編集**
  - 「値を書き込み」: `SetProgramVariable` のみ (オーナー側での変更に相当)
  - 「受信をシミュレート」: 値の書き込み + `OnDeserialization` 発火 (他クライアントからの同期受信を再現)
- **同期ラウンドトリップ**: `OnPreSerialization → OnPostSerialization → OnDeserialization` を順に発火し、送信側→受信側のイベント順序を 1 クライアント内で検証
- **ネットワークログ**: `SendCustomNetworkEvent` (パラメータ値含む) / `RequestSerialization` / プレイヤー参加・退出を時刻付きで記録。カテゴリ色分け、対象オブジェクトへのピン移動付き
- **カスタムイベントの手動送信**: エントリポイントのドロップダウンから選択してネットワーク / ローカル送信。`[NetworkCallable]` のパラメータ付きイベントは、メタデータから型別の入力フィールドを自動生成
- **プレイヤーシミュレーション**: リモートプレイヤーの追加・退出 (`OnPlayerJoined` / `OnPlayerLeft` のテスト)、任意プレイヤーへのオーナー移譲 (`OnOwnershipTransferred` 発火)

## 導入

VPM パッケージ (`com.nyakomechan.udon-network-debugger`) です。

1. このリポジトリを Unity プロジェクトの `Packages/` 直下に clone します (埋め込みパッケージとして認識されます)。

   ```
   cd <YourProject>/Packages
   git clone https://github.com/nyakomechan/UdonNetworkEditorDebugg.git com.nyakomechan.udon-network-debugger
   ```

2. VRChat SDK コントロールパネルの Settings で「Enable ClientSim」をオンにします。
3. Play Mode に入り、`Tools > Udon Network Debugger` を開きます。

## 動作要件

- Unity 2022.3 系
- VRChat Worlds SDK 3.10 以降 (ClientSim・UdonSharp 同梱)

## 制限事項

- ClientSim は 1 クライアントのシミュレーションのため、ターゲット `Others` のイベントは実行されません (ログには記録されます)。
- ClientSim では `RequestSerialization()` 単体では `OnPreSerialization` が発火しません (実クライアントとの差異)。代わりに「同期ラウンドトリップ」を使ってください。
- 配列型のパラメータ・同期変数の編集は未対応です (表示のみ)。
- ネットワークイベントのログは SDK 内部の `NetworkCalling.SendCustomNetworkEventProxy` (internal) にリフレクションで購読しています。SDK 更新で構造が変わった場合、ログ機能のみが無効化され他の機能には影響しません。

## ファイル構成

- `package.json` — VPM パッケージ定義
- `Editor/UdonNetworkDebuggerWindow.cs` — デバッグウィンドウ本体
- `Editor/UdonNetworkDebugLog.cs` — Play Mode 中に SDK フックへ購読するロガー (ウィンドウを閉じていても記録)

## License

MIT
