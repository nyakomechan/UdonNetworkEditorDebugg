using System;
using System.Collections.Generic;
using System.Linq;
using UnityEditor;
using UnityEngine;
using VRC.SDK3.ClientSim;
using VRC.SDK3.Network;
using VRC.SDK3.UdonNetworkCalling;
using VRC.SDKBase;
using VRC.Udon;
using VRC.Udon.Common;
using VRC.Udon.Common.Interfaces;

namespace UdonNetworkDebugger
{
    /// <summary>
    /// ClientSim (Play Mode) 上で Udon の変数同期・ネットワークイベントをデバッグするウィンドウ。
    ///
    /// できること:
    /// - 同期変数のリアルタイム表示・書き換え(オーナー側の変更 / リモートからの受信シミュレート)
    /// - OnPreSerialization → OnPostSerialization → OnDeserialization のラウンドトリップ発火
    /// - SendCustomNetworkEvent / RequestSerialization の呼び出しログ
    /// - 任意のカスタムイベントの手動送信(ネットワーク / ローカル)
    /// - リモートプレイヤーの追加・削除(OnPlayerJoined / OnPlayerLeft のテスト)とオーナー移譲
    /// </summary>
    public class UdonNetworkDebuggerWindow : EditorWindow
    {
        private const double BehaviourListRefreshIntervalSeconds = 2.0;

        private Vector2 _mainScroll;
        private Vector2 _logScroll;
        private int _lastLogCount;

        private bool _playersFoldout = true;
        private bool _behavioursFoldout = true;
        private bool _detailFoldout = true;
        private bool _logFoldout = true;

        private string _newPlayerName = "";

        private UdonBehaviour[] _behaviours = Array.Empty<UdonBehaviour>();
        private double _nextBehaviourRefreshTime;
        private UdonBehaviour _selected;

        private int _ownerPlayerIndex;
        private int _eventIndex;
        private string _eventNameOverride = "";
        private NetworkEventTarget _eventTarget = NetworkEventTarget.All;

        // [NetworkCallable] イベントのパラメータ編集バッファ (イベント名単位で保持)
        private string _paramBufferEventName;
        private Type[] _eventParamTypes;
        private object[] _eventParamValues;

        private string _editingSymbol;
        private object _editingValue;

        [MenuItem("Tools/Udon Network Debugger")]
        private static void Open()
        {
            UdonNetworkDebuggerWindow window = GetWindow<UdonNetworkDebuggerWindow>("Udon Net Debugger");
            window.minSize = new Vector2(420, 400);
        }

        private void OnEnable()
        {
            UdonNetworkDebugLog.Changed += Repaint;
        }

        private void OnDisable()
        {
            UdonNetworkDebugLog.Changed -= Repaint;
        }

        private void OnInspectorUpdate()
        {
            // Play 中は同期変数の値を約10fpsでライブ更新する
            if (EditorApplication.isPlaying)
            {
                Repaint();
            }
        }

        private void OnGUI()
        {
            if (!EditorApplication.isPlaying)
            {
                EditorGUILayout.HelpBox(
                    "Play Mode に入ると ClientSim 上で Udon の同期変数・ネットワークイベントをデバッグできます。\n" +
                    "同期変数のライブ表示 / 書き換え、OnDeserialization の発火、ネットワークイベントのログ・手動送信、" +
                    "リモートプレイヤーの追加(OnPlayerJoined テスト)などが可能です。",
                    MessageType.Info);

                if (GUILayout.Button("▶ Play Mode を開始"))
                {
                    EditorApplication.isPlaying = true;
                }
                return;
            }

            if (!ClientSimMain.HasInstance())
            {
                EditorGUILayout.HelpBox(
                    "ClientSim が起動していません。\n" +
                    "VRChat SDK コントロールパネルの Settings で「Enable ClientSim」をオンにして、Play Mode に入り直してください。",
                    MessageType.Warning);
                return;
            }

            _mainScroll = EditorGUILayout.BeginScrollView(_mainScroll);

            DrawPlayersSection();
            DrawBehavioursSection();
            DrawSelectedSection();
            DrawLogSection();

            EditorGUILayout.EndScrollView();
        }

        // ---------------------------------------------------------------- players

