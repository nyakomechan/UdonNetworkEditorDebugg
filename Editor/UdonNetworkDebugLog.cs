using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using UnityEditor;
using UnityEngine;
using VRC.SDKBase;
using VRC.SDK3.UdonNetworkCalling;
using VRC.Udon;
using VRC.Udon.Common.Interfaces;

namespace UdonNetworkDebugger
{
    /// <summary>ネットワークデバッグログの1エントリ。</summary>
    public struct UdonNetworkLogEntry
    {
        public float Time;
        public string Category;
        public string Message;
        public UnityEngine.Object Context;
    }

    /// <summary>
    /// Play Mode 中の SendCustomNetworkEvent / RequestSerialization / プレイヤー参加・退出を記録する。
    /// ClientSim が使用する SDK の公開フックに追加購読するだけなので、実行結果には影響しない。
    /// ウィンドウを閉じていても記録は継続する。
    /// </summary>
    [InitializeOnLoad]
    public static class UdonNetworkDebugLog
    {
        public const string CategoryNetworkEvent = "NetEvent";
        public const string CategorySerialization = "Sync";
        public const string CategoryPlayer = "Player";
        public const string CategoryOwnership = "Owner";
        public const string CategoryInfo = "Info";

        private const int MaxEntries = 1000;
        private const int TrimTo = 800;
        private const double PlayerPollIntervalSeconds = 0.1;
        private const string EchoToConsolePrefKey = "UdonNetworkDebugger.EchoToConsole";

        private static readonly List<UdonNetworkLogEntry> _entries = new List<UdonNetworkLogEntry>();
        private static readonly Dictionary<int, string> _knownPlayers = new Dictionary<int, string>();
        private static bool _hooked;
        private static double _nextPlayerPollTime;

        // NetworkCalling.SendCustomNetworkEventProxy は internal (ClientSim にのみ公開) のため
        // リフレクションでハンドラを追加購読する
        private static readonly PropertyInfo _sendProxyProperty = typeof(NetworkCalling).GetProperty(
            "SendCustomNetworkEventProxy",
            BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
        private static Delegate _sendProxyHandler;

        /// <summary>エントリ追加・クリア時に発火する。ウィンドウの再描画用。</summary>
        public static event Action Changed;

        public static IReadOnlyList<UdonNetworkLogEntry> Entries => _entries;

        public static bool EchoToConsole
        {
            get => EditorPrefs.GetBool(EchoToConsolePrefKey, false);
            set => EditorPrefs.SetBool(EchoToConsolePrefKey, value);
        }

        static UdonNetworkDebugLog()
        {
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
        }

        public static void Clear()
        {
            _entries.Clear();
            Changed?.Invoke();
        }

        public static void Add(string category, string message, UnityEngine.Object context = null)
        {
            _entries.Add(new UdonNetworkLogEntry
            {
                Time = Application.isPlaying ? Time.time : 0f,
                Category = category,
                Message = message,
                Context = context,
            });

            if (_entries.Count > MaxEntries)
            {
                _entries.RemoveRange(0, _entries.Count - TrimTo);
            }

            if (EchoToConsole)
            {
                Debug.Log($"[UdonNetDebug][{category}] {message}", context);
            }

            Changed?.Invoke();
        }

        public static string FormatValue(object value)
        {
            if (value == null)
            {
                return "null";
            }

            if (value is VRCUrl url)
            {
                return $"\"{url.Get()}\"";
            }

            if (value is string str)
            {
                return $"\"{str}\"";
            }

            if (value is Array array)
            {
                const int maxElements = 8;
                IEnumerable<string> elements = array.Cast<object>().Take(maxElements).Select(FormatValue);
                string suffix = array.Length > maxElements ? ", ..." : "";
                return $"{value.GetType().GetElementType()?.Name}[{array.Length}] {{ {string.Join(", ", elements)}{suffix} }}";
            }

            return value.ToString();
        }

        private static void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.EnteredPlayMode)
            {
                Hook();
            }
            else if (state == PlayModeStateChange.ExitingPlayMode)
            {
                Unhook();
            }
        }

