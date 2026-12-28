using System;
using System.Collections.Generic;
using System.Text;
using Newtonsoft.Json;
using StellarNet.Lite.Lockstep.Client;
using StellarNet.Lite.Lockstep.Server;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Lockstep.Shared.Math;
using StellarNet.Lite.Lockstep.Shared.Physics;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace StellarNet.Lite.Samples.LockstepDemo
{
    /// <summary>
    /// 完整可构建、支持多客户端 KCP/TCP 真实联机的 3D 人形定点数帧同步竞技场案例。
    /// - 复用真实 3D 人形角色与动画状态机 (HumanF / Worker + Idle / Walk / Wave / Dance)
    /// - 零 TMP 依赖（100% Unity 内置 Text / InputField），右上角支持一键中英文切换
    /// - 支持统一启动面板与命令行参数：--mode host|client|server|solo --transport kcp|tcp --ip 127.0.0.1 --port 7780 --name Player
    /// - 支持晚加入客户端自动全量历史帧追帧（Catch-Up）与全端实时 StateHash 一致性校验
    /// </summary>
    public sealed class LockstepSampleBehaviour : MonoBehaviour
    {
        private const int MsgJoinReq = 9601;
        private const int MsgWelcome = 9602;
        private const int MsgInput = 9603;
        private const int MsgFrame = 9604;
        private const int MsgHashReport = 9605;
        private const int MsgSyncStatus = 9606;

        private const int LogicTickRate = 20;
        private const float FixedStepSec = 1f / LogicTickRate;

        [Header("3D 角色与动画素材 (由场景自动绑定)")]
        [SerializeField] private GameObject humanModelPrefab;
        [SerializeField] private GameObject workerModelPrefab;
        [SerializeField] private RuntimeAnimatorController socialAnimatorController;

        private enum RunMode
        {
            None,
            Host,
            Client,
            Server,
            Solo
        }

        [Serializable]
        private sealed class PlayerMeta
        {
            public int PlayerId;
            public string Nickname;
            public int ModelIndex; // 0 = HumanF, 1 = Worker
        }

        [Serializable]
        private sealed class JoinReqDto
        {
            public string Nickname;
            public int ModelIndex;
        }

        [Serializable]
        private sealed class FramePacketDto
        {
            public int FrameId;
            public List<InputItemDto> Inputs = new List<InputItemDto>();
            public List<PlayerMeta> JoinedPlayers = new List<PlayerMeta>();
        }

        [Serializable]
        private sealed class InputItemDto
        {
            public int PlayerId;
            public long MoveXRaw;
            public long MoveZRaw;
            public uint ActionButtons;
        }

        [Serializable]
        private sealed class WelcomeDto
        {
            public int AssignedPlayerId;
            public ulong RandomSeed;
            public int TickRate;
            public int CurrentFrameId;
            public List<FramePacketDto> HistoryFrames = new List<FramePacketDto>();
        }

        [Serializable]
        private sealed class HashReportDto
        {
            public int FrameId;
            public int PlayerId;
            public ulong StateHash;
        }

        [Serializable]
        private sealed class SyncStatusDto
        {
            public int FrameId;
            public bool Matched;
            public int OnlineCount;
            public string Detail;
        }

        private sealed class PlayerVisualState
        {
            public int PlayerId;
            public string Nickname;
            public int ModelIndex;
            public GameObject RootGo;
            public Animator Animator;
            public Text NameTag;
            public string CurrentAnim = "Idle";
            public float ActionLockUntil;
        }

        private sealed class ArenaSimulation : ILockstepSimulation
        {
            public readonly DeterministicCollisionWorld World = new DeterministicCollisionWorld
            {
                EnableWorldBounds = true,
                WorldMin = new FixVec3(Fix64.FromInt(-8), Fix64.Zero, Fix64.FromInt(-5)),
                WorldMax = new FixVec3(Fix64.FromInt(8), Fix64.Zero, Fix64.FromInt(5))
            };

            public readonly Dictionary<int, PlayerMeta> Roster = new Dictionary<int, PlayerMeta>();
            public readonly Dictionary<int, uint> LastActionButtons = new Dictionary<int, uint>();
            public readonly Dictionary<int, FixVec3> LastMoveDir = new Dictionary<int, FixVec3>();
            private readonly Fix64 _speed = Fix64.FromInt(5);

            public void EnsurePlayerSpawned(PlayerMeta meta)
            {
                if (meta == null || World.GetBody(meta.PlayerId) != null) return;
                Roster[meta.PlayerId] = meta;
                // 按确定性圆环坐标出生，保证全端比特级一致
                int idx = Math.Max(0, meta.PlayerId - 1);
                int col = (idx % 4) - 2;
                int row = (idx / 4) % 3 - 1;
                var spawnPos = new FixVec3(Fix64.FromInt(col * 3 + 1), Fix64.Zero, Fix64.FromInt(row * 2));
                World.AddBody(new LockstepBody
                {
                    EntityId = meta.PlayerId,
                    Position = spawnPos,
                    Radius = Fix64.FromMilli(650)
                });
            }

            public void ApplyJoinedPlayers(List<PlayerMeta> joined)
            {
                if (joined == null) return;
                for (int i = 0; i < joined.Count; i++)
                {
                    EnsurePlayerSpawned(joined[i]);
                }
            }

            public void StepFrame(LockstepFrameData frame, Fix64 fixedDeltaTime)
            {
                for (int i = 0; i < frame.Inputs.Count; i++)
                {
                    LockstepPlayerInput input = frame.Inputs[i];
                    LockstepBody body = World.GetBody(input.PlayerId);
                    if (body == null) continue;
                    var dir = new FixVec3(Fix64.FromRaw(input.MoveXRaw), Fix64.Zero, Fix64.FromRaw(input.MoveZRaw));
                    body.Velocity = (dir.SqrMagnitude.RawValue > 0L ? dir.Normalized : FixVec3.Zero) * _speed;
                    LastMoveDir[input.PlayerId] = dir;
                    LastActionButtons[input.PlayerId] = input.ActionMask;
                }

                World.Step(fixedDeltaTime);
            }

            public ulong ComputeStateHash() => World.ComputeStateHash();
        }

        // ==================== 运行状态 ====================
        private RunMode _mode = RunMode.None;
        private bool _isChinese = true;
        private bool _useKcp = true;
        private string _ip = "127.0.0.1";
        private int _port = 7780;
        private string _nickname = "Player";
        private int _selectedModelIndex; // 0 = HumanF, 1 = Worker

        private GameObject _transportGo;
        private INetworkTransport _transport;
        private uint _seqCounter = 1;

        // 服务端权威状态 (Host / Server)
        private LockstepFrameServer _server;
        private readonly Dictionary<int, int> _connToPlayerId = new Dictionary<int, int>();
        private readonly Dictionary<int, PlayerMeta> _serverRoster = new Dictionary<int, PlayerMeta>();
        private readonly List<PlayerMeta> _pendingJoinsForNextFrame = new List<PlayerMeta>();
        private readonly List<FramePacketDto> _serverFrameHistory = new List<FramePacketDto>();
        private int _nextPlayerId = 1;
        private float _serverTickAccum;

        // 客户端确定性仿真状态 (Host / Client / Solo)
        private ArenaSimulation _clientSim;
        private LockstepSimulationRunner _clientRunner;
        private int _localPlayerId;
        private bool _clientWelcomed;
        private bool _networkConnected;
        private float _inputSendAccum;
        private uint _pendingActionButton;

        // Solo 双端对比额外状态
        private ArenaSimulation _soloSimB;
        private LockstepSimulationRunner _soloRunnerB;
        private bool _soloAutoPilot = true;
        private float _soloTickAccum;

        // 同步校验状态
        private bool _desyncDetected;
        private string _syncDetail = string.Empty;
        private int _onlineCount;

        // 3D 舞台与视觉实例
        private GameObject _arenaRoot;
        private Camera _mainCam;
        private readonly Dictionary<int, PlayerVisualState> _visuals = new Dictionary<int, PlayerVisualState>();

        // UI 引用
        private Font _font;
        private Canvas _canvas;
        private GameObject _launcherRoot;
        private GameObject _hudRoot;
        private Transform _nameTagContainer;
        private InputField _ipInput;
        private InputField _portInput;
        private InputField _nameInput;
        private Text _hudMetricsText;
        private Text _hashBadgeText;
        private Image _hashBadgeBg;
        private Text _logText;

        private readonly List<string> _logs = new List<string>();
        private readonly List<Action> _locRefreshers = new List<Action>();

        private static readonly int AnimIdle = Animator.StringToHash("Idle");
        private static readonly int AnimWalk = Animator.StringToHash("Walk");
        private static readonly int AnimWave = Animator.StringToHash("Wave");
        private static readonly int AnimDance = Animator.StringToHash("Dance");

        private static readonly Color[] PlayerPalette =
        {
            new Color(0.22f, 0.85f, 0.48f),
            new Color(0.26f, 0.66f, 0.98f),
            new Color(0.96f, 0.60f, 0.22f),
            new Color(0.86f, 0.36f, 0.86f),
            new Color(0.96f, 0.84f, 0.24f),
            new Color(0.94f, 0.32f, 0.36f)
        };

        private string T(string zh, string en) => _isChinese ? zh : en;

        private void Awake()
        {
            Application.runInBackground = true;
            _nickname = "Hero_" + UnityEngine.Random.Range(10, 99);
        }

        private void Start()
        {
            Build3DArenaStage();
            BuildUiCanvas();
            BuildLauncherPanel();
            BuildInGameHud();
            _hudRoot.SetActive(false);

            RefreshLocalization();

            if (!TryStartFromCommandLine())
            {
                _launcherRoot.SetActive(true);
            }
        }

        private bool TryStartFromCommandLine()
        {
            string[] args = Environment.GetCommandLineArgs();
            string modeArg = null;
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--mode", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) modeArg = args[++i];
                else if (string.Equals(a, "--transport", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) _useKcp = !string.Equals(args[++i], "tcp", StringComparison.OrdinalIgnoreCase);
                else if (string.Equals(a, "--ip", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) _ip = args[++i];
                else if (string.Equals(a, "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[++i], out int p)) _port = p;
                else if (string.Equals(a, "--name", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) _nickname = args[++i];
            }

            if (string.IsNullOrEmpty(modeArg)) return false;
            if (string.Equals(modeArg, "host", StringComparison.OrdinalIgnoreCase)) { StartRunMode(RunMode.Host); return true; }
            if (string.Equals(modeArg, "client", StringComparison.OrdinalIgnoreCase)) { StartRunMode(RunMode.Client); return true; }
            if (string.Equals(modeArg, "server", StringComparison.OrdinalIgnoreCase)) { StartRunMode(RunMode.Server); return true; }
            if (string.Equals(modeArg, "solo", StringComparison.OrdinalIgnoreCase)) { StartRunMode(RunMode.Solo); return true; }
            return false;
        }

        #region ==================== 启动与网络生命周期 ====================

        private void StartRunMode(RunMode mode)
        {
            StopCurrentSession();
            ReadLauncherInputs();

            _mode = mode;
            _desyncDetected = false;
            _syncDetail = string.Empty;
            _onlineCount = 0;
            _clientWelcomed = false;
            _networkConnected = false;
            _localPlayerId = 0;
            _pendingActionButton = 0;

            _launcherRoot.SetActive(false);
            _hudRoot.SetActive(true);

            if (mode == RunMode.Solo)
            {
                StartSoloPreview();
                return;
            }

            // 创建真实 KCP 或 TCP 传输层
            _transportGo = new GameObject(_useKcp ? "LockstepKcpTransport" : "LockstepTcpTransport");
            _transport = _useKcp
                ? (INetworkTransport)_transportGo.AddComponent<KcpTransportProvider>()
                : (INetworkTransport)_transportGo.AddComponent<TcpTransportProvider>();

            var cfg = new NetConfig { Ip = _ip, Port = (ushort)_port, TickRate = LogicTickRate };
            _transport.ApplyConfig(cfg);

            if (mode == RunMode.Host || mode == RunMode.Server)
            {
                SetupServerLogic();
                _transport.OnServerClientConnectedEvent += OnServerClientConnected;
                _transport.OnServerClientDisconnectedEvent += OnServerClientDisconnected;
                _transport.OnServerReceivePacketEvent += OnServerReceivePacket;
            }

            if (mode == RunMode.Host || mode == RunMode.Client)
            {
                SetupClientLogic();
                _transport.OnClientConnectedEvent += OnClientConnected;
                _transport.OnClientDisconnectedEvent += OnClientDisconnected;
                _transport.OnClientReceivePacketEvent += OnClientReceivePacket;
            }

            if (mode == RunMode.Host)
            {
                _transport.StartHost();
                AppendLog(T(
                    $"[主机已启动] 协议={(_useKcp ? "KCP" : "TCP")} 监听={_ip}:{_port}。可再开多个客户端窗口选「Client」连入同屏竞技！",
                    $"[Host Started] {(_useKcp ? "KCP" : "TCP")} listening on {_ip}:{_port}. Launch more Client windows to join!"));
            }
            else if (mode == RunMode.Server)
            {
                _transport.StartServer();
                AppendLog(T(
                    $"[纯服务端已启动] 协议={(_useKcp ? "KCP" : "TCP")} 监听={_ip}:{_port}，等待客户端连入...",
                    $"[Dedicated Server] {(_useKcp ? "KCP" : "TCP")} listening on {_ip}:{_port}, waiting for clients..."));
            }
            else if (mode == RunMode.Client)
            {
                _transport.StartClient();
                AppendLog(T(
                    $"[客户端连接中] 正在通过 {(_useKcp ? "KCP" : "TCP")} 连接 {_ip}:{_port} (角色名={_nickname})...",
                    $"[Connecting] Connecting via {(_useKcp ? "KCP" : "TCP")} to {_ip}:{_port} as {_nickname}..."));
            }

            RefreshLocalization();
        }

        private void SetupServerLogic()
        {
            _server = new LockstepFrameServer(randomSeed: 20260501UL, logicTickRate: LogicTickRate);
            _connToPlayerId.Clear();
            _serverRoster.Clear();
            _pendingJoinsForNextFrame.Clear();
            _serverFrameHistory.Clear();
            _nextPlayerId = 1;
            _serverTickAccum = 0f;

            _server.OnDesyncDetected += report =>
            {
                _desyncDetected = true;
                _syncDetail = $"Frame #{report.FrameId}: P{report.PlayerA}={report.HashA:X16} vs P{report.PlayerB}={report.HashB:X16}";
                AppendLog(T($"[服务端不同步告警] {_syncDetail}", $"[Server DESYNC] {_syncDetail}"));
                BroadcastToAllClients(MsgSyncStatus, new SyncStatusDto
                {
                    FrameId = report.FrameId,
                    Matched = false,
                    OnlineCount = _connToPlayerId.Count,
                    Detail = _syncDetail
                });
            };
        }

        private void SetupClientLogic()
        {
            _clientSim = new ArenaSimulation();
            _clientRunner = new LockstepSimulationRunner(_clientSim, LogicTickRate);
            _inputSendAccum = 0f;
        }

        private void StartSoloPreview()
        {
            _server = new LockstepFrameServer(randomSeed: 2026UL, logicTickRate: LogicTickRate);
            _server.RegisterPlayer(1);
            _server.RegisterPlayer(2);
            _server.OnDesyncDetected += report =>
            {
                _desyncDetected = true;
                _syncDetail = $"Frame #{report.FrameId}: P{report.PlayerA}={report.HashA:X16} vs P{report.PlayerB}={report.HashB:X16}";
                AppendLog(T($"[单机双端不同步告警] {_syncDetail}", $"[Solo DESYNC] {_syncDetail}"));
            };

            _clientSim = new ArenaSimulation();
            _soloSimB = new ArenaSimulation();

            var p1 = new PlayerMeta { PlayerId = 1, Nickname = _nickname + " (A)", ModelIndex = 0 };
            var p2 = new PlayerMeta { PlayerId = 2, Nickname = "Bot_Worker (B)", ModelIndex = 1 };
            _clientSim.EnsurePlayerSpawned(p1);
            _clientSim.EnsurePlayerSpawned(p2);
            _soloSimB.EnsurePlayerSpawned(p1);
            _soloSimB.EnsurePlayerSpawned(p2);

            _clientRunner = new LockstepSimulationRunner(_clientSim, LogicTickRate);
            _soloRunnerB = new LockstepSimulationRunner(_soloSimB, LogicTickRate);
            _localPlayerId = 1;
            _clientWelcomed = true;
            _networkConnected = true;
            _onlineCount = 2;
            _soloAutoPilot = true;
            _soloTickAccum = 0f;

            Sync3DVisuals();
            AppendLog(T(
                "[单机双端就绪] 已创建 HumanF 与 Worker 两位 3D 角色，双端独立 Fix64 求解器实时比对 StateHash。按 WASD 接管移动，1 挥手，2 交谈！",
                "[Solo Ready] Spawned HumanF & Worker 3D avatars running dual Fix64 solvers. WASD to move, 1 Wave, 2 Dance!"));
            RefreshLocalization();
        }

        private void StopCurrentSession()
        {
            if (_transport != null)
            {
                _transport.OnServerClientConnectedEvent -= OnServerClientConnected;
                _transport.OnServerClientDisconnectedEvent -= OnServerClientDisconnected;
                _transport.OnServerReceivePacketEvent -= OnServerReceivePacket;
                _transport.OnClientConnectedEvent -= OnClientConnected;
                _transport.OnClientDisconnectedEvent -= OnClientDisconnected;
                _transport.OnClientReceivePacketEvent -= OnClientReceivePacket;
                try { _transport.StopClient(); } catch { }
                try { _transport.StopServer(); } catch { }
            }

            if (_transportGo != null)
            {
                Destroy(_transportGo);
                _transportGo = null;
                _transport = null;
            }

            foreach (var kv in _visuals)
            {
                if (kv.Value.RootGo != null) Destroy(kv.Value.RootGo);
                if (kv.Value.NameTag != null) Destroy(kv.Value.NameTag.gameObject);
            }
            _visuals.Clear();

            _server = null;
            _clientSim = null;
            _clientRunner = null;
            _soloSimB = null;
            _soloRunnerB = null;
            _mode = RunMode.None;
        }

        #endregion

        #region ==================== 真实 KCP / TCP 服务端与客户端收发 ====================

        private void OnServerClientConnected(int connId)
        {
            AppendLog(T($"[服务端] 新物理连接接入: ConnId={connId}", $"[Server] Client connected: ConnId={connId}"));
        }

        private void OnServerClientDisconnected(int connId)
        {
            if (_connToPlayerId.TryGetValue(connId, out int pid))
            {
                _connToPlayerId.Remove(connId);
                _onlineCount = _connToPlayerId.Count;
                AppendLog(T($"[服务端] 玩家断开: P{pid} (ConnId={connId})", $"[Server] Player disconnected: P{pid}"));
            }
        }

        private void OnServerReceivePacket(int connId, Packet packet)
        {
            if (_server == null) return;
            string json = DecodePayload(packet);

            if (packet.MsgId == MsgJoinReq)
            {
                var req = JsonConvert.DeserializeObject<JoinReqDto>(json) ?? new JoinReqDto { Nickname = "Player" };
                int pid = _nextPlayerId++;
                _connToPlayerId[connId] = pid;
                _server.RegisterPlayer(pid);

                var meta = new PlayerMeta
                {
                    PlayerId = pid,
                    Nickname = string.IsNullOrWhiteSpace(req.Nickname) ? "Player_" + pid : req.Nickname,
                    ModelIndex = req.ModelIndex
                };
                _serverRoster[pid] = meta;
                _pendingJoinsForNextFrame.Add(meta);
                _onlineCount = _connToPlayerId.Count;

                // 向晚加入的客户端发送 Welcome + 全部历史逻辑帧，自动完成确定性追帧！
                var welcome = new WelcomeDto
                {
                    AssignedPlayerId = pid,
                    RandomSeed = _server.RandomSeed,
                    TickRate = LogicTickRate,
                    CurrentFrameId = _server.CurrentFrameId,
                    HistoryFrames = new List<FramePacketDto>(_serverFrameHistory)
                };
                SendToClient(connId, MsgWelcome, welcome);
                AppendLog(T(
                    $"[服务端] 玩家 {meta.Nickname} 分配为 P{pid}，已下发 {welcome.HistoryFrames.Count} 帧历史追帧数据！",
                    $"[Server] Assigned {meta.Nickname} as P{pid}, sent {welcome.HistoryFrames.Count} catch-up history frames!"));
            }
            else if (packet.MsgId == MsgInput)
            {
                var inp = JsonConvert.DeserializeObject<InputItemDto>(json);
                if (inp != null && _connToPlayerId.TryGetValue(connId, out int pid))
                {
                    _server.SubmitInput(new LockstepPlayerInput
                    {
                        PlayerId = pid,
                        MoveXRaw = inp.MoveXRaw,
                        MoveZRaw = inp.MoveZRaw,
                        ActionMask = inp.ActionButtons
                    });
                }
            }
            else if (packet.MsgId == MsgHashReport)
            {
                var rep = JsonConvert.DeserializeObject<HashReportDto>(json);
                if (rep != null && _connToPlayerId.TryGetValue(connId, out int pid))
                {
                    bool matched = _server.ReportClientStateHash(rep.FrameId, pid, rep.StateHash, out _);
                    if (matched && rep.FrameId % 20 == 0)
                    {
                        BroadcastToAllClients(MsgSyncStatus, new SyncStatusDto
                        {
                            FrameId = rep.FrameId,
                            Matched = !_desyncDetected,
                            OnlineCount = _connToPlayerId.Count,
                            Detail = _desyncDetected ? _syncDetail : "OK"
                        });
                    }
                }
            }
        }

        private void OnClientConnected()
        {
            _networkConnected = true;
            SendToServer(MsgJoinReq, new JoinReqDto { Nickname = _nickname, ModelIndex = _selectedModelIndex });
            AppendLog(T("[客户端] 物理连接成功，已发送入局请求...", "[Client] Connected, sending join handshake..."));
        }

        private void OnClientDisconnected()
        {
            _networkConnected = false;
            _clientWelcomed = false;
            AppendLog(T("[客户端] 与服务端断开连接！", "[Client] Disconnected from server!"));
        }

        private void OnClientReceivePacket(Packet packet)
        {
            if (_clientSim == null || _clientRunner == null) return;
            string json = DecodePayload(packet);

            if (packet.MsgId == MsgWelcome)
            {
                var w = JsonConvert.DeserializeObject<WelcomeDto>(json);
                if (w == null) return;
                _localPlayerId = w.AssignedPlayerId;
                _clientWelcomed = true;

                // 自动重放全部历史帧实现晚加入无缝追帧！
                int replayed = 0;
                for (int i = 0; i < w.HistoryFrames.Count; i++)
                {
                    ApplyIncomingFrameDto(w.HistoryFrames[i]);
                    replayed++;
                }

                Sync3DVisuals();
                AppendLog(T(
                    $"[客户端就绪] 本机分配为 P{_localPlayerId} ({_nickname})，已完成 {replayed} 帧历史追帧！Hash=0x{_clientRunner.LastStateHash:X16}",
                    $"[Client Ready] Assigned P{_localPlayerId} ({_nickname}), replayed {replayed} catch-up frames! Hash=0x{_clientRunner.LastStateHash:X16}"));
            }
            else if (packet.MsgId == MsgFrame)
            {
                if (!_clientWelcomed) return;
                var dto = JsonConvert.DeserializeObject<FramePacketDto>(json);
                if (dto == null) return;
                ApplyIncomingFrameDto(dto);

                if (dto.FrameId % 20 == 0)
                {
                    SendToServer(MsgHashReport, new HashReportDto
                    {
                        FrameId = dto.FrameId,
                        PlayerId = _localPlayerId,
                        StateHash = _clientRunner.LastStateHash
                    });
                }
            }
            else if (packet.MsgId == MsgSyncStatus)
            {
                var st = JsonConvert.DeserializeObject<SyncStatusDto>(json);
                if (st == null) return;
                _onlineCount = st.OnlineCount;
                if (!st.Matched)
                {
                    _desyncDetected = true;
                    _syncDetail = st.Detail;
                    AppendLog(T($"[全服广播不同步] {st.Detail}", $"[Broadcast DESYNC] {st.Detail}"));
                }
            }
        }

        private void ApplyIncomingFrameDto(FramePacketDto dto)
        {
            _clientSim.ApplyJoinedPlayers(dto.JoinedPlayers);

            var frameData = new LockstepFrameData { FrameId = dto.FrameId };
            if (dto.Inputs != null)
            {
                for (int i = 0; i < dto.Inputs.Count; i++)
                {
                    InputItemDto it = dto.Inputs[i];
                    frameData.Inputs.Add(new LockstepPlayerInput
                    {
                        PlayerId = it.PlayerId,
                        MoveXRaw = it.MoveXRaw,
                        MoveZRaw = it.MoveZRaw,
                        ActionMask = it.ActionButtons
                    });
                }
            }

            _clientRunner.EnqueueFrame(frameData);
            _clientRunner.PumpAvailableFrames(maxFramesOverride: 32);
            _onlineCount = Math.Max(_onlineCount, _clientSim.Roster.Count);
        }

        #endregion

        #region ==================== 主循环 Update ====================

        private void Update()
        {
            if (_mode == RunMode.None) return;

            // 1. 驱动 KCP/TCP 服务端物理收包泵
            if (_transport is IServerTransportPump serverPump && (_mode == RunMode.Host || _mode == RunMode.Server))
            {
                serverPump.PumpServer();
            }

            // 2. 动作快捷键采集 (1=挥手, 2=交谈/热舞)
            if (Input.GetKeyDown(KeyCode.Alpha1)) _pendingActionButton = 1;
            if (Input.GetKeyDown(KeyCode.Alpha2)) _pendingActionButton = 2;

            // 3. 服务端 20Hz 权威封帧与全量广播 (Host / Server)
            if ((_mode == RunMode.Host || _mode == RunMode.Server) && _server != null)
            {
                _serverTickAccum += Time.deltaTime;
                while (_serverTickAccum >= FixedStepSec)
                {
                    _serverTickAccum -= FixedStepSec;
                    if (_connToPlayerId.Count > 0 || _pendingJoinsForNextFrame.Count > 0)
                    {
                        LockstepFrameData sealedFrame = _server.SealNextFrame();
                        var dto = new FramePacketDto { FrameId = sealedFrame.FrameId };
                        if (_pendingJoinsForNextFrame.Count > 0)
                        {
                            dto.JoinedPlayers.AddRange(_pendingJoinsForNextFrame);
                            _pendingJoinsForNextFrame.Clear();
                        }
                        for (int i = 0; i < sealedFrame.Inputs.Count; i++)
                        {
                            LockstepPlayerInput inp = sealedFrame.Inputs[i];
                            dto.Inputs.Add(new InputItemDto
                            {
                                PlayerId = inp.PlayerId,
                                MoveXRaw = inp.MoveXRaw,
                                MoveZRaw = inp.MoveZRaw,
                                ActionButtons = inp.ActionMask
                            });
                        }

                        _serverFrameHistory.Add(dto);
                        BroadcastToAllClients(MsgFrame, dto);
                    }
                }
            }

            // 4. 客户端上报输入 (Host / Client)
            if ((_mode == RunMode.Host || _mode == RunMode.Client) && _networkConnected && _clientWelcomed)
            {
                _inputSendAccum += Time.deltaTime;
                if (_inputSendAccum >= FixedStepSec)
                {
                    _inputSendAccum -= FixedStepSec;
                    int h = Mathf.RoundToInt(Input.GetAxisRaw("Horizontal"));
                    int v = Mathf.RoundToInt(Input.GetAxisRaw("Vertical"));
                    uint act = _pendingActionButton;
                    _pendingActionButton = 0;

                    SendToServer(MsgInput, new InputItemDto
                    {
                        PlayerId = _localPlayerId,
                        MoveXRaw = Fix64.FromInt(h).RawValue,
                        MoveZRaw = Fix64.FromInt(v).RawValue,
                        ActionButtons = act
                    });
                }
            }

            // 5. 单机双端预览模式 (Solo)
            if (_mode == RunMode.Solo && _server != null)
            {
                int h = Mathf.RoundToInt(Input.GetAxisRaw("Horizontal"));
                int v = Mathf.RoundToInt(Input.GetAxisRaw("Vertical"));
                if (h != 0 || v != 0) _soloAutoPilot = false;

                _soloTickAccum += Time.deltaTime;
                while (_soloTickAccum >= FixedStepSec)
                {
                    _soloTickAccum -= FixedStepSec;
                    int mh = h, mv = v;
                    if (_soloAutoPilot)
                    {
                        int phase = (_server.CurrentFrameId / 30) % 4;
                        if (phase == 0) { mh = 1; mv = 1; }
                        else if (phase == 1) { mh = 1; mv = -1; }
                        else if (phase == 2) { mh = -1; mv = -1; }
                        else { mh = -1; mv = 1; }
                    }

                    uint act = _pendingActionButton;
                    _pendingActionButton = 0;

                    _server.SubmitInput(new LockstepPlayerInput
                    {
                        PlayerId = 1,
                        MoveXRaw = Fix64.FromInt(mh).RawValue,
                        MoveZRaw = Fix64.FromInt(mv).RawValue,
                        ActionMask = act
                    });
                    _server.SubmitInput(new LockstepPlayerInput
                    {
                        PlayerId = 2,
                        MoveXRaw = Fix64.FromInt(-mh).RawValue,
                        MoveZRaw = Fix64.FromInt(-mv).RawValue,
                        ActionMask = (act == 1u) ? 2u : 0u
                    });

                    LockstepFrameData frame = _server.SealNextFrame();
                    _clientRunner.EnqueueFrame(frame);
                    _soloRunnerB.EnqueueFrame(frame);
                    _clientRunner.PumpAvailableFrames();
                    _soloRunnerB.PumpAvailableFrames();

                    if (frame.FrameId % 15 == 0)
                    {
                        _server.ReportClientStateHash(frame.FrameId, 1, _clientRunner.LastStateHash, out _);
                        _server.ReportClientStateHash(frame.FrameId, 2, _soloRunnerB.LastStateHash, out _);
                    }
                }
            }

            Sync3DVisuals();
            UpdateHud();
        }

        #endregion

        #region ==================== 3D 舞台与真实人形角色渲染 ====================

        private void Build3DArenaStage()
        {
            _mainCam = Camera.main;
            if (_mainCam == null)
            {
                var camGo = new GameObject("Main Camera");
                camGo.tag = "MainCamera";
                _mainCam = camGo.AddComponent<Camera>();
            }
            _mainCam.clearFlags = CameraClearFlags.SolidColor;
            _mainCam.backgroundColor = new Color(0.07f, 0.10f, 0.15f);
            _mainCam.transform.position = new Vector3(0f, 11.5f, -12.5f);
            _mainCam.transform.rotation = Quaternion.Euler(42f, 0f, 0f);

#if UNITY_2023_1_OR_NEWER
            Light existingLight = FindFirstObjectByType<Light>();
#else
            Light existingLight = FindObjectOfType<Light>();
#endif
            if (existingLight == null)
            {
                var lightGo = new GameObject("Directional Light");
                var light = lightGo.AddComponent<Light>();
                light.type = LightType.Directional;
                light.intensity = 1.15f;
                light.color = new Color(1f, 0.97f, 0.92f);
                lightGo.transform.rotation = Quaternion.Euler(52f, -32f, 0f);
            }

            _arenaRoot = new GameObject("Lockstep3DArenaStage");

            // 主舞台地板
            var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor.name = "ArenaFloor";
            floor.transform.SetParent(_arenaRoot.transform);
            floor.transform.position = new Vector3(0f, -0.25f, 0f);
            floor.transform.localScale = new Vector3(17.5f, 0.5f, 11.5f);
            floor.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(0.16f, 0.20f, 0.27f));

            // 围栏边框
            CreateBorderWall("NorthWall", new Vector3(0f, 0.35f, 5.7f), new Vector3(17.6f, 0.7f, 0.35f));
            CreateBorderWall("SouthWall", new Vector3(0f, 0.35f, -5.7f), new Vector3(17.6f, 0.7f, 0.35f));
            CreateBorderWall("WestWall", new Vector3(-8.7f, 0.35f, 0f), new Vector3(0.35f, 0.7f, 11.6f));
            CreateBorderWall("EastWall", new Vector3(8.7f, 0.35f, 0f), new Vector3(0.35f, 0.7f, 11.6f));

            // 四角装饰柱
            Color accent = new Color(0.22f, 0.54f, 0.88f);
            CreatePillar(new Vector3(-8.4f, 1.0f, 5.4f), accent);
            CreatePillar(new Vector3(8.4f, 1.0f, 5.4f), accent);
            CreatePillar(new Vector3(-8.4f, 1.0f, -5.4f), accent);
            CreatePillar(new Vector3(8.4f, 1.0f, -5.4f), accent);
        }

        private void CreateBorderWall(string name, Vector3 pos, Vector3 scale)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cube);
            go.name = name;
            go.transform.SetParent(_arenaRoot.transform);
            go.transform.position = pos;
            go.transform.localScale = scale;
            go.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(0.24f, 0.30f, 0.40f));
        }

        private void CreatePillar(Vector3 pos, Color color)
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            go.name = "CornerPillar";
            go.transform.SetParent(_arenaRoot.transform);
            go.transform.position = pos;
            go.transform.localScale = new Vector3(0.6f, 1.0f, 0.6f);
            go.GetComponent<Renderer>().material = CreateSafeMaterial(color);
        }

        private void Sync3DVisuals()
        {
            if (_clientSim == null) return;

            IReadOnlyList<LockstepBody> bodies = _clientSim.World.Bodies;
            for (int i = 0; i < bodies.Count; i++)
            {
                LockstepBody body = bodies[i];
                if (!_visuals.TryGetValue(body.EntityId, out PlayerVisualState vis))
                {
                    _clientSim.Roster.TryGetValue(body.EntityId, out PlayerMeta meta);
                    vis = SpawnPlayerVisual(body.EntityId, meta);
                    _visuals[body.EntityId] = vis;
                }

                Vector3 targetPos = new Vector3(body.Position.X.ToFloat(), 0f, body.Position.Z.ToFloat());
                vis.RootGo.transform.position = Vector3.Lerp(vis.RootGo.transform.position, targetPos, Mathf.Clamp01(Time.deltaTime * 18f));

                // 朝向与动画驱动
                Vector3 vel = new Vector3(body.Velocity.X.ToFloat(), 0f, body.Velocity.Z.ToFloat());
                bool isMoving = vel.sqrMagnitude > 0.05f;
                if (isMoving)
                {
                    Quaternion targetRot = Quaternion.LookRotation(vel.normalized, Vector3.up);
                    vis.RootGo.transform.rotation = Quaternion.Slerp(vis.RootGo.transform.rotation, targetRot, Mathf.Clamp01(Time.deltaTime * 15f));
                }

                uint actionBtn = 0;
                _clientSim.LastActionButtons.TryGetValue(body.EntityId, out actionBtn);

                if (vis.Animator != null)
                {
                    if (actionBtn == 1u)
                    {
                        PlayAvatarAnim(vis, "Wave", AnimWave);
                        vis.ActionLockUntil = Time.time + 2.2f;
                    }
                    else if (actionBtn == 2u)
                    {
                        PlayAvatarAnim(vis, "Dance", AnimDance);
                        vis.ActionLockUntil = Time.time + 3.0f;
                    }
                    else if (isMoving)
                    {
                        vis.ActionLockUntil = 0f;
                        PlayAvatarAnim(vis, "Walk", AnimWalk);
                    }
                    else if (Time.time >= vis.ActionLockUntil)
                    {
                        PlayAvatarAnim(vis, "Idle", AnimIdle);
                    }
                }

                // 屏幕空间头顶名字标签 (内置 Text, 零 TMP)
                if (vis.NameTag != null && _mainCam != null)
                {
                    Vector3 worldHead = vis.RootGo.transform.position + new Vector3(0f, 2.15f, 0f);
                    Vector3 screenPos = _mainCam.WorldToScreenPoint(worldHead);
                    bool visible = screenPos.z > 0.1f;
                    vis.NameTag.gameObject.SetActive(visible);
                    if (visible)
                    {
                        vis.NameTag.rectTransform.position = screenPos;
                    }
                }
            }
        }

        private PlayerVisualState SpawnPlayerVisual(int playerId, PlayerMeta meta)
        {
            var root = new GameObject($"LockstepPlayer_{playerId}");
            root.transform.SetParent(_arenaRoot.transform);
            Color tint = PlayerPalette[(playerId - 1) % PlayerPalette.Length];

            // 脚底标识光环
            var ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            ring.name = "FootRing";
            Destroy(ring.GetComponent<Collider>());
            ring.transform.SetParent(root.transform, false);
            ring.transform.localPosition = new Vector3(0f, 0.03f, 0f);
            ring.transform.localScale = new Vector3(1.25f, 0.02f, 1.25f);
            ring.GetComponent<Renderer>().material = CreateSafeMaterial(tint);

            // 实例化真实 3D 人形模型 (HumanF 或 Worker)
            GameObject prefabToUse = (meta != null && meta.ModelIndex == 1 && workerModelPrefab != null)
                ? workerModelPrefab
                : (humanModelPrefab != null ? humanModelPrefab : workerModelPrefab);

            Animator animator = null;
            if (prefabToUse != null)
            {
                GameObject model = Instantiate(prefabToUse, root.transform);
                model.name = "AvatarModel";
                model.transform.localPosition = Vector3.zero;
                model.transform.localRotation = Quaternion.identity;
                model.transform.localScale = Vector3.one;
                animator = model.GetComponentInChildren<Animator>() ?? model.AddComponent<Animator>();
                if (socialAnimatorController != null)
                {
                    animator.runtimeAnimatorController = socialAnimatorController;
                }
            }
            else
            {
                // 保底几何体（仅当用户未绑定美术预制体时触发）
                var fallback = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                fallback.transform.SetParent(root.transform, false);
                fallback.transform.localPosition = new Vector3(0f, 1f, 0f);
                fallback.GetComponent<Renderer>().material = CreateSafeMaterial(tint);
            }

            // 创建屏幕空间名牌
            string displayName = meta != null ? $"P{playerId} · {meta.Nickname}" : $"P{playerId}";
            if (playerId == _localPlayerId) displayName += " ★";
            Text tagText = CreateText(_nameTagContainer, displayName, 14, tint, TextAnchor.MiddleCenter, FontStyle.Bold);
            tagText.rectTransform.sizeDelta = new Vector2(220f, 26f);

            return new PlayerVisualState
            {
                PlayerId = playerId,
                Nickname = meta != null ? meta.Nickname : "P" + playerId,
                ModelIndex = meta != null ? meta.ModelIndex : 0,
                RootGo = root,
                Animator = animator,
                NameTag = tagText
            };
        }

        private static void PlayAvatarAnim(PlayerVisualState vis, string name, int hash)
        {
            if (vis.Animator == null || vis.CurrentAnim == name) return;
            vis.CurrentAnim = name;
            vis.Animator.CrossFade(hash, 0.12f);
        }

        private static Material CreateSafeMaterial(Color color)
        {
            Shader shader = Shader.Find("Universal Render Pipeline/Lit")
                ?? Shader.Find("Standard")
                ?? Shader.Find("Sprites/Default");
            var mat = new Material(shader);
            mat.color = color;
            return mat;
        }

        #endregion

        #region ==================== 演示功能操作 ====================

        private void TriggerCatchUpTest()
        {
            if (_mode != RunMode.Solo || _server == null)
            {
                AppendLog(T(
                    "[联机追帧说明] 多开联机模式下，后启动的客户端连入时会自动拉取服务端全量历史帧并快进追帧！",
                    "[Online Catch-Up] In Host/Client mode, late-joining clients automatically receive and replay all server history frames!"));
                return;
            }

            int before = _server.CurrentFrameId;
            for (int i = 0; i < 100; i++)
            {
                int dir = ((i / 20) % 2 == 0) ? 1 : -1;
                _server.SubmitInput(new LockstepPlayerInput { PlayerId = 1, MoveXRaw = Fix64.FromInt(dir).RawValue, MoveZRaw = Fix64.FromInt(1).RawValue });
                _server.SubmitInput(new LockstepPlayerInput { PlayerId = 2, MoveXRaw = Fix64.FromInt(-dir).RawValue, MoveZRaw = Fix64.FromInt(-1).RawValue });
                LockstepFrameData frame = _server.SealNextFrame();
                _clientRunner.EnqueueFrame(frame);
                _soloRunnerB.EnqueueFrame(frame);
            }

            _clientRunner.PumpAvailableFrames(maxFramesOverride: 120);
            _soloRunnerB.PumpAvailableFrames(maxFramesOverride: 120);
            _server.ReportClientStateHash(_server.CurrentFrameId, 1, _clientRunner.LastStateHash, out _);
            _server.ReportClientStateHash(_server.CurrentFrameId, 2, _soloRunnerB.LastStateHash, out _);

            AppendLog(T(
                $"[100帧极速追帧完成] Frame #{before} -> #{_server.CurrentFrameId}，双端 Hash=0x{_clientRunner.LastStateHash:X16}，一致={_clientRunner.LastStateHash == _soloRunnerB.LastStateHash}",
                $"[100-Frame Catch-Up] Frame #{before} -> #{_server.CurrentFrameId}, Hash=0x{_clientRunner.LastStateHash:X16}, Match={_clientRunner.LastStateHash == _soloRunnerB.LastStateHash}"));
        }

        private void TriggerDesyncCheat()
        {
            if (_mode == RunMode.Solo && _soloSimB != null)
            {
                LockstepBody b = _soloSimB.World.GetBody(1);
                if (b != null) b.Position = new FixVec3(b.Position.X + Fix64.FromInt(2), b.Position.Y, b.Position.Z);
                int f = _server.CurrentFrameId + 1;
                _server.ReportClientStateHash(f, 1, _clientSim.ComputeStateHash(), out _);
                _server.ReportClientStateHash(f, 2, _soloSimB.ComputeStateHash(), out _);
            }
            else if ((_mode == RunMode.Host || _mode == RunMode.Client) && _clientSim != null)
            {
                LockstepBody b = _clientSim.World.GetBody(_localPlayerId);
                if (b != null) b.Position = new FixVec3(b.Position.X + Fix64.FromInt(3), b.Position.Y, b.Position.Z);
                ulong tamperedHash = _clientSim.ComputeStateHash();
                SendToServer(MsgHashReport, new HashReportDto
                {
                    FrameId = _clientRunner.ExecutedFrameId,
                    PlayerId = _localPlayerId,
                    StateHash = tamperedHash
                });
                AppendLog(T(
                    $"[已注入本地篡改] 强制修改 P{_localPlayerId} 坐标并上报异常 Hash=0x{tamperedHash:X16}，等待服务端检测不同步！",
                    $"[Cheat Injected] Tampered P{_localPlayerId} position and sent Hash=0x{tamperedHash:X16} to trigger server desync detection!"));
            }
        }

        private void ReturnToLauncher()
        {
            StopCurrentSession();
            _hudRoot.SetActive(false);
            _launcherRoot.SetActive(true);
            RefreshLocalization();
        }

        #endregion

        #region ==================== 零 TMP UI 构建 (内置 Text + CN/EN) ====================

        private void BuildUiCanvas()
        {
#if UNITY_2023_1_OR_NEWER
            EventSystem es = FindFirstObjectByType<EventSystem>();
#else
            EventSystem es = FindObjectOfType<EventSystem>();
#endif
            if (es == null)
            {
                var esGo = new GameObject("EventSystem");
                esGo.AddComponent<EventSystem>();
                esGo.AddComponent<StandaloneInputModule>();
            }

            _font = ResolveFont();

            var canvasGo = new GameObject("LockstepDemoCanvas");
            _canvas = canvasGo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = canvasGo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            scaler.matchWidthOrHeight = 0.5f;
            canvasGo.AddComponent<GraphicRaycaster>();

            var tagGo = new GameObject("NameTags", typeof(RectTransform));
            tagGo.transform.SetParent(_canvas.transform, false);
            Stretch(tagGo.GetComponent<RectTransform>(), 0f, 0f, 0f, 0f);
            _nameTagContainer = tagGo.transform;
        }

        private void BuildLauncherPanel()
        {
            RectTransform bg = CreatePanel(_canvas.transform, "LauncherBackdrop", new Color(0.06f, 0.08f, 0.13f, 0.90f));
            Stretch(bg, 0f, 0f, 0f, 0f);
            _launcherRoot = bg.gameObject;

            RectTransform card = CreatePanel(bg, "LauncherCard", new Color(0.11f, 0.14f, 0.21f, 0.98f));
            card.anchorMin = new Vector2(0.5f, 0.5f);
            card.anchorMax = new Vector2(0.5f, 0.5f);
            card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(740f, 520f);

            // Language toggle
            Button langBtn = CreateButton(card, "", new Color(0.20f, 0.44f, 0.80f), ToggleLanguage);
            RectTransform lrt = langBtn.GetComponent<RectTransform>();
            lrt.anchorMin = new Vector2(1f, 1f);
            lrt.anchorMax = new Vector2(1f, 1f);
            lrt.pivot = new Vector2(1f, 1f);
            lrt.anchoredPosition = new Vector2(-18f, -18f);
            lrt.sizeDelta = new Vector2(140f, 34f);
            BindLoc(langBtn.GetComponentInChildren<Text>(), "中文 / EN", "EN / 中文");

            Text title = CreateText(card, "", 24, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            title.rectTransform.anchorMin = new Vector2(0f, 1f);
            title.rectTransform.anchorMax = new Vector2(1f, 1f);
            title.rectTransform.pivot = new Vector2(0.5f, 1f);
            title.rectTransform.anchoredPosition = new Vector2(0f, -20f);
            title.rectTransform.sizeDelta = new Vector2(-190f, 36f);
            BindLoc(title, "LockstepDemo — 3D 人形定点数帧同步竞技场", "LockstepDemo — 3D Humanoid Fix64 Lockstep Arena");

            Text sub = CreateText(card, "", 13, new Color(0.70f, 0.78f, 0.90f), TextAnchor.UpperLeft, FontStyle.Normal);
            sub.rectTransform.anchorMin = new Vector2(0f, 1f);
            sub.rectTransform.anchorMax = new Vector2(1f, 1f);
            sub.rectTransform.pivot = new Vector2(0.5f, 1f);
            sub.rectTransform.anchoredPosition = new Vector2(0f, -58f);
            sub.rectTransform.sizeDelta = new Vector2(-48f, 36f);
            BindLoc(sub,
                "复用 HumanF / Worker 3D 模型与动画 · 支持 Build 出包多开窗口 KCP/TCP 真网络联机 + 晚加入自动追帧",
                "Real HumanF / Worker 3D Avatars · Build once & run multi-window KCP/TCP lockstep with automatic late-join catch-up");

            // Config Row 1: Transport + IP + Port
            RectTransform row1 = CreatePanel(card, "NetConfigRow", new Color(0.08f, 0.11f, 0.17f, 1f));
            row1.anchorMin = new Vector2(0f, 1f);
            row1.anchorMax = new Vector2(1f, 1f);
            row1.pivot = new Vector2(0.5f, 1f);
            row1.anchoredPosition = new Vector2(0f, -106f);
            row1.sizeDelta = new Vector2(-48f, 48f);
            var h1 = row1.gameObject.AddComponent<HorizontalLayoutGroup>();
            h1.padding = new RectOffset(8, 8, 6, 6);
            h1.spacing = 8f;
            h1.childControlWidth = true;
            h1.childControlHeight = true;
            h1.childForceExpandWidth = true;
            h1.childForceExpandHeight = true;

            Button trBtn = CreateButton(row1, "", new Color(0.24f, 0.36f, 0.56f), () => { _useKcp = !_useKcp; RefreshLocalization(); });
            _locRefreshers.Add(() => { trBtn.GetComponentInChildren<Text>().text = T("协议: ", "Transport: ") + (_useKcp ? "KCP" : "TCP"); });

            _ipInput = CreateInputField(row1, _ip);
            _portInput = CreateInputField(row1, _port.ToString());

            // Config Row 2: Player Name + Character Model toggle
            RectTransform row2 = CreatePanel(card, "AvatarConfigRow", new Color(0.08f, 0.11f, 0.17f, 1f));
            row2.anchorMin = new Vector2(0f, 1f);
            row2.anchorMax = new Vector2(1f, 1f);
            row2.pivot = new Vector2(0.5f, 1f);
            row2.anchoredPosition = new Vector2(0f, -162f);
            row2.sizeDelta = new Vector2(-48f, 48f);
            var h2 = row2.gameObject.AddComponent<HorizontalLayoutGroup>();
            h2.padding = new RectOffset(8, 8, 6, 6);
            h2.spacing = 8f;
            h2.childControlWidth = true;
            h2.childControlHeight = true;
            h2.childForceExpandWidth = true;
            h2.childForceExpandHeight = true;

            _nameInput = CreateInputField(row2, _nickname);

            Button modelBtn = CreateButton(row2, "", new Color(0.32f, 0.42f, 0.58f), () => { _selectedModelIndex = (_selectedModelIndex + 1) % 2; RefreshLocalization(); });
            _locRefreshers.Add(() =>
            {
                modelBtn.GetComponentInChildren<Text>().text = _selectedModelIndex == 0
                    ? T("角色外观: HumanF (默认)", "Avatar: HumanF (Default)")
                    : T("角色外观: Worker (工程师)", "Avatar: Worker (Engineer)");
            });

            // Launch buttons
            RectTransform btnCol = CreatePanel(card, "LaunchButtons", new Color(0f, 0f, 0f, 0f));
            btnCol.anchorMin = new Vector2(0f, 1f);
            btnCol.anchorMax = new Vector2(1f, 1f);
            btnCol.pivot = new Vector2(0.5f, 1f);
            btnCol.anchoredPosition = new Vector2(0f, -224f);
            btnCol.sizeDelta = new Vector2(-48f, 220f);
            var vlg = btnCol.gameObject.AddComponent<VerticalLayoutGroup>();
            vlg.spacing = 10f;
            vlg.childControlWidth = true;
            vlg.childControlHeight = true;
            vlg.childForceExpandWidth = true;
            vlg.childForceExpandHeight = true;

            BindButtonLoc(CreateButton(btnCol, "", new Color(0.16f, 0.56f, 0.36f), () => StartRunMode(RunMode.Host)),
                "1. 启动主机 Host (帧同步服务端 + 本地 3D 人形玩家)", "1. Start Host (Lockstep Server + Local 3D Player)");

            BindButtonLoc(CreateButton(btnCol, "", new Color(0.20f, 0.46f, 0.78f), () => StartRunMode(RunMode.Client)),
                "2. 启动客户端 Client (多开窗口连入 Host / 独立服，自动追帧)", "2. Start Client (Join Host/Server with Auto Catch-Up)");

            BindButtonLoc(CreateButton(btnCol, "", new Color(0.48f, 0.30f, 0.68f), () => StartRunMode(RunMode.Server)),
                "3. 启动纯服务端 Dedicated Server (权威帧同步监听)", "3. Start Dedicated Server (Authoritative Frame Relay)");

            BindButtonLoc(CreateButton(btnCol, "", new Color(0.68f, 0.44f, 0.16f), () => StartRunMode(RunMode.Solo)),
                "4. 单机双端同屏预览 Solo (零端口秒开双端 Fix64 哈希对比)", "4. Solo Dual-Client Preview (Instant Local Fix64 Comparison)");

            Text hint = CreateText(card, "", 12, new Color(0.66f, 0.74f, 0.86f), TextAnchor.MiddleLeft, FontStyle.Normal);
            hint.rectTransform.anchorMin = new Vector2(0f, 0f);
            hint.rectTransform.anchorMax = new Vector2(1f, 0f);
            hint.rectTransform.pivot = new Vector2(0.5f, 0f);
            hint.rectTransform.anchoredPosition = new Vector2(0f, 16f);
            hint.rectTransform.sizeDelta = new Vector2(-48f, 40f);
            BindLoc(hint,
                "操作指南：WASD 移动碰撞 · 1 键挥手 (Wave) · 2 键交谈/热舞 (Dance) · Build 成 .exe 后可多开窗口体验真多端帧同步！",
                "Controls: WASD move & collide · Key 1 Wave · Key 2 Dance · Build once and open multiple .exe windows for real lockstep!");
        }

        private void BuildInGameHud()
        {
            RectTransform hud = CreatePanel(_canvas.transform, "InGameHud", new Color(0f, 0f, 0f, 0f));
            Stretch(hud, 0f, 0f, 0f, 0f);
            hud.GetComponent<Image>().raycastTarget = false;
            _hudRoot = hud.gameObject;

            // Top bar
            RectTransform topBar = CreatePanel(hud, "TopBar", new Color(0.08f, 0.11f, 0.16f, 0.90f));
            topBar.anchorMin = new Vector2(0f, 1f);
            topBar.anchorMax = new Vector2(1f, 1f);
            topBar.pivot = new Vector2(0.5f, 1f);
            topBar.sizeDelta = new Vector2(0f, 56f);

            Text topTitle = CreateText(topBar, "", 19, Color.white, TextAnchor.MiddleLeft, FontStyle.Bold);
            Stretch(topTitle.rectTransform, 18f, 320f, 4f, 4f);
            BindLoc(topTitle, "StellarNet 2.0 — 3D 人形帧同步竞技场 (Fix64 + StateHash)", "StellarNet 2.0 — 3D Humanoid Lockstep Arena (Fix64 + StateHash)");

            Button backBtn = CreateButton(topBar, "", new Color(0.34f, 0.38f, 0.46f), ReturnToLauncher);
            RectTransform brt = backBtn.GetComponent<RectTransform>();
            brt.anchorMin = new Vector2(1f, 0.5f);
            brt.anchorMax = new Vector2(1f, 0.5f);
            brt.pivot = new Vector2(1f, 0.5f);
            brt.anchoredPosition = new Vector2(-162f, 0f);
            brt.sizeDelta = new Vector2(128f, 34f);
            BindLoc(backBtn.GetComponentInChildren<Text>(), "返回启动菜单", "Back to Menu");

            Button langBtn = CreateButton(topBar, "", new Color(0.20f, 0.44f, 0.80f), ToggleLanguage);
            RectTransform lrt = langBtn.GetComponent<RectTransform>();
            lrt.anchorMin = new Vector2(1f, 0.5f);
            lrt.anchorMax = new Vector2(1f, 0.5f);
            lrt.pivot = new Vector2(1f, 0.5f);
            lrt.anchoredPosition = new Vector2(-16f, 0f);
            lrt.sizeDelta = new Vector2(134f, 34f);
            BindLoc(langBtn.GetComponentInChildren<Text>(), "中文 / EN", "EN / 中文");

            // Left status card
            RectTransform left = CreatePanel(hud, "StatusCard", new Color(0.08f, 0.10f, 0.16f, 0.85f));
            left.anchorMin = new Vector2(0f, 1f);
            left.anchorMax = new Vector2(0f, 1f);
            left.pivot = new Vector2(0f, 1f);
            left.anchoredPosition = new Vector2(14f, -68f);
            left.sizeDelta = new Vector2(400f, 200f);

            RectTransform badge = CreatePanel(left, "HashBadge", new Color(0.14f, 0.54f, 0.34f, 1f));
            badge.anchorMin = new Vector2(0f, 1f);
            badge.anchorMax = new Vector2(1f, 1f);
            badge.pivot = new Vector2(0.5f, 1f);
            badge.anchoredPosition = new Vector2(0f, -10f);
            badge.sizeDelta = new Vector2(-18f, 32f);
            _hashBadgeBg = badge.GetComponent<Image>();
            _hashBadgeText = CreateText(badge, "", 14, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(_hashBadgeText.rectTransform, 4f, 4f, 2f, 2f);

            _hudMetricsText = CreateText(left, "", 13, new Color(0.90f, 0.94f, 0.98f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_hudMetricsText.rectTransform, 14f, 14f, 48f, 10f);

            // Bottom controls + logs
            RectTransform bottom = CreatePanel(hud, "BottomPanel", new Color(0.07f, 0.09f, 0.14f, 0.90f));
            bottom.anchorMin = new Vector2(0f, 0f);
            bottom.anchorMax = new Vector2(1f, 0f);
            bottom.pivot = new Vector2(0.5f, 0f);
            bottom.sizeDelta = new Vector2(0f, 134f);

            RectTransform btnRow = CreatePanel(bottom, "ActionBtns", new Color(0f, 0f, 0f, 0f));
            btnRow.anchorMin = new Vector2(0f, 1f);
            btnRow.anchorMax = new Vector2(1f, 1f);
            btnRow.pivot = new Vector2(0.5f, 1f);
            btnRow.anchoredPosition = new Vector2(0f, -8f);
            btnRow.sizeDelta = new Vector2(-28f, 36f);
            var hlg = btnRow.gameObject.AddComponent<HorizontalLayoutGroup>();
            hlg.spacing = 8f;
            hlg.childControlWidth = true;
            hlg.childControlHeight = true;
            hlg.childForceExpandWidth = true;
            hlg.childForceExpandHeight = true;

            BindButtonLoc(CreateButton(btnRow, "", new Color(0.18f, 0.56f, 0.42f), () => _pendingActionButton = 1),
                "挥手动作 [1]", "Wave Emote [1]");
            BindButtonLoc(CreateButton(btnRow, "", new Color(0.22f, 0.50f, 0.78f), () => _pendingActionButton = 2),
                "交谈/热舞 [2]", "Dance Emote [2]");
            BindButtonLoc(CreateButton(btnRow, "", new Color(0.46f, 0.34f, 0.70f), TriggerCatchUpTest),
                "100 帧追帧压测", "100-Frame Catch-Up");
            BindButtonLoc(CreateButton(btnRow, "", new Color(0.74f, 0.24f, 0.24f), TriggerDesyncCheat),
                "注入作弊 (触发 Desync)", "Inject Cheat (Desync)");

            _logText = CreateText(bottom, "", 13, new Color(0.84f, 0.89f, 0.96f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_logText.rectTransform, 16f, 16f, 50f, 6f);
        }

        private void UpdateHud()
        {
            if (_hudMetricsText == null || !_hudRoot.activeSelf) return;

            int frameId = _clientRunner != null ? _clientRunner.ExecutedFrameId : (_server != null ? _server.CurrentFrameId : 0);
            ulong hash = _clientRunner != null ? _clientRunner.LastStateHash : 0UL;
            bool match = !_desyncDetected;

            if (_hashBadgeBg != null)
            {
                _hashBadgeBg.color = match ? new Color(0.14f, 0.54f, 0.34f, 1f) : new Color(0.76f, 0.18f, 0.18f, 1f);
            }
            if (_hashBadgeText != null)
            {
                _hashBadgeText.text = match
                    ? T("全端 StateHash 校验: MATCH (确定性一致)", "Multi-Client StateHash: MATCH (Bit-Exact)")
                    : T("StateHash 校验: DESYNC 不同步告警!", "StateHash Alert: DESYNC DETECTED!");
            }

            string posStr = "-";
            if (_clientSim != null && _localPlayerId > 0)
            {
                LockstepBody me = _clientSim.World.GetBody(_localPlayerId);
                if (me != null) posStr = $"({me.Position.X.ToFloat():F2}, {me.Position.Z.ToFloat():F2})";
            }

            _hudMetricsText.text = T(
                $"运行模式: {_mode} ({(_mode == RunMode.Solo ? "Local" : (_useKcp ? "KCP" : "TCP"))})  |  地址: {_ip}:{_port}\n" +
                $"本机玩家: {(_localPlayerId > 0 ? $"P{_localPlayerId} ({_nickname})" : "纯服务端")}  |  在线人数: {_onlineCount}\n" +
                $"当前逻辑帧: Frame #{frameId} (20 Hz)\n" +
                $"本端 StateHash: 0x{hash:X16}\n" +
                $"本机 Fix64 坐标: {posStr}\n" +
                $"操作: WASD 移动碰撞 · [1] 挥手 · [2] 交谈/热舞",
                $"Mode: {_mode} ({(_mode == RunMode.Solo ? "Local" : (_useKcp ? "KCP" : "TCP"))})  |  Endpoint: {_ip}:{_port}\n" +
                $"Local Player: {(_localPlayerId > 0 ? $"P{_localPlayerId} ({_nickname})" : "Dedicated Server")}  |  Online: {_onlineCount}\n" +
                $"Logic Frame: Frame #{frameId} (20 Hz)\n" +
                $"Local StateHash: 0x{hash:X16}\n" +
                $"Fix64 Position: {posStr}\n" +
                $"Controls: WASD move & collide · [1] Wave · [2] Dance");
        }

        private void ReadLauncherInputs()
        {
            if (_ipInput != null && !string.IsNullOrWhiteSpace(_ipInput.text)) _ip = _ipInput.text.Trim();
            if (_portInput != null && int.TryParse(_portInput.text.Trim(), out int p) && p > 0 && p <= 65535) _port = p;
            if (_nameInput != null && !string.IsNullOrWhiteSpace(_nameInput.text)) _nickname = _nameInput.text.Trim();
        }

        private void ToggleLanguage()
        {
            _isChinese = !_isChinese;
            RefreshLocalization();
        }

        private void RefreshLocalization()
        {
            for (int i = 0; i < _locRefreshers.Count; i++) _locRefreshers[i]?.Invoke();
            UpdateHud();
        }

        private void AppendLog(string line)
        {
            _logs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {line}");
            if (_logs.Count > 4) _logs.RemoveAt(_logs.Count - 1);
            if (_logText != null)
            {
                var sb = new StringBuilder();
                for (int i = 0; i < _logs.Count; i++) sb.AppendLine(_logs[i]);
                _logText.text = sb.ToString();
            }
            Debug.Log("[LockstepDemo] " + line);
        }

        #endregion

        #region ==================== 传输编解码辅助 ====================

        private void SendToServer(int msgId, object dto)
        {
            if (_transport == null) return;
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            _transport.SendToServer(new Packet(_seqCounter++, msgId, NetScope.Global, string.Empty, bytes, bytes.Length));
        }

        private void SendToClient(int connId, int msgId, object dto)
        {
            if (_transport == null) return;
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            _transport.SendToClient(connId, new Packet(_seqCounter++, msgId, NetScope.Global, string.Empty, bytes, bytes.Length));
        }

        private void BroadcastToAllClients(int msgId, object dto)
        {
            if (_transport == null || _connToPlayerId.Count == 0) return;
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            foreach (int connId in _connToPlayerId.Keys)
            {
                _transport.SendToClient(connId, new Packet(_seqCounter++, msgId, NetScope.Global, string.Empty, bytes, bytes.Length));
            }
        }

        private static string DecodePayload(Packet packet)
        {
            if (packet.Payload == null || packet.PayloadLength <= 0) return string.Empty;
            return Encoding.UTF8.GetString(packet.Payload, packet.PayloadOffset, packet.PayloadLength);
        }

        #endregion

        #region ==================== UGUI 构建辅助 ====================

        private void BindLoc(Text target, string zh, string en)
        {
            _locRefreshers.Add(() => { if (target != null) target.text = T(zh, en); });
        }

        private void BindButtonLoc(Button btn, string zh, string en)
        {
            BindLoc(btn.GetComponentInChildren<Text>(), zh, en);
        }

        private Font ResolveFont()
        {
            Font f = null;
            try
            {
                f = Font.CreateDynamicFontFromOSFont(
                    new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "SimHei", "Segoe UI", "Arial" },
                    16);
            }
            catch { f = null; }
            return f ?? Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf") ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
        }

        private RectTransform CreatePanel(Transform parent, string name, Color color)
        {
            var go = new GameObject(name, typeof(RectTransform), typeof(Image));
            go.transform.SetParent(parent, false);
            go.GetComponent<Image>().color = color;
            return go.GetComponent<RectTransform>();
        }

        private Text CreateText(Transform parent, string content, int size, Color color, TextAnchor align, FontStyle style)
        {
            var go = new GameObject("Text", typeof(RectTransform), typeof(Text));
            go.transform.SetParent(parent, false);
            var txt = go.GetComponent<Text>();
            txt.font = _font;
            txt.text = content;
            txt.fontSize = size;
            txt.color = color;
            txt.alignment = align;
            txt.fontStyle = style;
            txt.horizontalOverflow = HorizontalWrapMode.Wrap;
            return txt;
        }

        private Button CreateButton(Transform parent, string label, Color bg, Action onClick)
        {
            var go = new GameObject("Button", typeof(RectTransform), typeof(Image), typeof(Button));
            go.transform.SetParent(parent, false);
            go.GetComponent<Image>().color = bg;
            var btn = go.GetComponent<Button>();
            btn.onClick.AddListener(() => onClick?.Invoke());
            Text txt = CreateText(go.transform, label, 14, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(txt.rectTransform, 6f, 6f, 4f, 4f);
            return btn;
        }

        private InputField CreateInputField(Transform parent, string initialText)
        {
            var go = new GameObject("InputField", typeof(RectTransform), typeof(Image), typeof(InputField));
            go.transform.SetParent(parent, false);
            go.GetComponent<Image>().color = new Color(0.18f, 0.22f, 0.30f, 1f);
            var inp = go.GetComponent<InputField>();
            Text txt = CreateText(go.transform, initialText, 14, Color.white, TextAnchor.MiddleLeft, FontStyle.Normal);
            Stretch(txt.rectTransform, 10f, 10f, 4f, 4f);
            inp.textComponent = txt;
            inp.text = initialText;
            return inp;
        }

        private static void Stretch(RectTransform rt, float left, float right, float top, float bottom)
        {
            rt.anchorMin = Vector2.zero;
            rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(left, bottom);
            rt.offsetMax = new Vector2(-right, -top);
        }

        private void OnDestroy()
        {
            StopCurrentSession();
        }

        #endregion
    }
}