        private static List<VRCPlayerApi> GetPlayers()
        {
            List<VRCPlayerApi> players = VRCPlayerApi.AllPlayers;
            return players == null
                ? new List<VRCPlayerApi>()
                : players.Where(p => p != null).ToList();
        }

        private void DrawPlayersSection()
        {
            _playersFoldout = EditorGUILayout.BeginFoldoutHeaderGroup(_playersFoldout, "プレイヤー");
            if (_playersFoldout)
            {
                List<VRCPlayerApi> players = GetPlayers();
                foreach (VRCPlayerApi player in players)
                {
                    EditorGUILayout.BeginHorizontal();

                    string tags = (player.isLocal ? " [Local]" : "") + (player.isMaster ? " [Master]" : "");
                    EditorGUILayout.LabelField($"ID {player.playerId}  {player.displayName}{tags}");

                    using (new EditorGUI.DisabledScope(player.isLocal))
                    {
                        if (GUILayout.Button("退出させる", GUILayout.Width(90)))
                        {
                            UdonNetworkDebugLog.Add(UdonNetworkDebugLog.CategoryPlayer,
                                $"デバッガー操作: {player.displayName} (ID {player.playerId}) を退出させます");
                            ClientSimMain.RemovePlayer(player);
                        }
                    }

                    EditorGUILayout.EndHorizontal();
                }

                EditorGUILayout.BeginHorizontal();
                _newPlayerName = EditorGUILayout.TextField(_newPlayerName);
                if (GUILayout.Button("リモートプレイヤーを追加", GUILayout.Width(170)))
                {
                    string name = string.IsNullOrWhiteSpace(_newPlayerName) ? null : _newPlayerName.Trim();
                    UdonNetworkDebugLog.Add(UdonNetworkDebugLog.CategoryPlayer,
                        $"デバッガー操作: リモートプレイヤーを追加します{(name != null ? $" ({name})" : "")}");
                    ClientSimMain.SpawnRemotePlayer(name);
                    _newPlayerName = "";
                }
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.LabelField("追加/退出で OnPlayerJoined / OnPlayerLeft が発火します。", EditorStyles.miniLabel);
            }
            EditorGUILayout.EndFoldoutHeaderGroup();
            EditorGUILayout.Space();
        }

        // ---------------------------------------------------------------- behaviour list

