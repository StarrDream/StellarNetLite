#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using StellarNet.Lite.Client.Core;
using StellarNet.Lite.Runtime;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Server.Infrastructure;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Transports.InMemory;
using UnityEditor;
using UnityEngine;

namespace StellarNet.Lite.Editor.MultiPlay
{
    /// <summary>
    /// Unity Editor 同进程多端联调运行时（1 Server + N Clients）。
    /// 依托 InMemoryNetworkSwitch 零端口冲突运行，支持动态弱网参数与单端断线重连测试。
    /// 既可由 EditorWindow 驱动，也可由后续 MCP 工具直接调用做自动化功能验证。
    /// </summary>
    public sealed class EditorMultiPlaySession : IDisposable
    {
        private readonly List<StellarNetClientContext> _clients = new List<StellarNetClientContext>();
        private InMemoryNetworkSwitch _networkSwitch;
        private StellarNetServerContext _server;

        public bool IsRunning => _server != null && _server.IsRunning;
        public StellarNetServerContext Server => _server;
        public IReadOnlyList<StellarNetClientContext> Clients => _clients;
        public InMemoryNetworkProfile NetworkProfile => _networkSwitch?.Profile;

        public void Start(int clientCount, int tickRate = 60, int oneWayLatencyMs = 0, int jitterMs = 0, float packetLossRate = 0f)
        {
            Stop();

            clientCount = Mathf.Clamp(clientCount, 1, 32);
            _networkSwitch = new InMemoryNetworkSwitch();
            _networkSwitch.Profile.OneWayLatencyMs = Mathf.Max(0, oneWayLatencyMs);
            _networkSwitch.Profile.JitterMs = Mathf.Max(0, jitterMs);
            _networkSwitch.Profile.PacketLossRate = Mathf.Clamp01(packetLossRate);

            var config = new NetConfig
            {
                TickRate = Mathf.Clamp(tickRate, 10, 120),
                MaxConnections = Mathf.Max(64, clientCount * 2)
            };

            InMemoryServerTransport serverTransport = _networkSwitch.CreateServerTransport();
            _server = new StellarNetServerContext(
                serverTransport,
                config,
                registerServerAction: GeneratedRuntimeAccess.RegisterServer,
                bindComponentAction: GeneratedRuntimeAccess.BindServerComponent,
                unauthenticatedMsgIds: GeneratedRuntimeAccess.GetUnauthenticatedGlobalC2SMsgIds(),
                name: "EditorMultiPlayServer");

            _server.Start();

            for (int i = 0; i < clientCount; i++)
            {
                AddClient($"Client_{i + 1}");
            }

            NetLogger.LogInfo("EditorMultiPlay", $"同进程多端联调已启动: 1 Server + {_clients.Count} Clients, TickRate:{config.TickRate}");
        }

        public StellarNetClientContext AddClient(string clientId = null)
        {
            if (_networkSwitch == null || _server == null)
            {
                return null;
            }

            string id = string.IsNullOrEmpty(clientId) ? $"Client_{_clients.Count + 1}" : clientId;
            InMemoryClientTransport clientTransport = _networkSwitch.CreateClientTransport();
            var client = new StellarNetClientContext(
                clientTransport,
                registerClientAction: GeneratedRuntimeAccess.RegisterClient,
                bindComponentAction: GeneratedRuntimeAccess.BindClientComponent,
                clientId: id);

            _clients.Add(client);
            client.Start();
            return client;
        }

        public void Stop()
        {
            for (int i = 0; i < _clients.Count; i++)
            {
                _clients[i]?.Dispose();
            }
            _clients.Clear();

            _server?.Dispose();
            _server = null;

            _networkSwitch?.Dispose();
            _networkSwitch = null;
        }

        public void Dispose()
        {
            Stop();
        }
    }

    /// <summary>
    /// 多端联调快速验证窗口（Phase 5 将整合进统一 UI Toolkit Control Center）。
    /// </summary>
    public sealed class EditorMultiPlayWindow : EditorWindow
    {
        private readonly EditorMultiPlaySession _session = new EditorMultiPlaySession();
        private int _clientCount = 3;
        private int _tickRate = 60;
        private int _latencyMs = 15;
        private int _jitterMs = 5;
        private float _lossRate = 0f;
        private Vector2 _scroll;