        private static void Hook()
        {
            if (_hooked)
            {
                return;
            }
            _hooked = true;

            HookSendProxy();
            UdonBehaviour.RequestSerializationHook += OnRequestSerialization;
            EditorApplication.update += PollPlayers;

            _knownPlayers.Clear();
            _nextPlayerPollTime = 0;
            Add(CategoryInfo, "デバッグフックを開始しました。");
        }

        private static void Unhook()
        {
            if (!_hooked)
            {
                return;
            }
            _hooked = false;

            UnhookSendProxy();
            UdonBehaviour.RequestSerializationHook -= OnRequestSerialization;
            EditorApplication.update -= PollPlayers;

            _knownPlayers.Clear();
            Add(CategoryInfo, "デバッグフックを停止しました。");
        }

        private static void HookSendProxy()
        {
            if (_sendProxyProperty == null)
            {
                Add(CategoryInfo, "SendCustomNetworkEventProxy が見つからないため、ネットワークイベントのログは無効です (SDK の変更?)。");
                return;
            }

            try
            {
                MethodInfo handlerMethod = typeof(UdonNetworkDebugLog).GetMethod(
                    nameof(OnSendCustomNetworkEvent),
                    BindingFlags.Static | BindingFlags.NonPublic);
                _sendProxyHandler = Delegate.CreateDelegate(_sendProxyProperty.PropertyType, handlerMethod);

                Delegate current = (Delegate)_sendProxyProperty.GetValue(null);
                _sendProxyProperty.SetValue(null, Delegate.Combine(current, _sendProxyHandler));
            }
            catch (Exception e)
            {
                _sendProxyHandler = null;
                Debug.LogWarning($"[UdonNetDebug] SendCustomNetworkEventProxy のフックに失敗しました: {e.Message}");
            }
        }

        private static void UnhookSendProxy()
        {
            if (_sendProxyProperty == null || _sendProxyHandler == null)
            {
                return;
            }

            Delegate current = (Delegate)_sendProxyProperty.GetValue(null);
            _sendProxyProperty.SetValue(null, Delegate.Remove(current, _sendProxyHandler));
            _sendProxyHandler = null;
        }

        private static void OnSendCustomNetworkEvent(
            IUdonEventReceiver receiver,
            NetworkEventTarget target,
            string eventName,
            Memory<object> parameters)
        {
            UdonBehaviour behaviour = receiver as UdonBehaviour;
            string source = behaviour != null ? behaviour.name : "(unknown)";
            string args = parameters.Length == 0
                ? ""
                : $" ({string.Join(", ", parameters.ToArray().Select(FormatValue))})";
            Add(CategoryNetworkEvent, $"{source}: SendCustomNetworkEvent[{target}] \"{eventName}\"{args}", behaviour);
        }

        private static void OnRequestSerialization(UdonBehaviour behaviour)
        {
            if (behaviour == null)
            {
                return;
            }
            Add(CategorySerialization, $"{behaviour.name}: RequestSerialization (SyncMethod: {behaviour.SyncMethod})", behaviour);
        }

        private static void PollPlayers()
        {
            if (!Application.isPlaying || EditorApplication.timeSinceStartup < _nextPlayerPollTime)
            {
                return;
            }
            _nextPlayerPollTime = EditorApplication.timeSinceStartup + PlayerPollIntervalSeconds;

            List<VRCPlayerApi> players = VRCPlayerApi.AllPlayers;
            if (players == null)
            {
                return;
            }

            foreach (VRCPlayerApi player in players)
            {
                if (player != null && !_knownPlayers.ContainsKey(player.playerId))
                {
                    _knownPlayers.Add(player.playerId, player.displayName);
                    Add(CategoryPlayer, $"参加: {player.displayName} (ID {player.playerId}{(player.isLocal ? ", Local" : "")})");
                }
            }

            if (_knownPlayers.Count != players.Count)
            {
                List<int> leftIds = _knownPlayers.Keys
                    .Where(id => players.All(p => p == null || p.playerId != id))
                    .ToList();
                foreach (int id in leftIds)
                {
                    Add(CategoryPlayer, $"退出: {_knownPlayers[id]} (ID {id})");
                    _knownPlayers.Remove(id);
                }
            }
        }
    }
}