        private void RefreshBehaviours(bool force = false)
        {
            if (!force && EditorApplication.timeSinceStartup < _nextBehaviourRefreshTime)
            {
                return;
            }
            _nextBehaviourRefreshTime = EditorApplication.timeSinceStartup + BehaviourListRefreshIntervalSeconds;

            _behaviours = FindObjectsByType<UdonBehaviour>(FindObjectsInactive.Include, FindObjectsSortMode.None)
                .OrderBy(b => b.name, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }

        private static string GetOwnerLabel(UdonBehaviour behaviour)
        {
            VRCPlayerApi owner = Networking.GetOwner(behaviour.gameObject);
            return owner == null ? "?" : $"{owner.displayName} (ID {owner.playerId})";
        }

        private void DrawBehavioursSection()
        {
            RefreshBehaviours();

            _behavioursFoldout = EditorGUILayout.BeginFoldoutHeaderGroup(_behavioursFoldout, $"UdonBehaviour ({_behaviours.Length})");
            if (_behavioursFoldout)
            {
                if (GUILayout.Button("一覧を更新", GUILayout.Width(100)))
                {
                    RefreshBehaviours(force: true);
                }

                foreach (UdonBehaviour behaviour in _behaviours)
                {
                    if (behaviour == null)
                    {
                        continue;
                    }

                    string program = behaviour.programSource != null ? behaviour.programSource.name : "(no program)";
                    string label = $"{behaviour.name}  |  {program}  |  Sync: {behaviour.SyncMethod}";

                    bool selected = _selected == behaviour;
                    bool nowSelected = GUILayout.Toggle(selected, label, "Button");
                    if (nowSelected != selected)
                    {
                        _selected = nowSelected ? behaviour : null;
                        _editingSymbol = null;
                        _eventIndex = 0;
                        _paramBufferEventName = null;
                        if (_selected != null)
                        {
                            EditorGUIUtility.PingObject(_selected.gameObject);
                        }
                    }
                }
            }
            EditorGUILayout.EndFoldoutHeaderGroup();
            EditorGUILayout.Space();
        }

        // ---------------------------------------------------------------- selected behaviour

        private void DrawSelectedSection()
        {
            _detailFoldout = EditorGUILayout.BeginFoldoutHeaderGroup(_detailFoldout, "選択中の UdonBehaviour");
            if (_detailFoldout)
            {
                if (_selected == null)
                {
                    EditorGUILayout.HelpBox("上の一覧から UdonBehaviour を選択してください。", MessageType.None);
                }
                else
                {
                    DrawOwnershipControls();
                    EditorGUILayout.Space();
                    DrawSyncedVariables();
                    EditorGUILayout.Space();
                    DrawSerializationControls();
                    EditorGUILayout.Space();
                    DrawEventControls();
                }
            }
            EditorGUILayout.EndFoldoutHeaderGroup();
            EditorGUILayout.Space();
        }

        private void DrawOwnershipControls()
        {
            EditorGUILayout.LabelField("オーナーシップ", EditorStyles.boldLabel);
            EditorGUILayout.LabelField($"現在のオーナー: {GetOwnerLabel(_selected)}");

            List<VRCPlayerApi> players = GetPlayers();
            if (players.Count == 0)
            {
                return;
            }

            string[] names = players.Select(p => $"ID {p.playerId}: {p.displayName}{(p.isLocal ? " [Local]" : "")}").ToArray();
            _ownerPlayerIndex = Mathf.Clamp(_ownerPlayerIndex, 0, players.Count - 1);

            EditorGUILayout.BeginHorizontal();
            _ownerPlayerIndex = EditorGUILayout.Popup(_ownerPlayerIndex, names);
            if (GUILayout.Button("オーナー変更", GUILayout.Width(100)))
            {
                VRCPlayerApi newOwner = players[_ownerPlayerIndex];
                Networking.SetOwner(newOwner, _selected.gameObject);
                UdonNetworkDebugLog.Add(UdonNetworkDebugLog.CategoryOwnership,
                    $"{_selected.name}: オーナーを {newOwner.displayName} (ID {newOwner.playerId}) に変更 (OnOwnershipTransferred 発火)", _selected);
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawSyncedVariables()
        {
            EditorGUILayout.LabelField("同期変数 (UdonSynced)", EditorStyles.boldLabel);

            IUdonSyncMetadataTable table = _selected.SyncMetadataTable;
            IUdonSyncMetadata[] metadata = table?.GetAllSyncMetadata()?.ToArray() ?? Array.Empty<IUdonSyncMetadata>();
            if (metadata.Length == 0)
            {
                EditorGUILayout.LabelField("同期変数はありません。", EditorStyles.miniLabel);
                return;
            }

            foreach (IUdonSyncMetadata sync in metadata)
            {
                string symbol = sync.Name;
                Type type = _selected.GetProgramVariableType(symbol);
                object value = _selected.GetProgramVariable(symbol);

                if (_editingSymbol == symbol)
                {
                    DrawVariableEditor(symbol, type);
                    continue;
                }

                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField($"{symbol} ({type?.Name})", GUILayout.Width(220));
                EditorGUILayout.LabelField(UdonNetworkDebugLog.FormatValue(value));
                if (GUILayout.Button("編集", GUILayout.Width(50)))
                {
                    _editingSymbol = symbol;
                    _editingValue = value;
                }
                EditorGUILayout.EndHorizontal();
            }
        }

        private void DrawVariableEditor(string symbol, Type type)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.LabelField($"{symbol} ({type?.Name}) を編集中", EditorStyles.boldLabel);

            bool supported = TryDrawValueField(type, _editingValue, out object newValue);
            if (supported)
            {
                _editingValue = newValue;
            }
            else
            {
                EditorGUILayout.LabelField("この型の編集は未対応です。", EditorStyles.miniLabel);
            }

            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(!supported))
            {
                if (GUILayout.Button(new GUIContent("値を書き込み", "SetProgramVariable のみ。オーナー側での変更に相当します。")))
                {
                    _selected.SetProgramVariable(symbol, _editingValue);
                    UdonNetworkDebugLog.Add(UdonNetworkDebugLog.CategorySerialization,
                        $"{_selected.name}: {symbol} = {UdonNetworkDebugLog.FormatValue(_editingValue)} を書き込み", _selected);
                    _editingSymbol = null;
                }

                if (GUILayout.Button(new GUIContent("受信をシミュレート",
                        "値を書き込んだ上で OnDeserialization を発火します。他クライアントからの同期受信に相当します。")))
                {
                    _selected.SetProgramVariable(symbol, _editingValue);
                    _selected.OnDeserialization(new DeserializationResult(Time.timeSinceLevelLoad, Time.timeSinceLevelLoad, false));
                    UdonNetworkDebugLog.Add(UdonNetworkDebugLog.CategorySerialization,
                        $"{_selected.name}: {symbol} = {UdonNetworkDebugLog.FormatValue(_editingValue)} を受信シミュレート (OnDeserialization 発火)", _selected);
                    _editingSymbol = null;
                }
            }
            if (GUILayout.Button("キャンセル", GUILayout.Width(80)))
            {
                _editingSymbol = null;
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private static bool TryDrawValueField(Type type, object value, out object newValue)
        {
            newValue = value;
            if (type == null)
            {
                return false;
            }

            try
            {
                if (type == typeof(bool))
                {
                    newValue = EditorGUILayout.Toggle(value is bool b && b);
                }
                else if (type == typeof(int) || type == typeof(short) || type == typeof(ushort) ||
                         type == typeof(byte) || type == typeof(sbyte))
                {
                    int edited = EditorGUILayout.IntField(Convert.ToInt32(value ?? 0));
                    newValue = Convert.ChangeType(edited, type);
                }
                else if (type == typeof(long) || type == typeof(uint) || type == typeof(ulong))
                {
                    long edited = EditorGUILayout.LongField(Convert.ToInt64(value ?? 0L));
                    newValue = Convert.ChangeType(edited, type);
                }
                else if (type == typeof(float))
                {
                    newValue = EditorGUILayout.FloatField(Convert.ToSingle(value ?? 0f));
                }
                else if (type == typeof(double))
                {
                    newValue = EditorGUILayout.DoubleField(Convert.ToDouble(value ?? 0d));
                }
                else if (type == typeof(string))
                {
                    newValue = EditorGUILayout.TextField(value as string ?? "");
                }
                else if (type == typeof(char))
                {
                    string text = EditorGUILayout.TextField(value is char c ? c.ToString() : "");
                    newValue = text.Length > 0 ? text[0] : default(char);
                }
                else if (type == typeof(Vector2))
                {
                    newValue = EditorGUILayout.Vector2Field(GUIContent.none, value is Vector2 v2 ? v2 : Vector2.zero);
                }
                else if (type == typeof(Vector3))
                {
                    newValue = EditorGUILayout.Vector3Field(GUIContent.none, value is Vector3 v3 ? v3 : Vector3.zero);
                }
                else if (type == typeof(Vector4))
                {
                    newValue = EditorGUILayout.Vector4Field(GUIContent.none, value is Vector4 v4 ? v4 : Vector4.zero);
                }
                else if (type == typeof(Quaternion))
                {
                    Quaternion q = value is Quaternion quat ? quat : Quaternion.identity;
                    Vector3 euler = EditorGUILayout.Vector3Field("Euler", q.eulerAngles);
                    newValue = Quaternion.Euler(euler);
                }
                else if (type == typeof(Color))
                {
                    newValue = EditorGUILayout.ColorField(value is Color col ? col : Color.white);
                }
                else if (type == typeof(Color32))
                {
                    Color32 c32 = value is Color32 col32 ? col32 : new Color32(255, 255, 255, 255);
                    newValue = (Color32)EditorGUILayout.ColorField((Color)c32);
                }
                else if (type == typeof(VRCUrl))
                {
                    string urlText = EditorGUILayout.TextField(value is VRCUrl url ? url.Get() : "");
                    newValue = new VRCUrl(urlText);
                }
                else
                {
                    return false;
                }
            }
            catch (Exception)
            {
                // 値の型変換に失敗した場合は編集不可として扱う
                return false;
            }

            return true;
        }

        private void DrawSerializationControls()
        {
            EditorGUILayout.LabelField("同期 (シリアライズ)", EditorStyles.boldLabel);

            bool syncDisabled = _selected.SyncMethod == Networking.SyncType.None;
            if (syncDisabled)
            {
                EditorGUILayout.LabelField("SyncMethod が None のため同期操作はできません。", EditorStyles.miniLabel);
            }

            using (new EditorGUI.DisabledScope(syncDisabled))
            {
                EditorGUILayout.BeginHorizontal();

                if (GUILayout.Button(new GUIContent("RequestSerialization",
                        "UdonBehaviour.RequestSerialization() を呼びます。ClientSim ではフック通知のみで OnPreSerialization は発火しません。")))
                {
                    _selected.RequestSerialization();
                }

                if (GUILayout.Button(new GUIContent("同期ラウンドトリップ",
                        "OnPreSerialization → OnPostSerialization → OnDeserialization を順に発火し、送信側→受信側のイベント順序を1クライアント内で再現します。")))
                {
                    RunSyncRoundTrip(_selected);
                }

                if (GUILayout.Button(new GUIContent("OnDeserialization 発火",
                        "OnDeserialization のみを発火します。変数を手動で書き換えた後の受信処理テストに使えます。")))
                {
                    _selected.OnDeserialization(new DeserializationResult(Time.timeSinceLevelLoad, Time.timeSinceLevelLoad, false));
                    UdonNetworkDebugLog.Add(UdonNetworkDebugLog.CategorySerialization,
                        $"{_selected.name}: OnDeserialization を発火", _selected);
                }

                EditorGUILayout.EndHorizontal();
            }
        }

        private void RunSyncRoundTrip(UdonBehaviour behaviour)
        {
            try
            {
                behaviour.OnPreSerialization();

                int syncedVariableCount = behaviour.SyncMetadataTable?.GetAllSyncMetadata()?.Count() ?? 0;
                behaviour.OnPostSerialization(new SerializationResult(true, syncedVariableCount * 4));

                behaviour.OnDeserialization(new DeserializationResult(Time.timeSinceLevelLoad, Time.timeSinceLevelLoad, false));

                UdonNetworkDebugLog.Add(UdonNetworkDebugLog.CategorySerialization,
                    $"{behaviour.name}: 同期ラウンドトリップ実行 (OnPreSerialization → OnPostSerialization → OnDeserialization)", behaviour);
            }
            catch (Exception e)
            {
                Debug.LogException(e);
            }
        }

        private void DrawEventControls()
        {
            EditorGUILayout.LabelField("カスタムイベント送信", EditorStyles.boldLabel);

            string[] entryPoints = _selected.GetPrograms()
                .Where(name => !name.StartsWith("_", StringComparison.Ordinal))
                .OrderBy(name => name, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            if (entryPoints.Length > 0)
            {
                _eventIndex = Mathf.Clamp(_eventIndex, 0, entryPoints.Length - 1);
                _eventIndex = EditorGUILayout.Popup("イベント", _eventIndex, entryPoints);
            }
            else
            {
                EditorGUILayout.LabelField("公開イベントが見つかりません。下の手動入力を使ってください。", EditorStyles.miniLabel);
            }

            _eventNameOverride = EditorGUILayout.TextField("手動入力 (任意)", _eventNameOverride);
            _eventTarget = (NetworkEventTarget)EditorGUILayout.EnumPopup("ターゲット", _eventTarget);

            string eventName = !string.IsNullOrWhiteSpace(_eventNameOverride)
                ? _eventNameOverride.Trim()
                : (entryPoints.Length > 0 ? entryPoints[_eventIndex] : "");

            // [NetworkCallable] イベントならメタデータからパラメータ入力フィールドを生成する
            NetworkCallingEntrypointMetadata metadata = GetEventMetadata(eventName);
            bool hasParameters = metadata?.Parameters != null && metadata.Parameters.Length > 0;
            bool parametersSupported = true;
            if (hasParameters)
            {
                DrawEventParameters(metadata, out parametersSupported);
            }
            else
            {
                _paramBufferEventName = null;
            }

            bool syncNone = _selected.SyncMethod == Networking.SyncType.None;
            if (syncNone)
            {
                EditorGUILayout.LabelField("SyncMethod が None のためネットワークイベントは送信できません (ローカルのみ可)。", EditorStyles.miniLabel);
            }

            using (new EditorGUI.DisabledScope(string.IsNullOrEmpty(eventName)))
            {
                EditorGUILayout.BeginHorizontal();

                using (new EditorGUI.DisabledScope(syncNone || !parametersSupported))
                {
                    if (GUILayout.Button($"SendCustomNetworkEvent [{_eventTarget}]"))
                    {
                        object[] parameters = hasParameters ? _eventParamValues : Array.Empty<object>();
                        SendNetworkEventWithParameters(_selected, _eventTarget, eventName, parameters);
                    }
                }

                using (new EditorGUI.DisabledScope(hasParameters))
                {
                    if (GUILayout.Button(new GUIContent("SendCustomEvent (ローカル)",
                            hasParameters ? "パラメータ付きイベントはターゲット Self のネットワーク送信を使ってください。" : ""),
                        GUILayout.Width(180)))
                    {
                        _selected.SendCustomEvent(eventName);
                        UdonNetworkDebugLog.Add(UdonNetworkDebugLog.CategoryNetworkEvent,
                            $"{_selected.name}: SendCustomEvent \"{eventName}\" (ローカル)", _selected);
                    }
                }

                EditorGUILayout.EndHorizontal();
            }

            if (hasParameters && !parametersSupported)
            {
                EditorGUILayout.LabelField("未対応の型 (配列など) のパラメータがあるため、このイベントは UI から送信できません。", EditorStyles.miniLabel);
            }
        }

        private NetworkCallingEntrypointMetadata GetEventMetadata(string eventName)
        {
            if (string.IsNullOrEmpty(eventName))
            {
                return null;
            }

            try
            {
                // legacy イベント ([NetworkCallable] なし) では null が返る
                return _selected.GetNetworkCallingMetadata(eventName);
            }
            catch (Exception)
            {
                return null;
            }
        }

        private void DrawEventParameters(NetworkCallingEntrypointMetadata metadata, out bool parametersSupported)
        {
            parametersSupported = true;

            NetworkCallingParameterMetadata[] parameters = metadata.Parameters;
            if (_paramBufferEventName != metadata.Name ||
                _eventParamValues == null || _eventParamValues.Length != parameters.Length)
            {
                _paramBufferEventName = metadata.Name;
                _eventParamTypes = parameters
                    .Select(p => VRCUdonSyncTypeConverter.UdonTypeToType(p.Type))
                    .ToArray();
                _eventParamValues = _eventParamTypes.Select(CreateDefaultValue).ToArray();
            }

            EditorGUILayout.LabelField($"パラメータ ({parameters.Length})", EditorStyles.miniBoldLabel);
            for (int i = 0; i < parameters.Length; i++)
            {
                Type type = _eventParamTypes[i];

                EditorGUILayout.BeginHorizontal();
                EditorGUILayout.LabelField($"{PrettifyParameterName(parameters[i].Name)} ({type?.Name ?? parameters[i].Type.ToString()})", GUILayout.Width(200));
                if (TryDrawValueField(type, _eventParamValues[i], out object newValue))
                {
                    _eventParamValues[i] = newValue;
                }
                else
                {
                    EditorGUILayout.LabelField("未対応の型", EditorStyles.miniLabel);
                    parametersSupported = false;
                }
                EditorGUILayout.EndHorizontal();
            }
        }

        private static string PrettifyParameterName(string name)
        {
            // UdonSharp はパラメータ名を "__0_count__param" の形にマングルするため表示用に元の名前へ戻す
            var match = System.Text.RegularExpressions.Regex.Match(name, @"^__\d+_(.+?)(__param)?$");
            return match.Success ? match.Groups[1].Value : name;
        }

        private static object CreateDefaultValue(Type type)
        {
            if (type == null)
            {
                return null;
            }
            if (type == typeof(string))
            {
                return "";
            }
            if (type == typeof(VRCUrl))
            {
                return new VRCUrl("");
            }
            return type.IsValueType ? Activator.CreateInstance(type) : null;
        }

        private static void SendNetworkEventWithParameters(
            UdonBehaviour behaviour, NetworkEventTarget target, string eventName, object[] p)
        {
            switch (p.Length)
            {
                case 0:
                    behaviour.SendCustomNetworkEvent(target, eventName);
                    break;
                case 1:
                    behaviour.SendCustomNetworkEvent(target, eventName, p[0]);
                    break;
                case 2:
                    behaviour.SendCustomNetworkEvent(target, eventName, p[0], p[1]);
                    break;
                case 3:
                    behaviour.SendCustomNetworkEvent(target, eventName, p[0], p[1], p[2]);
                    break;
                case 4:
                    behaviour.SendCustomNetworkEvent(target, eventName, p[0], p[1], p[2], p[3]);
                    break;
                case 5:
                    behaviour.SendCustomNetworkEvent(target, eventName, p[0], p[1], p[2], p[3], p[4]);
                    break;
                case 6:
                    behaviour.SendCustomNetworkEvent(target, eventName, p[0], p[1], p[2], p[3], p[4], p[5]);
                    break;
                case 7:
                    behaviour.SendCustomNetworkEvent(target, eventName, p[0], p[1], p[2], p[3], p[4], p[5], p[6]);
                    break;
                case 8:
                    behaviour.SendCustomNetworkEvent(target, eventName, p[0], p[1], p[2], p[3], p[4], p[5], p[6], p[7]);
                    break;
                default:
                    Debug.LogError($"[UdonNetDebug] パラメータ数 {p.Length} はサポート外です (最大8)。");
                    break;
            }
        }

        // ---------------------------------------------------------------- log

        private static Color GetCategoryColor(string category)
        {
            switch (category)
            {
                case UdonNetworkDebugLog.CategoryNetworkEvent: return new Color(0.4f, 0.8f, 1f);
                case UdonNetworkDebugLog.CategorySerialization: return new Color(1f, 0.85f, 0.4f);
                case UdonNetworkDebugLog.CategoryPlayer: return new Color(0.5f, 1f, 0.5f);
                case UdonNetworkDebugLog.CategoryOwnership: return new Color(1f, 0.6f, 0.3f);
                default: return Color.white;
            }
        }

        private void DrawLogSection()
        {
            IReadOnlyList<UdonNetworkLogEntry> entries = UdonNetworkDebugLog.Entries;

            _logFoldout = EditorGUILayout.BeginFoldoutHeaderGroup(_logFoldout, $"ネットワークログ ({entries.Count})");
            if (_logFoldout)
            {
                EditorGUILayout.BeginHorizontal();
                UdonNetworkDebugLog.EchoToConsole = EditorGUILayout.ToggleLeft("Console にも出力", UdonNetworkDebugLog.EchoToConsole, GUILayout.Width(150));
                GUILayout.FlexibleSpace();
                if (GUILayout.Button("クリア", GUILayout.Width(60)))
                {
                    UdonNetworkDebugLog.Clear();
                }
                EditorGUILayout.EndHorizontal();

                // 新しいエントリが追加されたら末尾へ自動スクロール
                if (entries.Count != _lastLogCount)
                {
                    _lastLogCount = entries.Count;
                    _logScroll.y = float.MaxValue;
                }

                _logScroll = EditorGUILayout.BeginScrollView(_logScroll, GUILayout.MinHeight(120), GUILayout.MaxHeight(240));
                foreach (UdonNetworkLogEntry entry in entries)
                {
                    EditorGUILayout.BeginHorizontal();

                    Color previous = GUI.contentColor;
                    GUI.contentColor = GetCategoryColor(entry.Category);
                    GUILayout.Label($"[{entry.Time,8:F2}s] [{entry.Category}]", EditorStyles.miniLabel, GUILayout.Width(140));
                    GUI.contentColor = previous;

                    GUILayout.Label(entry.Message, EditorStyles.miniLabel);
                    GUILayout.FlexibleSpace();

                    if (entry.Context != null && GUILayout.Button("→", EditorStyles.miniButton, GUILayout.Width(24)))
                    {
                        EditorGUIUtility.PingObject(entry.Context);
                    }

                    EditorGUILayout.EndHorizontal();
                }
                EditorGUILayout.EndScrollView();
            }
            EditorGUILayout.EndFoldoutHeaderGroup();
        }
    }
}
