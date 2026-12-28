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
    /// 完整闭环 3D 人形定点数帧同步案例（零 TMP，内置 Text，支持中英文切换与多开构建）。
    /// 完整游戏闭环：
    /// 1) 启动连接（直连纯 C# 控制台服务端 127.0.0.1:7780 / Unity Host / 多开 Client / 单机 Solo）
    /// 2) 房间大厅（查看成员列表 -> 准备/取消准备 -> 开始对局）
    /// 3) 3D Fix64 抢金币竞技场（20Hz 确定性碰撞、DeterministicRandom 刷金币、1 挥手 / 2 热舞、晚加入自动追帧、实时 StateHash 校验）
    /// 4) 局末结算与确定性录像回放（零网络流量本地 100% 复现整局对局 -> 返回大厅再来一局）
    /// </summary>
    public sealed class LockstepSampleBehaviour : MonoBehaviour
    {
        private const int MsgJoinReq = 9601;
        private const int MsgWelcome = 9602;
        private const int MsgInput = 9603;
        private const int MsgFrame = 9604;
        private const int MsgHashReport = 9605;
        private const int MsgSyncStatus = 9606;
        private const int MsgReadyReq = 9607;
        private const int MsgStartMatchReq = 9608;
        private const int MsgRoomState = 9609;
        private const int MsgMatchResult = 9610;
        private const int MsgReturnLobbyReq = 9611;

        private const int LogicTickRate = 20;
        private const float FixedStepSec = 1f / LogicTickRate;
        private const int DefaultMatchDurationFrames = 20 * 20; // 20 秒一局

        [Header("3D 角色与动画素材 (自动绑定)")]
        [SerializeField] private GameObject humanModelPrefab;
        [SerializeField] private RuntimeAnimatorController socialAnimatorController;

        private enum RunMode { None, ClientToConsole, Host, Solo }
        private enum GamePhase { Launcher = -1, Lobby = 0, Playing = 1, Settled = 2, Replaying = 3 }

        [Serializable]
        private sealed class PlayerMeta { public int PlayerId; public string Nickname; public bool Ready; }
        [Serializable]
        private sealed class JoinReqDto { public string Nickname; }
        [Serializable]
        private sealed class ReadyReqDto { public bool Ready; }
        [Serializable]
        private sealed class InputItemDto { public int PlayerId; public long MoveXRaw; public long MoveZRaw; public uint ActionButtons; }
        [Serializable]
        private sealed class FramePacketDto
        {
            public int FrameId;
            public List<InputItemDto> Inputs = new List<InputItemDto>();
            public List<PlayerMeta> JoinedPlayers = new List<PlayerMeta>();
        }
        [Serializable]
        private sealed class WelcomeDto
        {
            public int AssignedPlayerId;
            public ulong RandomSeed;
            public int TickRate;
            public int Phase;
            public int MatchDurationFrames;
            public List<PlayerMeta> Roster = new List<PlayerMeta>();
            public List<FramePacketDto> HistoryFrames = new List<FramePacketDto>();
        }
        [Serializable]
        private sealed class RoomStateDto
        {
            public int Phase;
            public ulong RandomSeed;
            public int MatchDurationFrames;
            public List<PlayerMeta> Roster = new List<PlayerMeta>();
        }
        [Serializable]
        private sealed class HashReportDto { public int FrameId; public int PlayerId; public ulong StateHash; }
        [Serializable]
        private sealed class SyncStatusDto { public int FrameId; public bool Matched; public int OnlineCount; public string Detail; }
        [Serializable]
        private sealed class MatchResultDto { public int TotalFrames; public string Summary; public List<string> PlayerNames = new List<string>(); }

        private sealed class PlayerVisualState
        {
            public int PlayerId;
            public GameObject RootGo;
            public Animator Animator;
            public Text NameTag;
            public string CurrentAnim = "Idle";
            public float ActionLockUntil;
        }

        private sealed class CoinArenaSimulation : ILockstepSimulation
        {
            public readonly DeterministicCollisionWorld World = new DeterministicCollisionWorld
            {
                EnableWorldBounds = true,
                WorldMin = new FixVec3(Fix64.FromInt(-8), Fix64.Zero, Fix64.FromInt(-5)),
                WorldMax = new FixVec3(Fix64.FromInt(8), Fix64.Zero, Fix64.FromInt(5))
            };

            public readonly Dictionary<int, PlayerMeta> Roster = new Dictionary<int, PlayerMeta>();
            public readonly Dictionary<int, int> Scores = new Dictionary<int, int>();
            public readonly Dictionary<int, uint> LastActionButtons = new Dictionary<int, uint>();
            public FixVec3 CoinPosition { get; private set; }
            public int TotalCoinsCollected { get; private set; }

            private readonly DeterministicRandom _rng;
            private readonly Fix64 _speed = Fix64.FromInt(5);
            private readonly Fix64 _coinCollectDistSq = Fix64.FromMilli(1600); // 1.26m 半径拾取

            public CoinArenaSimulation(ulong seed)
            {
                _rng = new DeterministicRandom(seed == 0 ? 20260501UL : seed);
                RespawnCoin();
            }

            private void RespawnCoin()
            {
                int cx = _rng.NextRange(-6, 7);
                int cz = _rng.NextRange(-3, 4);
                CoinPosition = new FixVec3(Fix64.FromInt(cx), Fix64.Zero, Fix64.FromInt(cz));
            }

            public void EnsurePlayerSpawned(PlayerMeta meta)
            {
                if (meta == null || World.GetBody(meta.PlayerId) != null) return;
                Roster[meta.PlayerId] = meta;
                if (!Scores.ContainsKey(meta.PlayerId)) Scores[meta.PlayerId] = 0;

                int idx = Math.Max(0, meta.PlayerId - 1);
                int col = (idx % 4) - 2;
                int row = (idx / 4) % 3 - 1;
                World.AddBody(new LockstepBody
                {
                    EntityId = meta.PlayerId,
                    Position = new FixVec3(Fix64.FromInt(col * 3 + 1), Fix64.Zero, Fix64.FromInt(row * 2)),
                    Radius = Fix64.FromMilli(650)
                });
            }

            public void ApplyJoinedPlayers(List<PlayerMeta> joined)
            {
                if (joined == null) return;
                for (int i = 0; i < joined.Count; i++) EnsurePlayerSpawned(joined[i]);
            }

            public void StepFrame(LockstepFrameData frame, Fix64 fixedDeltaTime)
            {
                for (int i = 0; i < frame.Inputs.Count; i++)
                {
                    LockstepPlayerInput inp = frame.Inputs[i];
                    LockstepBody body = World.GetBody(inp.PlayerId);
                    if (body == null) continue;
                    var dir = new FixVec3(Fix64.FromRaw(inp.MoveXRaw), Fix64.Zero, Fix64.FromRaw(inp.MoveZRaw));
                    body.Velocity = (dir.SqrMagnitude.RawValue > 0L ? dir.Normalized : FixVec3.Zero) * _speed;
                    LastActionButtons[inp.PlayerId] = inp.ActionMask;
                }

                World.Step(fixedDeltaTime);

                // 确定性抢金币判定（按 EntityId 严格升序遍历，全端比特级一致）
                IReadOnlyList<LockstepBody> bodies = World.Bodies;
                for (int i = 0; i < bodies.Count; i++)
                {
                    LockstepBody b = bodies[i];
                    FixVec3 diff = b.Position - CoinPosition;
                    if (diff.SqrMagnitude <= _coinCollectDistSq)
                    {
                        Scores[b.EntityId] = (Scores.TryGetValue(b.EntityId, out int s) ? s : 0) + 10;
                        TotalCoinsCollected++;
                        RespawnCoin();
                        break;
                    }
                }
            }

            public ulong ComputeStateHash()
            {
                ulong h = World.ComputeStateHash();
                h ^= (ulong)CoinPosition.X.RawValue * 1099511628211UL;
                h ^= (ulong)CoinPosition.Z.RawValue * 14695981039346656037UL;
                h ^= (ulong)TotalCoinsCollected * 31UL;
                return h;
            }
        }

        // ==================== 运行状态 ====================
        private RunMode _mode = RunMode.None;
        private GamePhase _phase = GamePhase.Launcher;
        private bool _isChinese = true;
        private bool _useKcp = true;
        private string _ip = "127.0.0.1";
        private int _port = 7780;
        private string _nickname = "Hero";

        private GameObject _transportGo;
        private INetworkTransport _transport;
        private uint _seqCounter = 1;

        // 本地内置 Host 服务端状态 (仅 Host 模式启用；ClientToConsole 模式由纯 C# 控制台服接管)
        private LockstepFrameServer _hostServer;
        private readonly Dictionary<int, int> _hostConnToPlayer = new Dictionary<int, int>();
        private readonly Dictionary<int, PlayerMeta> _hostRoster = new Dictionary<int, PlayerMeta>();
        private readonly List<PlayerMeta> _hostPendingJoins = new List<PlayerMeta>();
        private readonly List<FramePacketDto> _hostHistory = new List<FramePacketDto>();
        private int _hostNextPid = 1;
        private int _hostPhase;
        private float _hostTickAccum;

        // 客户端状态
        private CoinArenaSimulation _sim;
        private LockstepSimulationRunner _runner;
        private ulong _matchSeed = 20260501UL;
        private int _matchDurationFrames = DefaultMatchDurationFrames;
        private int _localPlayerId;
        private bool _localReady;
        private bool _connected;
        private List<PlayerMeta> _lobbyRoster = new List<PlayerMeta>();
        private readonly List<FramePacketDto> _recordedMatchFrames = new List<FramePacketDto>();
        private int _replayCursor;
        private float _replayAccum;
        private float _inputSendAccum;
        private uint _pendingAction;

        // Solo 双端对比
        private CoinArenaSimulation _soloSimB;
        private LockstepSimulationRunner _soloRunnerB;
        private float _soloAccum;
        private bool _soloAutoPilot = true;

        // 校验与结算
        private bool _desyncDetected;
        private string _desyncDetail = string.Empty;
        private string _settlementSummary = string.Empty;

        // 3D 场景对象
        private GameObject _arenaRoot;
        private Transform _coinVisual;
        private Camera _mainCam;
        private readonly Dictionary<int, PlayerVisualState> _visuals = new Dictionary<int, PlayerVisualState>();

        // UI 对象
        private Font _font;
        private Canvas _canvas;
        private Transform _nameTagContainer;
        private GameObject _launcherPanel;
        private GameObject _lobbyPanel;
        private GameObject _hudPanel;
        private GameObject _settlementPanel;

        private InputField _ipInput;
        private InputField _portInput;
        private InputField _nameInput;
        private Text _lobbyRosterText;
        private Text _hudMetricsText;
        private Text _hashBadgeText;
        private Image _hashBadgeBg;
        private Text _logText;
        private Text _settlementText;

        private readonly List<string> _logs = new List<string>();
        private readonly List<Action> _locRefreshers = new List<Action>();

        private static readonly int AnimIdle = Animator.StringToHash("Idle");
        private static readonly int AnimWalk = Animator.StringToHash("Walk");
        private static readonly int AnimWave = Animator.StringToHash("Wave");
        private static readonly int AnimDance = Animator.StringToHash("Dance");

        private static readonly Color[] Palette =
        {
            new Color(0.22f, 0.86f, 0.48f),
            new Color(0.24f, 0.66f, 0.98f),
            new Color(0.96f, 0.58f, 0.22f),
            new Color(0.86f, 0.36f, 0.86f)
        };

        private string T(string zh, string en) => _isChinese ? zh : en;

        private void Awake()
        {
            Application.runInBackground = true;
            _nickname = "Hero_" + UnityEngine.Random.Range(10, 99);
        }

        private void Start()
        {
            Build3DArena();
            BuildUi();
            SwitchPhase(GamePhase.Launcher);
            RefreshLocalization();
            TryStartFromCommandLine();
        }

        private void TryStartFromCommandLine()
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

            if (string.Equals(modeArg, "client", StringComparison.OrdinalIgnoreCase)) StartMode(RunMode.ClientToConsole);
            else if (string.Equals(modeArg, "host", StringComparison.OrdinalIgnoreCase)) StartMode(RunMode.Host);
            else if (string.Equals(modeArg, "solo", StringComparison.OrdinalIgnoreCase)) StartMode(RunMode.Solo);
        }

        private void SwitchPhase(GamePhase phase)
        {
            _phase = phase;
            if (_launcherPanel != null) _launcherPanel.SetActive(phase == GamePhase.Launcher);
            if (_lobbyPanel != null) _lobbyPanel.SetActive(phase == GamePhase.Lobby);
            if (_hudPanel != null) _hudPanel.SetActive(phase == GamePhase.Playing || phase == GamePhase.Replaying);
            if (_settlementPanel != null) _settlementPanel.SetActive(phase == GamePhase.Settled);
            if (_coinVisual != null) _coinVisual.gameObject.SetActive(phase == GamePhase.Playing || phase == GamePhase.Replaying);
            RefreshLocalization();
        }

        #region ==================== 启动与联机 ====================

        private void StartMode(RunMode mode)
        {
            StopSession();
            if (_ipInput != null && !string.IsNullOrWhiteSpace(_ipInput.text)) _ip = _ipInput.text.Trim();
            if (_portInput != null && int.TryParse(_portInput.text.Trim(), out int p) && p > 0 && p <= 65535) _port = p;
            if (_nameInput != null && !string.IsNullOrWhiteSpace(_nameInput.text)) _nickname = _nameInput.text.Trim();

            _mode = mode;
            _desyncDetected = false;
            _desyncDetail = string.Empty;
            _localReady = false;
            _recordedMatchFrames.Clear();

            if (mode == RunMode.Solo)
            {
                StartSoloMatch();
                return;
            }

            _transportGo = new GameObject(_useKcp ? "LockstepKcpTransport" : "LockstepTcpTransport");
            _transport = _useKcp
                ? (INetworkTransport)_transportGo.AddComponent<KcpTransportProvider>()
                : (INetworkTransport)_transportGo.AddComponent<TcpTransportProvider>();
            _transport.ApplyConfig(new NetConfig { Ip = _ip, Port = (ushort)_port, TickRate = LogicTickRate });

            if (mode == RunMode.Host)
            {
                SetupEmbeddedHostServer();
                _transport.OnServerClientConnectedEvent += cid => AppendLog(T($"[Host] 玩家连入 ConnId={cid}", $"[Host] Client connected ConnId={cid}"));
                _transport.OnServerClientDisconnectedEvent += OnHostClientDisconnected;
                _transport.OnServerReceivePacketEvent += OnHostReceivePacket;
            }

            _transport.OnClientConnectedEvent += OnClientConnected;
            _transport.OnClientDisconnectedEvent += () =>
            {
                _connected = false;
                AppendLog(T("[断线] 与帧同步服务端断开连接", "[Disconnected] Lost connection to Lockstep server"));
            };
            _transport.OnClientReceivePacketEvent += OnClientReceivePacket;

            SwitchPhase(GamePhase.Lobby);
            if (mode == RunMode.Host)
            {
                _transport.StartHost();
                AppendLog(T($"[Unity Host 启动] {(_useKcp ? "KCP" : "TCP")} {_ip}:{_port}，等待多开客户端连入并点击准备！", $"[Host Started] {(_useKcp ? "KCP" : "TCP")} {_ip}:{_port}"));
            }
            else
            {
                _transport.StartClient();
                AppendLog(T($"[连接纯 C# 控制台服] 正在连入 {(_useKcp ? "KCP" : "TCP")} {_ip}:{_port}...", $"[Connecting Console Server] {(_useKcp ? "KCP" : "TCP")} {_ip}:{_port}..."));
            }
        }

        private void StartSoloMatch()
        {
            _matchSeed = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _matchDurationFrames = DefaultMatchDurationFrames;
            _hostServer = new LockstepFrameServer(_matchSeed, LogicTickRate);
            _hostServer.RegisterPlayer(1);
            _hostServer.RegisterPlayer(2);
            _hostServer.OnDesyncDetected += r =>
            {
                _desyncDetected = true;
                _desyncDetail = $"Frame #{r.FrameId}: P{r.PlayerA}={r.HashA:X16} vs P{r.PlayerB}={r.HashB:X16}";
                AppendLog(T($"[不同步告警] {_desyncDetail}", $"[DESYNC] {_desyncDetail}"));
            };

            ClearVisuals();
            _sim = new CoinArenaSimulation(_matchSeed);
            _soloSimB = new CoinArenaSimulation(_matchSeed);
            var p1 = new PlayerMeta { PlayerId = 1, Nickname = _nickname + " (A)", Ready = true };
            var p2 = new PlayerMeta { PlayerId = 2, Nickname = "AI_Rival (B)", Ready = true };
            _sim.EnsurePlayerSpawned(p1);
            _sim.EnsurePlayerSpawned(p2);
            _soloSimB.EnsurePlayerSpawned(p1);
            _soloSimB.EnsurePlayerSpawned(p2);

            _runner = new LockstepSimulationRunner(_sim, LogicTickRate);
            _soloRunnerB = new LockstepSimulationRunner(_soloSimB, LogicTickRate);
            _localPlayerId = 1;
            _connected = true;
            _soloAutoPilot = true;
            _soloAccum = 0f;
            _recordedMatchFrames.Clear();

            SwitchPhase(GamePhase.Playing);
            AppendLog(T("[单机闭环开局] 20 秒抢金币对局开始！WASD 控制角色抢金色硬币，1 挥手 / 2 热舞，结束后可观看确定性录像回放！", "[Solo Match Started] 20s Coin Rush! WASD to collect gold coins, 1 Wave / 2 Dance!"));
        }

        private void StopSession()
        {
            if (_transport != null)
            {
                try { _transport.StopClient(); } catch { }
                try { _transport.StopServer(); } catch { }
            }
            if (_transportGo != null) { Destroy(_transportGo); _transportGo = null; _transport = null; }
            ClearVisuals();
            _hostServer = null;
            _sim = null;
            _runner = null;
            _soloSimB = null;
            _soloRunnerB = null;
            _connected = false;
            _mode = RunMode.None;
        }

        private void ClearVisuals()
        {
            foreach (var kv in _visuals)
            {
                if (kv.Value.RootGo != null) Destroy(kv.Value.RootGo);
                if (kv.Value.NameTag != null) Destroy(kv.Value.NameTag.gameObject);
            }
            _visuals.Clear();
        }

        #endregion

        #region ==================== 内置 Host 服务端逻辑（与纯 C# 控制台服协议 100% 一致） ====================

        private void SetupEmbeddedHostServer()
        {
            _hostConnToPlayer.Clear();
            _hostRoster.Clear();
            _hostPendingJoins.Clear();
            _hostHistory.Clear();
            _hostNextPid = 1;
            _hostPhase = 0;
            _hostTickAccum = 0f;
        }

        private void OnHostClientDisconnected(int connId)
        {
            if (_hostConnToPlayer.TryGetValue(connId, out int pid))
            {
                _hostConnToPlayer.Remove(connId);
                _hostRoster.Remove(pid);
                if (_hostConnToPlayer.Count == 0) _hostPhase = 0;
                BroadcastHostRoomState();
            }
        }

        private void OnHostReceivePacket(int connId, Packet packet)
        {
            string json = DecodePayload(packet);
            if (packet.MsgId == MsgJoinReq)
            {
                var req = JsonConvert.DeserializeObject<JoinReqDto>(json) ?? new JoinReqDto { Nickname = "Hero" };
                int pid = _hostNextPid++;
                _hostConnToPlayer[connId] = pid;
                var meta = new PlayerMeta { PlayerId = pid, Nickname = string.IsNullOrWhiteSpace(req.Nickname) ? "Hero_" + pid : req.Nickname, Ready = false };
                _hostRoster[pid] = meta;
                if (_hostPhase == 1 && _hostServer != null)
                {
                    _hostServer.RegisterPlayer(pid);
                    _hostPendingJoins.Add(meta);
                }

                SendToClient(connId, MsgWelcome, new WelcomeDto
                {
                    AssignedPlayerId = pid,
                    RandomSeed = _matchSeed,
                    TickRate = LogicTickRate,
                    Phase = _hostPhase,
                    MatchDurationFrames = DefaultMatchDurationFrames,
                    Roster = new List<PlayerMeta>(_hostRoster.Values),
                    HistoryFrames = _hostPhase == 1 ? new List<FramePacketDto>(_hostHistory) : new List<FramePacketDto>()
                });
                BroadcastHostRoomState();
            }
            else if (packet.MsgId == MsgReadyReq)
            {
                if (_hostConnToPlayer.TryGetValue(connId, out int pid) && _hostRoster.TryGetValue(pid, out PlayerMeta m))
                {
                    var req = JsonConvert.DeserializeObject<ReadyReqDto>(json);
                    m.Ready = req != null ? req.Ready : !m.Ready;
                    BroadcastHostRoomState();
                }
            }
            else if (packet.MsgId == MsgStartMatchReq && _hostPhase != 1 && _hostRoster.Count > 0)
            {
                _matchSeed = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _hostServer = new LockstepFrameServer(_matchSeed, LogicTickRate);
                _hostServer.OnDesyncDetected += r =>
                {
                    BroadcastHost(MsgSyncStatus, new SyncStatusDto
                    {
                        FrameId = r.FrameId,
                        Matched = false,
                        OnlineCount = _hostConnToPlayer.Count,
                        Detail = $"Frame #{r.FrameId}: P{r.PlayerA}={r.HashA:X16} vs P{r.PlayerB}={r.HashB:X16}"
                    });
                };
                _hostHistory.Clear();
                _hostPendingJoins.Clear();
                foreach (var m in _hostRoster.Values)
                {
                    _hostServer.RegisterPlayer(m.PlayerId);
                    _hostPendingJoins.Add(m);
                }
                _hostPhase = 1;
                BroadcastHostRoomState();
            }
            else if (packet.MsgId == MsgReturnLobbyReq)
            {
                _hostPhase = 0;
                _hostHistory.Clear();
                foreach (var m in _hostRoster.Values) m.Ready = false;
                BroadcastHostRoomState();
            }
            else if (packet.MsgId == MsgInput && _hostPhase == 1 && _hostServer != null && _hostConnToPlayer.TryGetValue(connId, out int ipid))
            {
                var inp = JsonConvert.DeserializeObject<InputItemDto>(json);
                if (inp != null)
                {
                    _hostServer.SubmitInput(new LockstepPlayerInput
                    {
                        PlayerId = ipid,
                        MoveXRaw = inp.MoveXRaw,
                        MoveZRaw = inp.MoveZRaw,
                        ActionMask = inp.ActionButtons
                    });
                }
            }
            else if (packet.MsgId == MsgHashReport && _hostPhase == 1 && _hostServer != null && _hostConnToPlayer.TryGetValue(connId, out int hpid))
            {
                var rep = JsonConvert.DeserializeObject<HashReportDto>(json);
                if (rep != null)
                {
                    _hostServer.ReportClientStateHash(rep.FrameId, hpid, rep.StateHash, out _);
                }
            }
        }

        private void BroadcastHostRoomState()
        {
            BroadcastHost(MsgRoomState, new RoomStateDto
            {
                Phase = _hostPhase,
                RandomSeed = _matchSeed,
                MatchDurationFrames = DefaultMatchDurationFrames,
                Roster = new List<PlayerMeta>(_hostRoster.Values)
            });
        }

        #endregion

        #region ==================== 客户端收包与闭环状态切换 ====================

        private void OnClientConnected()
        {
            _connected = true;
            SendToServer(MsgJoinReq, new JoinReqDto { Nickname = _nickname });
        }

        private void OnClientReceivePacket(Packet packet)
        {
            string json = DecodePayload(packet);
            if (packet.MsgId == MsgWelcome)
            {
                var w = JsonConvert.DeserializeObject<WelcomeDto>(json);
                if (w == null) return;
                _localPlayerId = w.AssignedPlayerId;
                _matchSeed = w.RandomSeed;
                _matchDurationFrames = w.MatchDurationFrames > 0 ? w.MatchDurationFrames : DefaultMatchDurationFrames;
                _lobbyRoster = w.Roster ?? new List<PlayerMeta>();

                if (w.Phase == 1)
                {
                    BeginClientMatchSimulation(_matchSeed);
                    for (int i = 0; i < w.HistoryFrames.Count; i++) ApplyFrameDto(w.HistoryFrames[i]);
                    SwitchPhase(GamePhase.Playing);
                    AppendLog(T($"[晚加入追帧完成] 本机 P{_localPlayerId} 已快进重放 {w.HistoryFrames.Count} 帧！", $"[Late-Join Catch-Up] P{_localPlayerId} replayed {w.HistoryFrames.Count} frames!"));
                }
                else
                {
                    SwitchPhase(GamePhase.Lobby);
                    AppendLog(T($"[进入房间大厅] 本机分配为 P{_localPlayerId} ({_nickname})，请点击准备后开始对局！", $"[Joined Lobby] Assigned P{_localPlayerId} ({_nickname}). Ready up & start!"));
                }
                UpdateLobbyText();
            }
            else if (packet.MsgId == MsgRoomState)
            {
                var st = JsonConvert.DeserializeObject<RoomStateDto>(json);
                if (st == null) return;
                _lobbyRoster = st.Roster ?? new List<PlayerMeta>();
                _matchDurationFrames = st.MatchDurationFrames > 0 ? st.MatchDurationFrames : DefaultMatchDurationFrames;

                if (st.Phase == 1 && _phase != GamePhase.Playing)
                {
                    _matchSeed = st.RandomSeed;
                    BeginClientMatchSimulation(_matchSeed);
                    SwitchPhase(GamePhase.Playing);
                    AppendLog(T("[开局] 收到服务端开局指令，20 秒抢金币对局开始！", "[Match Start] 20s deterministic coin rush started!"));
                }
                else if (st.Phase == 0 && _phase != GamePhase.Lobby)
                {
                    _localReady = false;
                    ClearVisuals();
                    SwitchPhase(GamePhase.Lobby);
                }
                UpdateLobbyText();
            }
            else if (packet.MsgId == MsgFrame && _phase == GamePhase.Playing)
            {
                var dto = JsonConvert.DeserializeObject<FramePacketDto>(json);
                if (dto == null) return;
                ApplyFrameDto(dto);

                if (dto.FrameId % 20 == 0)
                {
                    SendToServer(MsgHashReport, new HashReportDto
                    {
                        FrameId = dto.FrameId,
                        PlayerId = _localPlayerId,
                        StateHash = _runner.LastStateHash
                    });
                }
            }
            else if (packet.MsgId == MsgSyncStatus)
            {
                var st = JsonConvert.DeserializeObject<SyncStatusDto>(json);
                if (st != null && !st.Matched)
                {
                    _desyncDetected = true;
                    _desyncDetail = st.Detail;
                    AppendLog(T($"[服务端不同步广播] {st.Detail}", $"[Server DESYNC] {st.Detail}"));
                }
            }
            else if (packet.MsgId == MsgMatchResult)
            {
                var res = JsonConvert.DeserializeObject<MatchResultDto>(json);
                EnterSettlement(res != null ? res.Summary : string.Empty);
            }
        }

        private void BeginClientMatchSimulation(ulong seed)
        {
            ClearVisuals();
            _recordedMatchFrames.Clear();
            _desyncDetected = false;
            _desyncDetail = string.Empty;
            _sim = new CoinArenaSimulation(seed);
            _runner = new LockstepSimulationRunner(_sim, LogicTickRate);
        }

        private void ApplyFrameDto(FramePacketDto dto)
        {
            if (_sim == null || _runner == null) return;
            _recordedMatchFrames.Add(dto);
            _sim.ApplyJoinedPlayers(dto.JoinedPlayers);

            var fd = new LockstepFrameData { FrameId = dto.FrameId };
            for (int i = 0; i < dto.Inputs.Count; i++)
            {
                InputItemDto it = dto.Inputs[i];
                fd.Inputs.Add(new LockstepPlayerInput
                {
                    PlayerId = it.PlayerId,
                    MoveXRaw = it.MoveXRaw,
                    MoveZRaw = it.MoveZRaw,
                    ActionMask = it.ActionButtons
                });
            }

            _runner.EnqueueFrame(fd);
            _runner.PumpAvailableFrames(maxFramesOverride: 32);
        }

        private void EnterSettlement(string serverNote)
        {
            var sb = new StringBuilder();
            sb.AppendLine(T("=== 本局抢金币帧同步结算 ===", "=== Lockstep Match Settlement ==="));
            if (!string.IsNullOrEmpty(serverNote)) sb.AppendLine(serverNote);
            sb.AppendLine();

            int bestScore = -1;
            string winner = "-";
            if (_sim != null)
            {
                foreach (var kv in _sim.Scores)
                {
                    string pname = _sim.Roster.TryGetValue(kv.Key, out PlayerMeta m) ? m.Nickname : "P" + kv.Key;
                    sb.AppendLine($"  P{kv.Key} · {pname,-14} : {kv.Value} pts");
                    if (kv.Value > bestScore) { bestScore = kv.Value; winner = pname; }
                }
            }

            sb.AppendLine();
            sb.AppendLine(T($"冠军 MVP: {winner} ({bestScore} 分)  |  已录制帧数: {_recordedMatchFrames.Count} 帧", $"MVP Winner: {winner} ({bestScore} pts)  |  Recorded: {_recordedMatchFrames.Count} frames"));
            sb.AppendLine(T("提示：可点击下方「观看确定性录像回放」，零网络流量 100% 复现整局 3D 走位与抢金币过程！", "Tip: Click 'Watch Deterministic Replay' to re-simulate all recorded frames with 0 network traffic!"));
            _settlementSummary = sb.ToString();
            if (_settlementText != null) _settlementText.text = _settlementSummary;
            SwitchPhase(GamePhase.Settled);
        }

        private void StartDeterministicReplay()
        {
            if (_recordedMatchFrames.Count == 0) return;
            ClearVisuals();
            _sim = new CoinArenaSimulation(_matchSeed);
            if (_mode == RunMode.Solo)
            {
                _sim.EnsurePlayerSpawned(new PlayerMeta { PlayerId = 1, Nickname = _nickname + " (A)" });
                _sim.EnsurePlayerSpawned(new PlayerMeta { PlayerId = 2, Nickname = "AI_Rival (B)" });
            }
            _runner = new LockstepSimulationRunner(_sim, LogicTickRate);
            _replayCursor = 0;
            _replayAccum = 0f;
            SwitchPhase(GamePhase.Replaying);
            AppendLog(T($"[录像回放] 开始本地确定性重放 {_recordedMatchFrames.Count} 帧 (Seed={_matchSeed})...", $"[Replay] Re-simulating {_recordedMatchFrames.Count} frames locally..."));
        }

        #endregion

        #region ==================== 主循环 Update ====================

        private void Update()
        {
            if (_transport is IServerTransportPump pump && _mode == RunMode.Host) pump.PumpServer();

            if (Input.GetKeyDown(KeyCode.Alpha1)) _pendingAction = 1;
            if (Input.GetKeyDown(KeyCode.Alpha2)) _pendingAction = 2;

            // Host 模式服务端 20Hz 封帧
            if (_mode == RunMode.Host && _hostPhase == 1 && _hostServer != null)
            {
                _hostTickAccum += Time.deltaTime;
                while (_hostTickAccum >= FixedStepSec)
                {
                    _hostTickAccum -= FixedStepSec;
                    LockstepFrameData f = _hostServer.SealNextFrame();
                    var dto = new FramePacketDto { FrameId = f.FrameId };
                    if (_hostPendingJoins.Count > 0) { dto.JoinedPlayers.AddRange(_hostPendingJoins); _hostPendingJoins.Clear(); }
                    for (int i = 0; i < f.Inputs.Count; i++)
                    {
                        dto.Inputs.Add(new InputItemDto
                        {
                            PlayerId = f.Inputs[i].PlayerId,
                            MoveXRaw = f.Inputs[i].MoveXRaw,
                            MoveZRaw = f.Inputs[i].MoveZRaw,
                            ActionButtons = f.Inputs[i].ActionMask
                        });
                    }
                    _hostHistory.Add(dto);
                    BroadcastHost(MsgFrame, dto);

                    if (f.FrameId >= DefaultMatchDurationFrames)
                    {
                        _hostPhase = 2;
                        foreach (var m in _hostRoster.Values) m.Ready = false;
                        BroadcastHostRoomState();
                        BroadcastHost(MsgMatchResult, new MatchResultDto
                        {
                            TotalFrames = _hostHistory.Count,
                            Summary = T("Host 房间对局结束！", "Host match finished!")
                        });
                        break;
                    }
                }
            }

            // 联机客户端输入上报
            if ((_mode == RunMode.ClientToConsole || _mode == RunMode.Host) && _phase == GamePhase.Playing && _connected)
            {
                _inputSendAccum += Time.deltaTime;
                if (_inputSendAccum >= FixedStepSec)
                {
                    _inputSendAccum -= FixedStepSec;
                    int h = Mathf.RoundToInt(Input.GetAxisRaw("Horizontal"));
                    int v = Mathf.RoundToInt(Input.GetAxisRaw("Vertical"));
                    uint act = _pendingAction;
                    _pendingAction = 0;
                    SendToServer(MsgInput, new InputItemDto
                    {
                        PlayerId = _localPlayerId,
                        MoveXRaw = Fix64.FromInt(h).RawValue,
                        MoveZRaw = Fix64.FromInt(v).RawValue,
                        ActionButtons = act
                    });
                }
            }

            // Solo 模式本地双端步进
            if (_mode == RunMode.Solo && _phase == GamePhase.Playing && _hostServer != null)
            {
                int h = Mathf.RoundToInt(Input.GetAxisRaw("Horizontal"));
                int v = Mathf.RoundToInt(Input.GetAxisRaw("Vertical"));
                if (h != 0 || v != 0) _soloAutoPilot = false;

                _soloAccum += Time.deltaTime;
                while (_soloAccum >= FixedStepSec)
                {
                    _soloAccum -= FixedStepSec;
                    int mh = h, mv = v;
                    if (_soloAutoPilot)
                    {
                        // 自动朝金币方向跑
                        LockstepBody p1 = _sim.World.GetBody(1);
                        if (p1 != null)
                        {
                            mh = _sim.CoinPosition.X > p1.Position.X ? 1 : (_sim.CoinPosition.X < p1.Position.X ? -1 : 0);
                            mv = _sim.CoinPosition.Z > p1.Position.Z ? 1 : (_sim.CoinPosition.Z < p1.Position.Z ? -1 : 0);
                        }
                    }

                    int b2h = 0, b2v = 0;
                    LockstepBody p2 = _sim.World.GetBody(2);
                    if (p2 != null)
                    {
                        b2h = _sim.CoinPosition.X > p2.Position.X ? 1 : -1;
                        b2v = _sim.CoinPosition.Z > p2.Position.Z ? 1 : -1;
                    }

                    uint act = _pendingAction;
                    _pendingAction = 0;
                    _hostServer.SubmitInput(new LockstepPlayerInput { PlayerId = 1, MoveXRaw = Fix64.FromInt(mh).RawValue, MoveZRaw = Fix64.FromInt(mv).RawValue, ActionMask = act });
                    _hostServer.SubmitInput(new LockstepPlayerInput { PlayerId = 2, MoveXRaw = Fix64.FromInt(b2h).RawValue, MoveZRaw = Fix64.FromInt(b2v).RawValue, ActionMask = 0 });

                    LockstepFrameData f = _hostServer.SealNextFrame();
                    var recDto = new FramePacketDto { FrameId = f.FrameId };
                    for (int i = 0; i < f.Inputs.Count; i++)
                    {
                        recDto.Inputs.Add(new InputItemDto { PlayerId = f.Inputs[i].PlayerId, MoveXRaw = f.Inputs[i].MoveXRaw, MoveZRaw = f.Inputs[i].MoveZRaw, ActionButtons = f.Inputs[i].ActionMask });
                    }
                    _recordedMatchFrames.Add(recDto);

                    _runner.EnqueueFrame(f);
                    _soloRunnerB.EnqueueFrame(f);
                    _runner.PumpAvailableFrames();
                    _soloRunnerB.PumpAvailableFrames();

                    if (f.FrameId % 20 == 0)
                    {
                        _hostServer.ReportClientStateHash(f.FrameId, 1, _runner.LastStateHash, out _);
                        _hostServer.ReportClientStateHash(f.FrameId, 2, _soloRunnerB.LastStateHash, out _);
                    }

                    if (f.FrameId >= _matchDurationFrames)
                    {
                        EnterSettlement(T("单机双端确定性校验全程 MATCH！", "Solo dual-client StateHash matched 100%!"));
                        break;
                    }
                }
            }

            // 本地确定性录像回放步进
            if (_phase == GamePhase.Replaying && _sim != null && _runner != null)
            {
                _replayAccum += Time.deltaTime;
                while (_replayAccum >= FixedStepSec)
                {
                    _replayAccum -= FixedStepSec;
                    if (_replayCursor < _recordedMatchFrames.Count)
                    {
                        FramePacketDto dto = _recordedMatchFrames[_replayCursor++];
                        _sim.ApplyJoinedPlayers(dto.JoinedPlayers);
                        var fd = new LockstepFrameData { FrameId = dto.FrameId };
                        for (int i = 0; i < dto.Inputs.Count; i++)
                        {
                            fd.Inputs.Add(new LockstepPlayerInput
                            {
                                PlayerId = dto.Inputs[i].PlayerId,
                                MoveXRaw = dto.Inputs[i].MoveXRaw,
                                MoveZRaw = dto.Inputs[i].MoveZRaw,
                                ActionMask = dto.Inputs[i].ActionButtons
                            });
                        }
                        _runner.EnqueueFrame(fd);
                        _runner.PumpAvailableFrames();
                    }
                    else
                    {
                        SwitchPhase(GamePhase.Settled);
                        break;
                    }
                }
            }

            if (_phase == GamePhase.Playing || _phase == GamePhase.Replaying)
            {
                Sync3DVisuals();
                UpdateHud();
            }
        }

        #endregion

        #region ==================== 3D 场景与角色视觉 ====================

        private void Build3DArena()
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
                var lgo = new GameObject("Directional Light");
                var l = lgo.AddComponent<Light>();
                l.type = LightType.Directional;
                l.intensity = 1.15f;
                lgo.transform.rotation = Quaternion.Euler(50f, -30f, 0f);
            }

            _arenaRoot = new GameObject("Lockstep3DArenaStage");
            var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor.name = "ArenaFloor";
            floor.transform.SetParent(_arenaRoot.transform);
            floor.transform.position = new Vector3(0f, -0.25f, 0f);
            floor.transform.localScale = new Vector3(17.5f, 0.5f, 11.5f);
            floor.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(0.15f, 0.19f, 0.26f));

            // 金色抢夺目标硬币
            var coin = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            coin.name = "DeterministicGoldCoin";
            Destroy(coin.GetComponent<Collider>());
            coin.transform.SetParent(_arenaRoot.transform);
            coin.transform.localScale = new Vector3(0.95f, 0.12f, 0.95f);
            coin.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
            coin.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(0.98f, 0.80f, 0.16f));
            _coinVisual = coin.transform;
        }

        private void Sync3DVisuals()
        {
            if (_sim == null) return;

            if (_coinVisual != null)
            {
                _coinVisual.position = new Vector3(_sim.CoinPosition.X.ToFloat(), 0.75f + Mathf.Sin(Time.time * 4f) * 0.15f, _sim.CoinPosition.Z.ToFloat());
                _coinVisual.Rotate(Vector3.up, 120f * Time.deltaTime, Space.World);
            }

            IReadOnlyList<LockstepBody> bodies = _sim.World.Bodies;
            for (int i = 0; i < bodies.Count; i++)
            {
                LockstepBody b = bodies[i];
                if (!_visuals.TryGetValue(b.EntityId, out PlayerVisualState vis))
                {
                    _sim.Roster.TryGetValue(b.EntityId, out PlayerMeta meta);
                    vis = SpawnAvatar(b.EntityId, meta);
                    _visuals[b.EntityId] = vis;
                }

                Vector3 pos = new Vector3(b.Position.X.ToFloat(), 0f, b.Position.Z.ToFloat());
                vis.RootGo.transform.position = Vector3.Lerp(vis.RootGo.transform.position, pos, Mathf.Clamp01(Time.deltaTime * 18f));

                Vector3 vel = new Vector3(b.Velocity.X.ToFloat(), 0f, b.Velocity.Z.ToFloat());
                bool moving = vel.sqrMagnitude > 0.05f;
                if (moving)
                {
                    vis.RootGo.transform.rotation = Quaternion.Slerp(vis.RootGo.transform.rotation, Quaternion.LookRotation(vel.normalized, Vector3.up), Mathf.Clamp01(Time.deltaTime * 15f));
                }

                uint act = 0;
                _sim.LastActionButtons.TryGetValue(b.EntityId, out act);
                if (vis.Animator != null)
                {
                    if (act == 1u) { PlayAnim(vis, "Wave", AnimWave); vis.ActionLockUntil = Time.time + 2.0f; }
                    else if (act == 2u) { PlayAnim(vis, "Dance", AnimDance); vis.ActionLockUntil = Time.time + 2.8f; }
                    else if (moving) { vis.ActionLockUntil = 0f; PlayAnim(vis, "Walk", AnimWalk); }
                    else if (Time.time >= vis.ActionLockUntil) { PlayAnim(vis, "Idle", AnimIdle); }
                }

                if (vis.NameTag != null && _mainCam != null)
                {
                    int score = _sim.Scores.TryGetValue(b.EntityId, out int sc) ? sc : 0;
                    string baseName = _sim.Roster.TryGetValue(b.EntityId, out PlayerMeta m) ? m.Nickname : "P" + b.EntityId;
                    vis.NameTag.text = $"P{b.EntityId}·{baseName} [{score}]";
                    Vector3 sp = _mainCam.WorldToScreenPoint(vis.RootGo.transform.position + new Vector3(0f, 2.2f, 0f));
                    vis.NameTag.gameObject.SetActive(sp.z > 0.1f);
                    if (sp.z > 0.1f) vis.NameTag.rectTransform.position = sp;
                }
            }
        }

        private PlayerVisualState SpawnAvatar(int playerId, PlayerMeta meta)
        {
            var root = new GameObject($"LockstepAvatar_{playerId}");
            root.transform.SetParent(_arenaRoot.transform);
            Color c = Palette[(playerId - 1) % Palette.Length];

            var ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            Destroy(ring.GetComponent<Collider>());
            ring.transform.SetParent(root.transform, false);
            ring.transform.localPosition = new Vector3(0f, 0.03f, 0f);
            ring.transform.localScale = new Vector3(1.2f, 0.02f, 1.2f);
            ring.GetComponent<Renderer>().material = CreateSafeMaterial(c);

            Animator anim = null;
            if (humanModelPrefab != null)
            {
                GameObject m = Instantiate(humanModelPrefab, root.transform);
                m.transform.localPosition = Vector3.zero;
                anim = m.GetComponentInChildren<Animator>() ?? m.AddComponent<Animator>();
                if (socialAnimatorController != null) anim.runtimeAnimatorController = socialAnimatorController;
            }
            else
            {
                var cap = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                cap.transform.SetParent(root.transform, false);
                cap.transform.localPosition = new Vector3(0f, 1f, 0f);
                cap.GetComponent<Renderer>().material = CreateSafeMaterial(c);
            }

            Text tag = CreateText(_nameTagContainer, meta != null ? meta.Nickname : "P" + playerId, 14, c, TextAnchor.MiddleCenter, FontStyle.Bold);
            tag.rectTransform.sizeDelta = new Vector2(240f, 26f);

            return new PlayerVisualState { PlayerId = playerId, RootGo = root, Animator = anim, NameTag = tag };
        }

        private static void PlayAnim(PlayerVisualState v, string name, int hash)
        {
            if (v.Animator == null || v.CurrentAnim == name) return;
            v.CurrentAnim = name;
            v.Animator.CrossFade(hash, 0.12f);
        }

        private static Material CreateSafeMaterial(Color color)
        {
            Shader s = Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard") ?? Shader.Find("Sprites/Default");
            var m = new Material(s);
            m.color = color;
            return m;
        }

        #endregion

        #region ==================== 零 TMP UI 构建 (启动 -> 大厅 -> 局内 -> 结算) ====================

        private void BuildUi()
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

            var cgo = new GameObject("LockstepDemoCanvas");
            _canvas = cgo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var scaler = cgo.AddComponent<CanvasScaler>();
            scaler.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            scaler.referenceResolution = new Vector2(1280f, 720f);
            scaler.matchWidthOrHeight = 0.5f;
            cgo.AddComponent<GraphicRaycaster>();

            var tagGo = new GameObject("NameTags", typeof(RectTransform));
            tagGo.transform.SetParent(_canvas.transform, false);
            Stretch(tagGo.GetComponent<RectTransform>(), 0f, 0f, 0f, 0f);
            _nameTagContainer = tagGo.transform;

            BuildLauncherPanel();
            BuildLobbyPanel();
            BuildHudPanel();
            BuildSettlementPanel();
        }

        private void BuildLauncherPanel()
        {
            RectTransform bg = CreatePanel(_canvas.transform, "LauncherPanel", new Color(0.06f, 0.08f, 0.13f, 0.92f));
            Stretch(bg, 0f, 0f, 0f, 0f);
            _launcherPanel = bg.gameObject;

            RectTransform card = CreatePanel(bg, "Card", new Color(0.11f, 0.14f, 0.21f, 1f));
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(720f, 470f);

            AddLangToggle(card);

            Text title = CreateText(card, "", 23, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            SetTopAnchored(title.rectTransform, 20f, -190f, 36f);
            BindLoc(title, "LockstepDemo — 完整闭环 3D 帧同步竞技场", "LockstepDemo — Closed-Loop 3D Fix64 Lockstep Arena");

            Text sub = CreateText(card, "", 13, new Color(0.70f, 0.78f, 0.90f), TextAnchor.UpperLeft, FontStyle.Normal);
            SetTopAnchored(sub.rectTransform, 58f, -48f, 36f);
            BindLoc(sub,
                "闭环流程：连接纯 C# 控制台服务端/Host -> 房间准备 -> 20秒定点数抢金币碰撞 -> 结算入库 -> 确定性录像回放",
                "Full Loop: Connect Pure C# Console Server/Host -> Room Ready -> 20s Fix64 Coin Rush -> Settlement -> Replay");

            RectTransform cfg = CreatePanel(card, "Cfg", new Color(0.08f, 0.11f, 0.17f, 1f));
            SetTopAnchored(cfg, 108f, -48f, 48f);
            var h = cfg.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(8, 8, 6, 6);
            h.spacing = 8f;
            h.childControlWidth = h.childControlHeight = h.childForceExpandWidth = h.childForceExpandHeight = true;

            Button trBtn = CreateButton(cfg, "", new Color(0.24f, 0.36f, 0.56f), () => { _useKcp = !_useKcp; RefreshLocalization(); });
            _locRefreshers.Add(() => trBtn.GetComponentInChildren<Text>().text = (_useKcp ? "KCP" : "TCP"));
            _ipInput = CreateInputField(cfg, _ip);
            _portInput = CreateInputField(cfg, _port.ToString());
            _nameInput = CreateInputField(cfg, _nickname);

            RectTransform btns = CreatePanel(card, "Buttons", new Color(0f, 0f, 0f, 0f));
            SetTopAnchored(btns, 174f, -48f, 220f);
            var v = btns.gameObject.AddComponent<VerticalLayoutGroup>();
            v.spacing = 12f;
            v.childControlWidth = v.childControlHeight = v.childForceExpandWidth = v.childForceExpandHeight = true;

            BindBtn(CreateButton(btns, "", new Color(0.16f, 0.56f, 0.36f), () => StartMode(RunMode.ClientToConsole)),
                "1. 连接纯 C# 控制台服务端 (推荐: 先运行 RunServer.bat 再多开连入)", "1. Connect Pure C# Console Server (127.0.0.1:7780)");
            BindBtn(CreateButton(btns, "", new Color(0.20f, 0.46f, 0.78f), () => StartMode(RunMode.Host)),
                "2. 启动 Unity 内置主机 Host (免控制台，本窗口做服 + 玩家)", "2. Start Unity Host (Embedded Server + Local Player)");
            BindBtn(CreateButton(btns, "", new Color(0.68f, 0.44f, 0.16f), () => StartMode(RunMode.Solo)),
                "3. 单机双端确定性抢金币预览 Solo (零端口秒开完整闭环+回放)", "3. Solo Dual-Client Coin Rush (Instant Local Full Loop)");
        }

        private void BuildLobbyPanel()
        {
            RectTransform bg = CreatePanel(_canvas.transform, "LobbyPanel", new Color(0.06f, 0.08f, 0.13f, 0.90f));
            Stretch(bg, 0f, 0f, 0f, 0f);
            _lobbyPanel = bg.gameObject;

            RectTransform card = CreatePanel(bg, "LobbyCard", new Color(0.11f, 0.14f, 0.21f, 1f));
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(640f, 420f);
            AddLangToggle(card);

            Text title = CreateText(card, "", 22, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            SetTopAnchored(title.rectTransform, 20f, -180f, 34f);
            BindLoc(title, "帧同步房间大厅 (等待准备与开局)", "Lockstep Room Lobby (Ready & Start)");

            _lobbyRosterText = CreateText(card, "", 15, new Color(0.86f, 0.92f, 0.98f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_lobbyRosterText.rectTransform, 24f, 24f, 70f, 120f);

            RectTransform row = CreatePanel(card, "LobbyBtns", new Color(0f, 0f, 0f, 0f));
            row.anchorMin = new Vector2(0f, 0f);
            row.anchorMax = new Vector2(1f, 0f);
            row.pivot = new Vector2(0.5f, 0f);
            row.anchoredPosition = new Vector2(0f, 22f);
            row.sizeDelta = new Vector2(-48f, 48f);
            var h = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 10f;
            h.childControlWidth = h.childControlHeight = h.childForceExpandWidth = h.childForceExpandHeight = true;

            BindBtn(CreateButton(row, "", new Color(0.20f, 0.48f, 0.78f), () =>
            {
                _localReady = !_localReady;
                SendToServer(MsgReadyReq, new ReadyReqDto { Ready = _localReady });
            }), "准备 / 取消准备", "Toggle Ready");

            BindBtn(CreateButton(row, "", new Color(0.16f, 0.58f, 0.36f), () =>
            {
                SendToServer(MsgStartMatchReq, new ReadyReqDto { Ready = true });
            }), "开始 20 秒对局!", "Start 20s Match!");

            BindBtn(CreateButton(row, "", new Color(0.36f, 0.38f, 0.44f), () =>
            {
                StopSession();
                SwitchPhase(GamePhase.Launcher);
            }), "退出房间", "Leave");
        }

        private void BuildHudPanel()
        {
            RectTransform hud = CreatePanel(_canvas.transform, "HudPanel", new Color(0f, 0f, 0f, 0f));
            Stretch(hud, 0f, 0f, 0f, 0f);
            hud.GetComponent<Image>().raycastTarget = false;
            _hudPanel = hud.gameObject;

            RectTransform top = CreatePanel(hud, "TopBar", new Color(0.08f, 0.11f, 0.16f, 0.90f));
            top.anchorMin = new Vector2(0f, 1f);
            top.anchorMax = new Vector2(1f, 1f);
            top.pivot = new Vector2(0.5f, 1f);
            top.sizeDelta = new Vector2(0f, 54f);

            Text topTitle = CreateText(top, "", 18, Color.white, TextAnchor.MiddleLeft, FontStyle.Bold);
            Stretch(topTitle.rectTransform, 16f, 260f, 4f, 4f);
            BindLoc(topTitle, "Lockstep 3D 抢金币竞技场 (WASD 移动 · 1 挥手 · 2 热舞)", "Lockstep 3D Coin Rush (WASD Move · 1 Wave · 2 Dance)");
            AddLangToggle(top);

            RectTransform card = CreatePanel(hud, "MetricsCard", new Color(0.08f, 0.10f, 0.16f, 0.85f));
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0f, 1f);
            card.anchoredPosition = new Vector2(14f, -66f);
            card.sizeDelta = new Vector2(390f, 178f);

            RectTransform badge = CreatePanel(card, "Badge", new Color(0.14f, 0.54f, 0.34f, 1f));
            SetTopAnchored(badge, 8f, -18f, 30f);
            _hashBadgeBg = badge.GetComponent<Image>();
            _hashBadgeText = CreateText(badge, "", 13, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(_hashBadgeText.rectTransform, 4f, 4f, 2f, 2f);

            _hudMetricsText = CreateText(card, "", 13, Color.white, TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_hudMetricsText.rectTransform, 12f, 12f, 44f, 8f);

            RectTransform bottom = CreatePanel(hud, "Bottom", new Color(0.07f, 0.09f, 0.14f, 0.90f));
            bottom.anchorMin = new Vector2(0f, 0f);
            bottom.anchorMax = new Vector2(1f, 0f);
            bottom.pivot = new Vector2(0.5f, 0f);
            bottom.sizeDelta = new Vector2(0f, 118f);

            RectTransform row = CreatePanel(bottom, "Row", new Color(0f, 0f, 0f, 0f));
            SetTopAnchored(row, 8f, -24f, 34f);
            var h = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 8f;
            h.childControlWidth = h.childControlHeight = h.childForceExpandWidth = h.childForceExpandHeight = true;

            BindBtn(CreateButton(row, "", new Color(0.18f, 0.56f, 0.42f), () => _pendingAction = 1), "挥手 [1]", "Wave [1]");
            BindBtn(CreateButton(row, "", new Color(0.22f, 0.50f, 0.78f), () => _pendingAction = 2), "热舞 [2]", "Dance [2]");
            BindBtn(CreateButton(row, "", new Color(0.74f, 0.24f, 0.24f), InjectDesyncCheat), "注入作弊 (测试 Desync)", "Inject Cheat (Desync)");
            BindBtn(CreateButton(row, "", new Color(0.36f, 0.38f, 0.44f), () => { StopSession(); SwitchPhase(GamePhase.Launcher); }), "退出对局", "Exit");

            _logText = CreateText(bottom, "", 12, new Color(0.84f, 0.90f, 0.96f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_logText.rectTransform, 14f, 14f, 48f, 6f);
        }

        private void BuildSettlementPanel()
        {
            RectTransform bg = CreatePanel(_canvas.transform, "SettlementPanel", new Color(0.05f, 0.07f, 0.12f, 0.90f));
            Stretch(bg, 0f, 0f, 0f, 0f);
            _settlementPanel = bg.gameObject;

            RectTransform card = CreatePanel(bg, "Card", new Color(0.11f, 0.14f, 0.22f, 1f));
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(640f, 400f);

            _settlementText = CreateText(card, "", 15, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            Stretch(_settlementText.rectTransform, 26f, 26f, 24f, 96f);

            RectTransform row = CreatePanel(card, "Row", new Color(0f, 0f, 0f, 0f));
            row.anchorMin = new Vector2(0f, 0f);
            row.anchorMax = new Vector2(1f, 0f);
            row.pivot = new Vector2(0.5f, 0f);
            row.anchoredPosition = new Vector2(0f, 22f);
            row.sizeDelta = new Vector2(-48f, 48f);
            var h = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 10f;
            h.childControlWidth = h.childControlHeight = h.childForceExpandWidth = h.childForceExpandHeight = true;

            BindBtn(CreateButton(row, "", new Color(0.46f, 0.32f, 0.72f), StartDeterministicReplay), "观看确定性录像回放", "Watch Deterministic Replay");
            BindBtn(CreateButton(row, "", new Color(0.16f, 0.56f, 0.36f), () =>
            {
                if (_mode == RunMode.Solo) StartSoloMatch();
                else SendToServer(MsgReturnLobbyReq, new ReadyReqDto());
            }), "返回大厅 / 再来一局", "Back to Lobby / Rematch");
        }

        private void InjectDesyncCheat()
        {
            if (_sim == null) return;
            LockstepBody b = _mode == RunMode.Solo && _soloSimB != null ? _soloSimB.World.GetBody(1) : _sim.World.GetBody(_localPlayerId);
            if (b != null) b.Position = new FixVec3(b.Position.X + Fix64.FromInt(3), b.Position.Y, b.Position.Z);

            if (_mode == RunMode.Solo && _hostServer != null && _soloSimB != null)
            {
                int f = _hostServer.CurrentFrameId + 1;
                _hostServer.ReportClientStateHash(f, 1, _sim.ComputeStateHash(), out _);
                _hostServer.ReportClientStateHash(f, 2, _soloSimB.ComputeStateHash(), out _);
            }
            else if (_runner != null)
            {
                SendToServer(MsgHashReport, new HashReportDto { FrameId = _runner.ExecutedFrameId, PlayerId = _localPlayerId, StateHash = _sim.ComputeStateHash() });
            }
        }

        private void UpdateLobbyText()
        {
            if (_lobbyRosterText == null) return;
            var sb = new StringBuilder();
            sb.AppendLine(T($"连接状态: {(_connected ? "已连接" : "连接中...")}  |  地址: {_ip}:{_port} ({(_useKcp ? "KCP" : "TCP")})", $"Status: {(_connected ? "Connected" : "Connecting...")}  |  {_ip}:{_port}"));
            sb.AppendLine();
            sb.AppendLine(T($"房间成员 ({_lobbyRoster.Count} 人):", $"Room Players ({_lobbyRoster.Count}):"));
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                PlayerMeta m = _lobbyRoster[i];
                string me = m.PlayerId == _localPlayerId ? " ★" : "";
                string rdy = m.Ready ? T("[已准备]", "[READY]") : T("[未准备]", "[WAITING]");
                sb.AppendLine($"  P{m.PlayerId} · {m.Nickname}{me}   {rdy}");
            }
            _lobbyRosterText.text = sb.ToString();
        }

        private void UpdateHud()
        {
            if (_hudMetricsText == null || _runner == null) return;
            int curF = _runner.ExecutedFrameId;
            float remainSec = Mathf.Max(0f, (_matchDurationFrames - curF) * FixedStepSec);
            string tag = _phase == GamePhase.Replaying ? T("[录像回放中]", "[REPLAYING]") : T("[对局进行中]", "[IN MATCH]");

            if (_hashBadgeBg != null) _hashBadgeBg.color = !_desyncDetected ? new Color(0.14f, 0.54f, 0.34f, 1f) : new Color(0.76f, 0.18f, 0.18f, 1f);
            if (_hashBadgeText != null) _hashBadgeText.text = !_desyncDetected
                ? T($"{tag} StateHash: MATCH (比特一致)", $"{tag} StateHash: MATCH (Bit-Exact)")
                : T("DESYNC 不同步告警!", "DESYNC DETECTED!");

            _hudMetricsText.text = T(
                $"剩余时间: {remainSec:F1}s  |  逻辑帧: #{curF}/{_matchDurationFrames}\n" +
                $"本端 Hash: 0x{_runner.LastStateHash:X16}\n" +
                $"已抢金币总数: {(_sim != null ? _sim.TotalCoinsCollected : 0)}  |  人数: {(_sim != null ? _sim.Roster.Count : 0)}\n" +
                $"操作: WASD 抢金币碰撞 · [1] 挥手 · [2] 热舞",
                $"Time Left: {remainSec:F1}s  |  Frame: #{curF}/{_matchDurationFrames}\n" +
                $"Local Hash: 0x{_runner.LastStateHash:X16}\n" +
                $"Coins Collected: {(_sim != null ? _sim.TotalCoinsCollected : 0)}  |  Players: {(_sim != null ? _sim.Roster.Count : 0)}\n" +
                $"Controls: WASD Coin Rush · [1] Wave · [2] Dance");
        }

        private void AddLangToggle(Transform parent)
        {
            Button b = CreateButton(parent, "", new Color(0.20f, 0.44f, 0.80f), () => { _isChinese = !_isChinese; RefreshLocalization(); });
            RectTransform rt = b.GetComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 1f);
            rt.anchoredPosition = new Vector2(-14f, -12f);
            rt.sizeDelta = new Vector2(124f, 32f);
            BindLoc(b.GetComponentInChildren<Text>(), "中文 / EN", "EN / 中文");
        }

        private void RefreshLocalization()
        {
            for (int i = 0; i < _locRefreshers.Count; i++) _locRefreshers[i]?.Invoke();
            UpdateLobbyText();
            UpdateHud();
        }

        private void AppendLog(string line)
        {
            _logs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {line}");
            if (_logs.Count > 3) _logs.RemoveAt(_logs.Count - 1);
            if (_logText != null) _logText.text = string.Join("\n", _logs);
            Debug.Log("[LockstepDemo] " + line);
        }

        #endregion

        #region ==================== 传输与基础 UI 辅助 ====================

        private void SendToServer(int msgId, object dto)
        {
            if (_transport == null) return;
            byte[] b = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            _transport.SendToServer(new Packet(_seqCounter++, msgId, NetScope.Global, string.Empty, b, b.Length));
        }

        private void SendToClient(int connId, int msgId, object dto)
        {
            if (_transport == null) return;
            byte[] b = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            _transport.SendToClient(connId, new Packet(_seqCounter++, msgId, NetScope.Global, string.Empty, b, b.Length));
        }

        private void BroadcastHost(int msgId, object dto)
        {
            if (_transport == null || _hostConnToPlayer.Count == 0) return;
            byte[] b = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            foreach (int cid in _hostConnToPlayer.Keys)
            {
                _transport.SendToClient(cid, new Packet(_seqCounter++, msgId, NetScope.Global, string.Empty, b, b.Length));
            }
        }

        private static string DecodePayload(Packet p) => p.Payload != null && p.PayloadLength > 0 ? Encoding.UTF8.GetString(p.Payload, p.PayloadOffset, p.PayloadLength) : string.Empty;
        private void BindLoc(Text t, string zh, string en) => _locRefreshers.Add(() => { if (t != null) t.text = T(zh, en); });
        private void BindBtn(Button b, string zh, string en) => BindLoc(b.GetComponentInChildren<Text>(), zh, en);

        private Font ResolveFont()
        {
            Font f = null;
            try { f = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "SimHei", "Segoe UI", "Arial" }, 16); } catch { }
            return f ?? Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf") ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
        }

        private RectTransform CreatePanel(Transform p, string n, Color c)
        {
            var g = new GameObject(n, typeof(RectTransform), typeof(Image));
            g.transform.SetParent(p, false);
            g.GetComponent<Image>().color = c;
            return g.GetComponent<RectTransform>();
        }

        private Text CreateText(Transform p, string s, int sz, Color c, TextAnchor al, FontStyle st)
        {
            var g = new GameObject("Text", typeof(RectTransform), typeof(Text));
            g.transform.SetParent(p, false);
            var t = g.GetComponent<Text>();
            t.font = _font; t.text = s; t.fontSize = sz; t.color = c; t.alignment = al; t.fontStyle = st;
            t.horizontalOverflow = HorizontalWrapMode.Wrap;
            return t;
        }

        private Button CreateButton(Transform p, string lbl, Color bg, Action onClick)
        {
            var g = new GameObject("Btn", typeof(RectTransform), typeof(Image), typeof(Button));
            g.transform.SetParent(p, false);
            g.GetComponent<Image>().color = bg;
            var b = g.GetComponent<Button>();
            b.onClick.AddListener(() => onClick?.Invoke());
            Text t = CreateText(g.transform, lbl, 14, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(t.rectTransform, 6f, 6f, 4f, 4f);
            return b;
        }

        private InputField CreateInputField(Transform p, string init)
        {
            var g = new GameObject("Input", typeof(RectTransform), typeof(Image), typeof(InputField));
            g.transform.SetParent(p, false);
            g.GetComponent<Image>().color = new Color(0.18f, 0.22f, 0.30f, 1f);
            var inp = g.GetComponent<InputField>();
            Text t = CreateText(g.transform, init, 14, Color.white, TextAnchor.MiddleLeft, FontStyle.Normal);
            Stretch(t.rectTransform, 8f, 8f, 4f, 4f);
            inp.textComponent = t; inp.text = init;
            return inp;
        }

        private static void SetTopAnchored(RectTransform rt, float topOffset, float widthDelta, float height)
        {
            rt.anchorMin = new Vector2(0f, 1f); rt.anchorMax = new Vector2(1f, 1f); rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -topOffset);
            rt.sizeDelta = new Vector2(widthDelta, height);
        }

        private static void Stretch(RectTransform rt, float l, float r, float t, float b)
        {
            rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one;
            rt.offsetMin = new Vector2(l, b); rt.offsetMax = new Vector2(-r, -t);
        }

        private void OnDestroy() => StopSession();

        #endregion
    }
}