        [MenuItem("StellarNetLite/Multi-Play 多端联调", false, 6)]
        public static void Open()
        {
            var win = GetWindow<EditorMultiPlayWindow>("StellarNet Multi-Play");
            win.minSize = new Vector2(560f, 420f);
            win.Show();
        }

        private void OnEnable()
        {
            EditorApplication.update += OnEditorUpdate;
        }

        private void OnDisable()
        {
            EditorApplication.update -= OnEditorUpdate;
        }

        private void OnDestroy()
        {
            _session.Dispose();
        }

        private void OnEditorUpdate()
        {
            if (_session.IsRunning)
            {
                Repaint();
            }
        }

        private void OnGUI()
        {
            EditorGUILayout.LabelField("StellarNet 2.0 同进程多端联调 (InMemory)", EditorStyles.boldLabel);
            EditorGUILayout.HelpBox("在当前 Unity Editor 内零端口占用同时运行 1 个服务端 + N 个独立客户端实例，支持实时弱网模拟与单端重连测试。", MessageType.Info);

            EditorGUI.BeginDisabledGroup(_session.IsRunning);
            _clientCount = EditorGUILayout.IntSlider("初始客户端数量", _clientCount, 1, 16);
            _tickRate = EditorGUILayout.IntSlider("服务端 TickRate", _tickRate, 15, 120);
            EditorGUI.EndDisabledGroup();

            _latencyMs = EditorGUILayout.IntSlider("单向延迟 (ms)", _latencyMs, 0, 300);
            _jitterMs = EditorGUILayout.IntSlider("延迟抖动 (ms)", _jitterMs, 0, 100);
            _lossRate = EditorGUILayout.Slider("模拟丢包率", _lossRate, 0f, 0.5f);

            if (_session.NetworkProfile != null)
            {
                _session.NetworkProfile.OneWayLatencyMs = _latencyMs;
                _session.NetworkProfile.JitterMs = _jitterMs;
                _session.NetworkProfile.PacketLossRate = _lossRate;
            }

            EditorGUILayout.Space(6);
            EditorGUILayout.BeginHorizontal();
            if (!_session.IsRunning)
            {
                if (GUILayout.Button("启动 1 Server + N Clients", GUILayout.Height(30)))
                {
                    _session.Start(_clientCount, _tickRate, _latencyMs, _jitterMs, _lossRate);
                }
            }
            else
            {
                if (GUILayout.Button("动态追加 1 个客户端", GUILayout.Height(30)))
                {
                    _session.AddClient();
                }
                if (GUILayout.Button("停止全部实例", GUILayout.Height(30)))
                {
                    _session.Stop();
                }
            }
            EditorGUILayout.EndHorizontal();

            if (!_session.IsRunning) return;

            EditorGUILayout.Space(8);
            int serverSessions = _session.Server?.App?.Sessions.Count ?? 0;
            int serverRooms = _session.Server?.App?.Rooms.Count ?? 0;
            EditorGUILayout.LabelField($"服务端状态: Running | Sessions: {serverSessions} | Rooms: {serverRooms}", EditorStyles.helpBox);

            _scroll = EditorGUILayout.BeginScrollView(_scroll);
            for (int i = 0; i < _session.Clients.Count; i++)
            {
                StellarNetClientContext client = _session.Clients[i];
                EditorGUILayout.BeginHorizontal("box");
                string roomId = client.App?.CurrentRoom?.RoomId ?? "-";
                string state = client.App?.State.ToString() ?? "Stopped";
                EditorGUILayout.LabelField($"{client.ClientId} | Connected:{client.IsConnected} | State:{state} | Room:{roomId}");
                if (client.IsConnected)
                {
                    if (GUILayout.Button("模拟断线", GUILayout.Width(80)))
                    {
                        client.Stop();
                    }
                }
                else
                {
                    if (GUILayout.Button("重连", GUILayout.Width(80)))
                    {
                        client.Start();
                    }
                }
                EditorGUILayout.EndHorizontal();
            }
            EditorGUILayout.EndScrollView();
        }
    }
}
#endif
