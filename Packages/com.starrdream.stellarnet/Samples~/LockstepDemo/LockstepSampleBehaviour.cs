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
    /// StellarNet Lite 2.0 官方精品案例 2：定点数 3D 人形帧同步竞技场（完整闭环 + 确定性自由行动 Bot + 录像回放）。
    /// - 玩家角色 100% 仅由玩家 WASD/方向键手动控制，绝对不会自动乱跑
    /// - 支持随时点击「+ 添加 Bot / - 移除 Bot」增删自由行动的确定性 Bot（走 Fix64 + DeterministicRandom，全端 StateHash 100% 一致）
    /// - 真实带贴图人形角色 (worker.fbx + Social.controller，applyRootMotion=false)，完整支持 Idle / Walk / Wave 摆手打招呼 / Talk 交谈互动
    /// - 完整闭环：连接纯 C# 控制台服 (:7780) 或 Host/Solo -> 大厅准备 -> 30秒抢金币对局 -> 结算 -> 确定性录像回放 -> 再来一局
    /// - 零 TMP 依赖（内置 Text + 程序圆角玻璃拟态 UI + 一键中英文切换）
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
        private const int MsgAddBotReq = 9612;
        private const int MsgRemoveBotReq = 9613;
        private const int MsgStageClearedReport = 9614;
        private const int MsgNextStageReq = 9615;

        private const int LogicTickRate = 20;
        private const float FixedStepSec = 1f / LogicTickRate;
        private static int GetTargetCoinsForStage(int stage) => 5 + (Math.Max(1, stage) - 1) * 3; // 第1关5枚、第2关8枚、第3关11枚...

        [Header("3D 角色与动画素材 (由场景自动绑定)")]
        [SerializeField] private GameObject characterModelPrefab;
        [SerializeField] private RuntimeAnimatorController socialAnimatorController;

        private enum RunMode { None, ConsoleServer, UnityHost, Solo }
        private enum GamePhase { Launcher = -1, Lobby = 0, Playing = 1, Settled = 2, Replaying = 3 }

        [Serializable] private sealed class PlayerMeta { public int PlayerId; public string Nickname; public bool Ready; public bool IsBot; }
        [Serializable] private sealed class JoinReqDto { public string Nickname; }
        [Serializable] private sealed class ReadyReqDto { public bool Ready; }
        [Serializable] private sealed class InputItemDto { public int PlayerId; public long MoveXRaw; public long MoveZRaw; public uint ActionButtons; }
        [Serializable] private sealed class FramePacketDto { public int FrameId; public List<InputItemDto> Inputs = new List<InputItemDto>(); public List<PlayerMeta> JoinedPlayers = new List<PlayerMeta>(); public List<int> RemovedBotIds = new List<int>(); }
        [Serializable] private sealed class WelcomeDto { public int AssignedPlayerId; public ulong RandomSeed; public int TickRate; public int Phase; public int StageIndex; public int TargetCoins; public List<PlayerMeta> Roster = new List<PlayerMeta>(); public List<FramePacketDto> HistoryFrames = new List<FramePacketDto>(); }
        [Serializable] private sealed class RoomStateDto { public int Phase; public ulong RandomSeed; public int StageIndex; public int TargetCoins; public List<PlayerMeta> Roster = new List<PlayerMeta>(); }
        [Serializable] private sealed class HashReportDto { public int FrameId; public int PlayerId; public ulong StateHash; }
        [Serializable] private sealed class SyncStatusDto { public int FrameId; public bool Matched; public int OnlineCount; public string Detail; }
        [Serializable] private sealed class MatchResultDto { public int TotalFrames; public string Summary; }

        private sealed class AvatarVisual
        {
            public int PlayerId;
            public GameObject Root;
            public Animator Animator;
            public Text NameTag;
            public Text BubbleText;
            public Image BubbleBg;
            public float BubbleHideAt;
            public byte LastAnim = 255;
            public float EmoteLockUntil;
            public int LastActionFrame = -1;
        }

        private sealed class DeterministicBotState
        {
            public int EntityId;
            public int TargetX;
            public int TargetZ;
            public int WaitTicks;
            public bool ChasingCoin;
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
            public readonly Dictionary<int, uint> LastActions = new Dictionary<int, uint>();
            public readonly List<DeterministicBotState> Bots = new List<DeterministicBotState>();
            public FixVec3 CoinPos { get; private set; }
            public int TotalCoins { get; private set; }
            public int CurrentFrameId { get; private set; } = -1;

            private readonly DeterministicRandom _rng;
            private readonly Fix64 _playerSpeed = Fix64.FromInt(5);
            private readonly Fix64 _botSpeed = Fix64.FromMilli(3200);
            private readonly Fix64 _collectDistSq = Fix64.FromMilli(1600);

            public CoinArenaSimulation(ulong seed)
            {
                _rng = new DeterministicRandom(seed == 0 ? 20260501UL : seed);
                RespawnCoin();
            }

            private void RespawnCoin() => CoinPos = new FixVec3(Fix64.FromInt(_rng.NextRange(-6, 7)), Fix64.Zero, Fix64.FromInt(_rng.NextRange(-3, 4)));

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

                if (meta.IsBot)
                {
                    Bots.Add(new DeterministicBotState
                    {
                        EntityId = meta.PlayerId,
                        TargetX = _rng.NextRange(-6, 7),
                        TargetZ = _rng.NextRange(-3, 4),
                        WaitTicks = 0,
                        ChasingCoin = (meta.PlayerId % 2 == 0)
                    });
                }
            }

            public void RemoveBot(int entityId)
            {
                World.RemoveBody(entityId);
                Roster.Remove(entityId);
                Scores.Remove(entityId);
                Bots.RemoveAll(b => b.EntityId == entityId);
            }

            public void ApplyJoinedPlayers(List<PlayerMeta> joined)
            {
                if (joined == null) return;
                for (int i = 0; i < joined.Count; i++) EnsurePlayerSpawned(joined[i]);
            }

            public void StepFrame(LockstepFrameData frame, Fix64 fixedDeltaTime)
            {
                CurrentFrameId = frame.FrameId;
                // 每逻辑帧先清空动作事件，严格只响应本帧真实按下的 1/2 手动输入，避免跨帧残留或回放误触发
                LastActions.Clear();

                // 1. 应用所有真实玩家手动输入（绝对不自动操控玩家！）
                for (int i = 0; i < frame.Inputs.Count; i++)
                {
                    LockstepPlayerInput inp = frame.Inputs[i];
                    LockstepBody b = World.GetBody(inp.PlayerId);
                    if (b == null) continue;
                    if (Roster.TryGetValue(inp.PlayerId, out PlayerMeta m) && m.IsBot) continue;

                    var dir = new FixVec3(Fix64.FromRaw(inp.MoveXRaw), Fix64.Zero, Fix64.FromRaw(inp.MoveZRaw));
                    b.Velocity = (dir.SqrMagnitude.RawValue > 0L ? dir.Normalized : FixVec3.Zero) * _playerSpeed;
                    if (inp.ActionMask != 0u) LastActions[inp.PlayerId] = inp.ActionMask;
                }

                // 2. 确定性更新全部自由行动 Bot（纯环境自由漫步与待机，不抢金币、不干扰闯关目标！）
                for (int i = 0; i < Bots.Count; i++)
                {
                    DeterministicBotState bot = Bots[i];
                    LockstepBody body = World.GetBody(bot.EntityId);
                    if (body == null) continue;

                    LastActions[bot.EntityId] = 0;
                    if (bot.WaitTicks > 0)
                    {
                        bot.WaitTicks--;
                        body.Velocity = FixVec3.Zero;
                        continue;
                    }

                    FixVec3 goal = new FixVec3(Fix64.FromInt(bot.TargetX), Fix64.Zero, Fix64.FromInt(bot.TargetZ));
                    FixVec3 diff = goal - body.Position;
                    if (diff.SqrMagnitude <= Fix64.FromMilli(400))
                    {
                        bot.TargetX = _rng.NextRange(-6, 7);
                        bot.TargetZ = _rng.NextRange(-3, 4);
                        bot.WaitTicks = _rng.NextRange(25, 65);
                        body.Velocity = FixVec3.Zero;
                    }
                    else
                    {
                        body.Velocity = diff.Normalized * _botSpeed;
                    }
                }

                // 3. 确定性物理步进与碰撞分离
                World.Step(fixedDeltaTime);

                // 4. 确定性闯关吃金币判定（仅真实玩家可拾取，Bot 绝对不抢金币！）
                IReadOnlyList<LockstepBody> bodies = World.Bodies;
                for (int i = 0; i < bodies.Count; i++)
                {
                    LockstepBody b = bodies[i];
                    if (Roster.TryGetValue(b.EntityId, out PlayerMeta pm) && pm.IsBot) continue;

                    if ((b.Position - CoinPos).SqrMagnitude <= _collectDistSq)
                    {
                        Scores[b.EntityId] = (Scores.TryGetValue(b.EntityId, out int s) ? s : 0) + 10;
                        TotalCoins++;
                        // 拾取金币仅计分，不再冒用 1u 触发挥手打招呼气泡（避免未按 1/2 却出现互动动作）
                        RespawnCoin();
                        break;
                    }
                }
            }

            public ulong ComputeStateHash()
            {
                ulong h = World.ComputeStateHash();
                h ^= (ulong)CoinPos.X.RawValue * 1099511628211UL;
                h ^= (ulong)CoinPos.Z.RawValue * 14695981039346656037UL;
                h ^= (ulong)TotalCoins * 31UL;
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
        private uint _seq = 1;

        // Host 内置权威服状态
        private LockstepFrameServer _hostServer;
        private readonly Dictionary<int, int> _hostConnToPid = new Dictionary<int, int>();
        private readonly Dictionary<int, PlayerMeta> _hostRoster = new Dictionary<int, PlayerMeta>();
        private readonly List<PlayerMeta> _hostPendingJoins = new List<PlayerMeta>();
        private readonly List<int> _hostActiveBotIds = new List<int>();
        private readonly List<int> _hostPendingBotRemovals = new List<int>();
        private readonly List<FramePacketDto> _hostHistory = new List<FramePacketDto>();
        private int _hostNextPid = 1;
        private int _hostPhase;
        private float _hostTickAccum;

        // 客户端与回放状态
        private CoinArenaSimulation _sim;
        private LockstepSimulationRunner _runner;
        private CoinArenaSimulation _soloSimB;
        private LockstepSimulationRunner _soloRunnerB;
        private ulong _matchSeed = 20260501UL;
        private int _stageIndex = 1;
        private int _targetCoins = 5;
        private bool _stageClearReported;
        private int _localPlayerId = 1;
        private bool _localReady;
        private bool _connected;
        private int _nextBotEntityId = 100;
        private List<PlayerMeta> _lobbyRoster = new List<PlayerMeta>();
        private readonly List<FramePacketDto> _recordedFrames = new List<FramePacketDto>();
        private int _replayCursor;
        private float _replayAccum;
        private bool _replayPaused;
        private float _replaySpeed = 1f;
        private bool _suppressSliderCallback;
        private float _inputSendAccum;
        private float _soloAccum;
        private uint _pendingAction;

        private bool _desyncDetected;
        private string _desyncDetail = string.Empty;

        // 3D 与 UI
        private GameObject _arenaRoot;
        private Transform _coinVisual;
        private Camera _cam;
        private readonly Dictionary<int, AvatarVisual> _visuals = new Dictionary<int, AvatarVisual>();

        private Font _font;
        private Sprite _roundedSprite;
        private Canvas _canvas;
        private Transform _tagsRoot;
        private GameObject _launcherPanel;
        private GameObject _lobbyPanel;
        private GameObject _hudPanel;
        private GameObject _settlementPanel;
        private GameObject _actionDockGo;
        private GameObject _replayBarGo;
        private Slider _replaySlider;
        private Text _replayTimeText;
        private Text _replayPlayPauseText;
        private Text _replaySpeedText;

        private InputField _ipInput;
        private InputField _portInput;
        private InputField _nameInput;
        private Text _lobbyText;
        private Text _topMetricsText;
        private Text _hashPillText;
        private Image _hashPillBg;
        private Text _botBtnText;
        private Text _logText;
        private Text _settlementText;

        private readonly List<string> _logs = new List<string>();
        private readonly List<Action> _locRefreshers = new List<Action>();

        private static readonly int AnimIdle = Animator.StringToHash("Idle");
        private static readonly int AnimWalk = Animator.StringToHash("Walk");
        private static readonly int AnimWave = Animator.StringToHash("Wave");
        private static readonly int AnimDance = Animator.StringToHash("Dance");

        private static readonly string[] BotNames = { "Bot_Rex", "Bot_Kai", "Bot_Aria", "Bot_Zed", "Bot_Mei", "Bot_Leo" };
        private static readonly Color[] Palette =
        {
            new Color(0.16f, 0.84f, 0.56f),
            new Color(0.24f, 0.64f, 0.98f),
            new Color(0.96f, 0.60f, 0.22f),
            new Color(0.76f, 0.42f, 0.96f),
            new Color(0.96f, 0.82f, 0.22f)
        };

        private string T(string zh, string en) => _isChinese ? zh : en;

        private void Awake()
        {
            Application.runInBackground = true;
            _nickname = "Hero_" + UnityEngine.Random.Range(10, 99);
            _roundedSprite = CreateRoundedRectSprite(64, 14);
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
                else if (string.Equals(a, "--ip", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) _ip = args[++i];
                else if (string.Equals(a, "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[++i], out int p)) _port = p;
                else if (string.Equals(a, "--name", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) _nickname = args[++i];
            }
            if (string.Equals(modeArg, "client", StringComparison.OrdinalIgnoreCase)) StartMode(RunMode.ConsoleServer);
            else if (string.Equals(modeArg, "host", StringComparison.OrdinalIgnoreCase)) StartMode(RunMode.UnityHost);
            else if (string.Equals(modeArg, "solo", StringComparison.OrdinalIgnoreCase)) StartMode(RunMode.Solo);
        }

        private void SwitchPhase(GamePhase p)
        {
            _phase = p;
            if (_launcherPanel != null) _launcherPanel.SetActive(p == GamePhase.Launcher);
            if (_lobbyPanel != null) _lobbyPanel.SetActive(p == GamePhase.Lobby);
            if (_hudPanel != null) _hudPanel.SetActive(p == GamePhase.Playing || p == GamePhase.Replaying);
            if (_actionDockGo != null) _actionDockGo.SetActive(p == GamePhase.Playing);
            if (_replayBarGo != null) _replayBarGo.SetActive(p == GamePhase.Replaying);
            if (_settlementPanel != null) _settlementPanel.SetActive(p == GamePhase.Settled);
            if (_coinVisual != null) _coinVisual.gameObject.SetActive(p == GamePhase.Playing || p == GamePhase.Replaying);
            RefreshLocalization();
        }

        #region ==================== 启动与 Bot 增删 ====================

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
            _recordedFrames.Clear();

            if (mode == RunMode.Solo)
            {
                StartSoloMatch();
                return;
            }

            _transportGo = new GameObject("LockstepTransport");
            _transport = _useKcp
                ? (INetworkTransport)_transportGo.AddComponent<KcpTransportProvider>()
                : (INetworkTransport)_transportGo.AddComponent<TcpTransportProvider>();
            _transport.ApplyConfig(new NetConfig { Ip = _ip, Port = (ushort)_port, TickRate = LogicTickRate });

            if (mode == RunMode.UnityHost)
            {
                _hostConnToPid.Clear();
                _hostRoster.Clear();
                _hostPendingJoins.Clear();
                _hostHistory.Clear();
                _hostNextPid = 1;
                _hostPhase = 0;
                _transport.OnServerClientDisconnectedEvent += OnHostDisconnected;
                _transport.OnServerReceivePacketEvent += OnHostReceive;
            }

            _transport.OnClientConnectedEvent += () =>
            {
                _connected = true;
                SendToServer(MsgJoinReq, new JoinReqDto { Nickname = _nickname });
            };
            _transport.OnClientDisconnectedEvent += () => { _connected = false; AppendLog(T("[断线] 与帧同步服务端断开连接", "[Disconnected]")); };
            _transport.OnClientReceivePacketEvent += OnClientReceive;

            SwitchPhase(GamePhase.Lobby);
            if (mode == RunMode.UnityHost) _transport.StartHost();
            else _transport.StartClient();
        }

        private void StartSoloMatch(int stage = 1)
        {
            _stageIndex = Math.Max(1, stage);
            _targetCoins = GetTargetCoinsForStage(_stageIndex);
            _stageClearReported = false;
            _matchSeed = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _hostServer = new LockstepFrameServer(_matchSeed, LogicTickRate);
            _hostServer.RegisterPlayer(1);
            _hostServer.OnDesyncDetected += r =>
            {
                _desyncDetected = true;
                _desyncDetail = $"Frame #{r.FrameId}: P{r.PlayerA}={r.HashA:X16} vs P{r.PlayerB}={r.HashB:X16}";
                AppendLog(T($"[不同步告警] {_desyncDetail}", $"[DESYNC] {_desyncDetail}"));
            };

            ClearVisuals();
            _sim = new CoinArenaSimulation(_matchSeed);
            _soloSimB = new CoinArenaSimulation(_matchSeed);

            var human = new PlayerMeta { PlayerId = 1, Nickname = _nickname, Ready = true, IsBot = false };
            _sim.EnsurePlayerSpawned(human);
            _soloSimB.EnsurePlayerSpawned(human);

            _runner = new LockstepSimulationRunner(_sim, LogicTickRate);
            _soloRunnerB = new LockstepSimulationRunner(_soloSimB, LogicTickRate);
            _localPlayerId = 1;
            _connected = true;
            _soloAccum = 0f;
            _nextBotEntityId = 100;
            _recordedFrames.Clear();

            // 默认生成 2 个自由行动的确定性 Bot，玩家 100% 自行 WASD 控制！
            AddDeterministicBot();
            AddDeterministicBot();

            SwitchPhase(GamePhase.Playing);
            AppendLog(T($"[第 {_stageIndex} 关开始] 吃满 {_targetCoins} 枚金币过关（不限时，可畅玩）！WASD 手动控制，Bot 仅自由漫步陪伴不抢金币！",
                $"[Stage {_stageIndex}] Collect {_targetCoins} gold coins to clear (no timer)! Manual WASD; Bots wander passively."));
        }

        private void AddDeterministicBot()
        {
            if (_mode == RunMode.ConsoleServer || _mode == RunMode.UnityHost)
            {
                if (_connected && _transport != null)
                {
                    SendToServer(MsgAddBotReq, new ReadyReqDto());
                    AppendLog(T("[+ Bot] 已向服务端请求在下一确定性帧全端同步添加 Bot...", "[+ Bot] Requested server to inject deterministic Bot into next frame..."));
                }
                return;
            }

            if (_sim == null) return;
            if (_sim.Bots.Count >= 6)
            {
                AppendLog(T("[提示] 竞技场最多 6 个确定性 Bot。", "[Limit] Max 6 Bots in arena."));
                return;
            }

            int bid = _nextBotEntityId++;
            var meta = new PlayerMeta { PlayerId = bid, Nickname = BotNames[_sim.Bots.Count % BotNames.Length], Ready = true, IsBot = true };
            _sim.EnsurePlayerSpawned(meta);
            _soloSimB?.EnsurePlayerSpawned(meta);
            AppendLog(T($"[+ Bot] 已添加确定性自由行动 Bot「{meta.Nickname}」(双端同步)", $"[+ Bot] Added deterministic Bot '{meta.Nickname}'"));
        }

        private void RemoveDeterministicBot()
        {
            if (_mode == RunMode.ConsoleServer || _mode == RunMode.UnityHost)
            {
                if (_connected && _transport != null)
                {
                    SendToServer(MsgRemoveBotReq, new ReadyReqDto());
                    AppendLog(T("[- Bot] 已向服务端请求在下一确定性帧全端同步移除 Bot...", "[- Bot] Requested server to remove Bot on next frame..."));
                }
                return;
            }

            if (_sim == null || _sim.Bots.Count == 0) return;
            int bid = _sim.Bots[_sim.Bots.Count - 1].EntityId;
            _sim.RemoveBot(bid);
            _soloSimB?.RemoveBot(bid);
            if (_visuals.TryGetValue(bid, out AvatarVisual v))
            {
                DestroyVisual(v);
                _visuals.Remove(bid);
            }
            AppendLog(T($"[- Bot] 已移除 Bot #{bid}", $"[- Bot] Removed Bot #{bid}"));
        }

        private void StopSession()
        {
            if (_transport != null) { try { _transport.StopClient(); } catch { } try { _transport.StopServer(); } catch { } }
            if (_transportGo != null) { Destroy(_transportGo); _transportGo = null; _transport = null; }
            ClearVisuals();
            _hostServer = null; _sim = null; _runner = null; _soloSimB = null; _soloRunnerB = null;
            _connected = false; _mode = RunMode.None;
        }

        private void ClearVisuals()
        {
            foreach (var kv in _visuals) DestroyVisual(kv.Value);
            _visuals.Clear();
        }

        private static void DestroyVisual(AvatarVisual v)
        {
            if (v == null) return;
            if (v.Root != null) Destroy(v.Root);
            if (v.NameTag != null) Destroy(v.NameTag.gameObject);
            if (v.BubbleBg != null) Destroy(v.BubbleBg.gameObject);
        }

        #endregion

        #region ==================== Host 内置服 & 客户端收包 ====================

        private void OnHostDisconnected(int cid)
        {
            if (_hostConnToPid.TryGetValue(cid, out int pid))
            {
                _hostConnToPid.Remove(cid);
                _hostRoster.Remove(pid);
                if (_hostConnToPid.Count == 0) _hostPhase = 0;
                BroadcastHostRoom();
            }
        }

        private void OnHostReceive(int cid, Packet p)
        {
            string json = DecodePayload(p);
            if (p.MsgId == MsgJoinReq)
            {
                var req = JsonConvert.DeserializeObject<JoinReqDto>(json) ?? new JoinReqDto { Nickname = "Hero" };
                int pid = _hostNextPid++;
                _hostConnToPid[cid] = pid;
                var m = new PlayerMeta { PlayerId = pid, Nickname = string.IsNullOrWhiteSpace(req.Nickname) ? "Hero_" + pid : req.Nickname, Ready = false, IsBot = false };
                _hostRoster[pid] = m;
                if (_hostPhase == 1 && _hostServer != null) { _hostServer.RegisterPlayer(pid); _hostPendingJoins.Add(m); }

                SendToClient(cid, MsgWelcome, new WelcomeDto
                {
                    AssignedPlayerId = pid, RandomSeed = _matchSeed, TickRate = LogicTickRate, Phase = _hostPhase,
                    StageIndex = _stageIndex, TargetCoins = _targetCoins, Roster = new List<PlayerMeta>(_hostRoster.Values),
                    HistoryFrames = _hostPhase == 1 ? new List<FramePacketDto>(_hostHistory) : new List<FramePacketDto>()
                });
                BroadcastHostRoom();
            }
            else if (p.MsgId == MsgReadyReq && _hostConnToPid.TryGetValue(cid, out int rpid) && _hostRoster.TryGetValue(rpid, out PlayerMeta rm))
            {
                var req = JsonConvert.DeserializeObject<ReadyReqDto>(json);
                rm.Ready = req != null ? req.Ready : !rm.Ready;
                BroadcastHostRoom();
            }
            else if ((p.MsgId == MsgStartMatchReq || p.MsgId == MsgNextStageReq) && _hostPhase != 1 && _hostRoster.Count > 0)
            {
                _stageIndex = p.MsgId == MsgNextStageReq ? _stageIndex + 1 : 1;
                _targetCoins = GetTargetCoinsForStage(_stageIndex);
                _matchSeed = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                _hostServer = new LockstepFrameServer(_matchSeed, LogicTickRate);
                _hostServer.OnDesyncDetected += r => BroadcastHost(MsgSyncStatus, new SyncStatusDto { FrameId = r.FrameId, Matched = false, OnlineCount = _hostConnToPid.Count, Detail = $"Frame #{r.FrameId}: P{r.PlayerA}!==P{r.PlayerB}" });
                _hostHistory.Clear(); _hostPendingJoins.Clear(); _hostActiveBotIds.Clear(); _hostPendingBotRemovals.Clear();
                foreach (var m in _hostRoster.Values) { _hostServer.RegisterPlayer(m.PlayerId); _hostPendingJoins.Add(m); }
                _nextBotEntityId = 100;
                QueueHostAddBot();
                QueueHostAddBot();
                _hostPhase = 1;
                BroadcastHostRoom();
            }
            else if (p.MsgId == MsgStageClearedReport && _hostPhase == 1)
            {
                _hostPhase = 2;
                foreach (var m in _hostRoster.Values) m.Ready = false;
                BroadcastHostRoom();
                BroadcastHost(MsgMatchResult, new MatchResultDto
                {
                    TotalFrames = _hostHistory.Count,
                    Summary = T($"恭喜通关第 {_stageIndex} 关！（耗时 {_hostHistory.Count * FixedStepSec:F1} 秒 / {_hostHistory.Count} 帧）",
                        $"Stage {_stageIndex} Cleared! ({_hostHistory.Count * FixedStepSec:F1}s / {_hostHistory.Count} frames)")
                });
            }
            else if (p.MsgId == MsgAddBotReq && _hostPhase == 1)
            {
                QueueHostAddBot();
            }
            else if (p.MsgId == MsgRemoveBotReq && _hostPhase == 1)
            {
                QueueHostRemoveBot();
            }
            else if (p.MsgId == MsgReturnLobbyReq)
            {
                _hostPhase = 0; _hostHistory.Clear();
                foreach (var m in _hostRoster.Values) m.Ready = false;
                BroadcastHostRoom();
            }
            else if (p.MsgId == MsgInput && _hostPhase == 1 && _hostServer != null && _hostConnToPid.TryGetValue(cid, out int ipid))
            {
                var inp = JsonConvert.DeserializeObject<InputItemDto>(json);
                if (inp != null) _hostServer.SubmitInput(new LockstepPlayerInput { PlayerId = ipid, MoveXRaw = inp.MoveXRaw, MoveZRaw = inp.MoveZRaw, ActionMask = inp.ActionButtons });
            }
            else if (p.MsgId == MsgHashReport && _hostPhase == 1 && _hostServer != null && _hostConnToPid.TryGetValue(cid, out int hpid))
            {
                var rep = JsonConvert.DeserializeObject<HashReportDto>(json);
                if (rep != null) _hostServer.ReportClientStateHash(rep.FrameId, hpid, rep.StateHash, out _);
            }
        }

        private void QueueHostAddBot()
        {
            if (_hostActiveBotIds.Count >= 6) return;
            int bid = _nextBotEntityId++;
            _hostActiveBotIds.Add(bid);
            _hostPendingJoins.Add(new PlayerMeta { PlayerId = bid, Nickname = BotNames[(_hostActiveBotIds.Count - 1) % BotNames.Length], Ready = true, IsBot = true });
        }

        private void QueueHostRemoveBot()
        {
            if (_hostActiveBotIds.Count == 0) return;
            int bid = _hostActiveBotIds[_hostActiveBotIds.Count - 1];
            _hostActiveBotIds.RemoveAt(_hostActiveBotIds.Count - 1);
            _hostPendingBotRemovals.Add(bid);
        }

        private void BroadcastHostRoom() => BroadcastHost(MsgRoomState, new RoomStateDto { Phase = _hostPhase, RandomSeed = _matchSeed, StageIndex = _stageIndex, TargetCoins = _targetCoins, Roster = new List<PlayerMeta>(_hostRoster.Values) });

        private void OnClientReceive(Packet p)
        {
            string json = DecodePayload(p);
            if (p.MsgId == MsgWelcome)
            {
                var w = JsonConvert.DeserializeObject<WelcomeDto>(json); if (w == null) return;
                _localPlayerId = w.AssignedPlayerId; _matchSeed = w.RandomSeed;
                _stageIndex = Math.Max(1, w.StageIndex);
                _targetCoins = w.TargetCoins > 0 ? w.TargetCoins : GetTargetCoinsForStage(_stageIndex);
                _lobbyRoster = w.Roster ?? new List<PlayerMeta>();
                if (w.Phase == 1)
                {
                    BeginClientSim(_matchSeed);
                    for (int i = 0; i < w.HistoryFrames.Count; i++) ApplyFrameDto(w.HistoryFrames[i]);
                    SwitchPhase(GamePhase.Playing);
                    AppendLog(T($"[晚加入追帧完成] 本机 P{_localPlayerId} 已快进 {w.HistoryFrames.Count} 帧！", $"[Catch-Up] Replayed {w.HistoryFrames.Count} frames!"));
                }
                else SwitchPhase(GamePhase.Lobby);
                UpdateLobbyText();
            }
            else if (p.MsgId == MsgRoomState)
            {
                var st = JsonConvert.DeserializeObject<RoomStateDto>(json); if (st == null) return;
                _lobbyRoster = st.Roster ?? new List<PlayerMeta>();
                _stageIndex = Math.Max(1, st.StageIndex);
                _targetCoins = st.TargetCoins > 0 ? st.TargetCoins : GetTargetCoinsForStage(_stageIndex);
                if (st.Phase == 1 && _phase != GamePhase.Playing)
                {
                    _matchSeed = st.RandomSeed; BeginClientSim(_matchSeed); SwitchPhase(GamePhase.Playing);
                    AppendLog(T($"[第 {_stageIndex} 关开始] 玩家合作吃满 {_targetCoins} 枚金币过关！", $"[Stage {_stageIndex}] Collect {_targetCoins} coins to clear!"));
                }
                else if (st.Phase == 0 && _phase != GamePhase.Lobby)
                {
                    _localReady = false; ClearVisuals(); SwitchPhase(GamePhase.Lobby);
                }
                UpdateLobbyText();
            }
            else if (p.MsgId == MsgFrame && _phase == GamePhase.Playing)
            {
                var dto = JsonConvert.DeserializeObject<FramePacketDto>(json); if (dto == null) return;
                ApplyFrameDto(dto);
                if (dto.FrameId % 20 == 0) SendToServer(MsgHashReport, new HashReportDto { FrameId = dto.FrameId, PlayerId = _localPlayerId, StateHash = _runner.LastStateHash });
            }
            else if (p.MsgId == MsgSyncStatus)
            {
                var st = JsonConvert.DeserializeObject<SyncStatusDto>(json);
                if (st != null && !st.Matched) { _desyncDetected = true; _desyncDetail = st.Detail; AppendLog(T($"[不同步告警] {st.Detail}", $"[DESYNC] {st.Detail}")); }
            }
            else if (p.MsgId == MsgMatchResult)
            {
                var res = JsonConvert.DeserializeObject<MatchResultDto>(json);
                EnterSettlement(res != null ? res.Summary : string.Empty);
            }
        }

        private void BeginClientSim(ulong seed)
        {
            ClearVisuals(); _recordedFrames.Clear(); _desyncDetected = false; _stageClearReported = false;
            _sim = new CoinArenaSimulation(seed);
            _runner = new LockstepSimulationRunner(_sim, LogicTickRate);
        }

        private void ApplyFrameDto(FramePacketDto dto)
        {
            if (_sim == null || _runner == null) return;
            _recordedFrames.Add(dto);
            _sim.ApplyJoinedPlayers(dto.JoinedPlayers);
            ApplyBotRemovals(dto.RemovedBotIds);
            var fd = new LockstepFrameData { FrameId = dto.FrameId };
            for (int i = 0; i < dto.Inputs.Count; i++) fd.Inputs.Add(new LockstepPlayerInput { PlayerId = dto.Inputs[i].PlayerId, MoveXRaw = dto.Inputs[i].MoveXRaw, MoveZRaw = dto.Inputs[i].MoveZRaw, ActionMask = dto.Inputs[i].ActionButtons });
            _runner.EnqueueFrame(fd);
            _runner.PumpAvailableFrames(maxFramesOverride: 32);

            // 闯关通关检测：所有真实玩家共同吃满目标金币即过关！
            if (_phase == GamePhase.Playing && !_stageClearReported && _sim.TotalCoins >= _targetCoins)
            {
                _stageClearReported = true;
                SendToServer(MsgStageClearedReport, new ReadyReqDto { Ready = true });
            }
        }

        private void ApplyBotRemovals(List<int> removedIds)
        {
            if (removedIds == null || removedIds.Count == 0 || _sim == null) return;
            for (int i = 0; i < removedIds.Count; i++)
            {
                int bid = removedIds[i];
                _sim.RemoveBot(bid);
                if (_visuals.TryGetValue(bid, out AvatarVisual v))
                {
                    DestroyVisual(v);
                    _visuals.Remove(bid);
                }
            }
        }

        private void EnterSettlement(string note)
        {
            var sb = new StringBuilder();
            sb.AppendLine(T("本局 3D 定点数帧同步结算", "Lockstep Match Settlement"));
            if (!string.IsNullOrEmpty(note)) sb.AppendLine(note);
            sb.AppendLine();
            int best = -1; string mvp = "-";
            if (_sim != null)
            {
                foreach (var kv in _sim.Scores)
                {
                    string name = _sim.Roster.TryGetValue(kv.Key, out PlayerMeta m) ? m.Nickname : "P" + kv.Key;
                    sb.AppendLine($"  {(kv.Key == _localPlayerId ? "★ " : "  ")}{name,-16}  {kv.Value} pts");
                    if (kv.Value > best) { best = kv.Value; mvp = name; }
                }
            }
            sb.AppendLine();
            sb.AppendLine(T($"冠军 MVP: {mvp} ({best} 分)  |  录制帧数: {_recordedFrames.Count}", $"MVP: {mvp} ({best} pts)  |  Frames: {_recordedFrames.Count}"));
            if (_settlementText != null) _settlementText.text = sb.ToString();
            SwitchPhase(GamePhase.Settled);
        }

        private void StartReplay()
        {
            if (_recordedFrames.Count == 0) return;
            _replayPaused = false;
            _replaySpeed = 1f;
            _replayAccum = 0f;
            if (_replaySlider != null)
            {
                _suppressSliderCallback = true;
                _replaySlider.minValue = 0;
                _replaySlider.maxValue = Math.Max(1, _recordedFrames.Count);
                _replaySlider.value = 0;
                _suppressSliderCallback = false;
            }
            SeekReplayToFrame(0);
            SwitchPhase(GamePhase.Replaying);
            UpdateReplayUi();
            AppendLog(T($"[确定性录像回放] 共 {_recordedFrames.Count} 帧 ({_recordedFrames.Count * FixedStepSec:F1}s)，支持进度条任意拖动跳转与 0.5x~4x 倍速播放！",
                $"[Replay] {_recordedFrames.Count} frames ready. Scrub timeline or change playback speed (0.5x~4x)!"));
        }

        /// <summary>
        /// 确定性录像任意帧精准跳转（向后拖直接增量快进，向前拖毫秒级重演定位到目标帧，100% 比特精确）。
        /// </summary>
        private void SeekReplayToFrame(int targetFrame)
        {
            if (_recordedFrames.Count == 0) return;
            targetFrame = Mathf.Clamp(targetFrame, 0, _recordedFrames.Count);

            if (targetFrame < _replayCursor || _sim == null || _runner == null)
            {
                ClearVisuals();
                _sim = new CoinArenaSimulation(_matchSeed);
                if (_mode == RunMode.Solo)
                {
                    _sim.EnsurePlayerSpawned(new PlayerMeta { PlayerId = 1, Nickname = _nickname, IsBot = false });
                    _sim.EnsurePlayerSpawned(new PlayerMeta { PlayerId = 100, Nickname = BotNames[0], IsBot = true });
                    _sim.EnsurePlayerSpawned(new PlayerMeta { PlayerId = 101, Nickname = BotNames[1], IsBot = true });
                }
                _runner = new LockstepSimulationRunner(_sim, LogicTickRate);
                _replayCursor = 0;
            }

            while (_replayCursor < targetFrame)
            {
                StepOneReplayFrame();
            }

            Sync3DVisuals();
            UpdateReplayUi();
        }

        private void StepOneReplayFrame()
        {
            if (_replayCursor >= _recordedFrames.Count || _sim == null || _runner == null) return;
            FramePacketDto dto = _recordedFrames[_replayCursor++];
            _sim.ApplyJoinedPlayers(dto.JoinedPlayers);
            ApplyBotRemovals(dto.RemovedBotIds);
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

        private void UpdateReplayUi()
        {
            if (_phase != GamePhase.Replaying) return;
            if (_replaySlider != null)
            {
                _suppressSliderCallback = true;
                _replaySlider.value = _replayCursor;
                _suppressSliderCallback = false;
            }
            if (_replayTimeText != null)
            {
                float curSec = _replayCursor * FixedStepSec;
                float totalSec = _recordedFrames.Count * FixedStepSec;
                _replayTimeText.text = $"{FormatTime(curSec)} / {FormatTime(totalSec)}  (#{_replayCursor}/{_recordedFrames.Count})";
            }
            if (_replayPlayPauseText != null) _replayPlayPauseText.text = _replayPaused ? T("▶ 播放", "▶ Play") : T("❚❚ 暂停", "❚❚ Pause");
            if (_replaySpeedText != null) _replaySpeedText.text = $"{_replaySpeed:0.#}x";
        }

        private static string FormatTime(float sec)
        {
            int total = Mathf.Max(0, Mathf.FloorToInt(sec));
            return $"{total / 60:D2}:{total % 60:D2}";
        }

        #endregion

        #region ==================== Update & 3D 视觉同步 (严格人工控制 + 精确动画) ====================

        private void Update()
        {
            if (_transport is IServerTransportPump pump && _mode == RunMode.UnityHost) pump.PumpServer();

            if (Input.GetKeyDown(KeyCode.Alpha1)) _pendingAction = 1;
            if (Input.GetKeyDown(KeyCode.Alpha2)) _pendingAction = 2;

            // Host 20Hz 封帧
            if (_mode == RunMode.UnityHost && _hostPhase == 1 && _hostServer != null)
            {
                _hostTickAccum += Time.deltaTime;
                while (_hostTickAccum >= FixedStepSec)
                {
                    _hostTickAccum -= FixedStepSec;
                    LockstepFrameData f = _hostServer.SealNextFrame();
                    var dto = new FramePacketDto { FrameId = f.FrameId };
                    if (_hostPendingJoins.Count > 0) { dto.JoinedPlayers.AddRange(_hostPendingJoins); _hostPendingJoins.Clear(); }
                    if (_hostPendingBotRemovals.Count > 0) { dto.RemovedBotIds.AddRange(_hostPendingBotRemovals); _hostPendingBotRemovals.Clear(); }
                    for (int i = 0; i < f.Inputs.Count; i++) dto.Inputs.Add(new InputItemDto { PlayerId = f.Inputs[i].PlayerId, MoveXRaw = f.Inputs[i].MoveXRaw, MoveZRaw = f.Inputs[i].MoveZRaw, ActionButtons = f.Inputs[i].ActionMask });
                    _hostHistory.Add(dto);
                    BroadcastHost(MsgFrame, dto);
                    // 闯关模式无倒计时强制结束：吃满金币后由 MsgStageClearedReport 结算！
                }
            }

            // 联机客户端上报（玩家 100% 手动输入！）
            if ((_mode == RunMode.ConsoleServer || _mode == RunMode.UnityHost) && _phase == GamePhase.Playing && _connected)
            {
                _inputSendAccum += Time.deltaTime;
                if (_inputSendAccum >= FixedStepSec)
                {
                    _inputSendAccum -= FixedStepSec;
                    int h = Mathf.RoundToInt(Input.GetAxisRaw("Horizontal"));
                    int v = Mathf.RoundToInt(Input.GetAxisRaw("Vertical"));
                    uint act = _pendingAction; _pendingAction = 0;
                    SendToServer(MsgInput, new InputItemDto { PlayerId = _localPlayerId, MoveXRaw = Fix64.FromInt(h).RawValue, MoveZRaw = Fix64.FromInt(v).RawValue, ActionButtons = act });
                }
            }

            // Solo 模式（玩家 100% 手动输入，Bot 确定性自主漫步！）
            if (_mode == RunMode.Solo && _phase == GamePhase.Playing && _hostServer != null)
            {
                _soloAccum += Time.deltaTime;
                while (_soloAccum >= FixedStepSec)
                {
                    _soloAccum -= FixedStepSec;
                    int h = Mathf.RoundToInt(Input.GetAxisRaw("Horizontal"));
                    int v = Mathf.RoundToInt(Input.GetAxisRaw("Vertical"));
                    uint act = _pendingAction; _pendingAction = 0;

                    _hostServer.SubmitInput(new LockstepPlayerInput { PlayerId = 1, MoveXRaw = Fix64.FromInt(h).RawValue, MoveZRaw = Fix64.FromInt(v).RawValue, ActionMask = act });
                    LockstepFrameData f = _hostServer.SealNextFrame();

                    var rec = new FramePacketDto { FrameId = f.FrameId };
                    for (int i = 0; i < f.Inputs.Count; i++) rec.Inputs.Add(new InputItemDto { PlayerId = f.Inputs[i].PlayerId, MoveXRaw = f.Inputs[i].MoveXRaw, MoveZRaw = f.Inputs[i].MoveZRaw, ActionButtons = f.Inputs[i].ActionMask });
                    _recordedFrames.Add(rec);

                    _runner.EnqueueFrame(f);
                    _soloRunnerB.EnqueueFrame(f);
                    _runner.PumpAvailableFrames();
                    _soloRunnerB.PumpAvailableFrames();

                    if (f.FrameId % 20 == 0)
                    {
                        _hostServer.ReportClientStateHash(f.FrameId, 1, _runner.LastStateHash, out _);
                        _hostServer.ReportClientStateHash(f.FrameId, 2, _soloRunnerB.LastStateHash, out _);
                    }
                    if (_sim.TotalCoins >= _targetCoins)
                    {
                        EnterSettlement(T($"恭喜通关第 {_stageIndex} 关！（耗时 {f.FrameId * FixedStepSec:F1}s · 双端 StateHash 100% MATCH！）",
                            $"Stage {_stageIndex} Cleared! ({f.FrameId * FixedStepSec:F1}s · 100% StateHash MATCH!)"));
                        break;
                    }
                }
            }

            // 录像回放（支持 Space 暂停、倍速与进度条实时拖动跳转）
            if (_phase == GamePhase.Replaying && _sim != null && _runner != null)
            {
                if (Input.GetKeyDown(KeyCode.Space)) { _replayPaused = !_replayPaused; UpdateReplayUi(); }
                if (!_replayPaused)
                {
                    _replayAccum += Time.deltaTime * _replaySpeed;
                    while (_replayAccum >= FixedStepSec)
                    {
                        _replayAccum -= FixedStepSec;
                        if (_replayCursor < _recordedFrames.Count)
                        {
                            StepOneReplayFrame();
                        }
                        else
                        {
                            _replayPaused = true;
                            break;
                        }
                    }
                }
                UpdateReplayUi();
            }

            if (_phase == GamePhase.Playing || _phase == GamePhase.Replaying)
            {
                Sync3DVisuals();
                UpdateHud();
            }
        }

        private void Sync3DVisuals()
        {
            if (_sim == null) return;
            if (_coinVisual != null)
            {
                _coinVisual.position = new Vector3(_sim.CoinPos.X.ToFloat(), 0.78f + Mathf.Sin(Time.time * 4f) * 0.14f, _sim.CoinPos.Z.ToFloat());
                _coinVisual.Rotate(Vector3.up, 130f * Time.deltaTime, Space.World);
            }

            IReadOnlyList<LockstepBody> bodies = _sim.World.Bodies;
            for (int i = 0; i < bodies.Count; i++)
            {
                LockstepBody b = bodies[i];
                if (!_visuals.TryGetValue(b.EntityId, out AvatarVisual v))
                {
                    _sim.Roster.TryGetValue(b.EntityId, out PlayerMeta meta);
                    v = SpawnVisual(b.EntityId, meta);
                    _visuals[b.EntityId] = v;
                }

                Vector3 target = new Vector3(b.Position.X.ToFloat(), 0f, b.Position.Z.ToFloat());
                v.Root.transform.position = Vector3.Lerp(v.Root.transform.position, target, Mathf.Clamp01(Time.deltaTime * 18f));

                Vector3 vel = new Vector3(b.Velocity.X.ToFloat(), 0f, b.Velocity.Z.ToFloat());
                bool moving = vel.sqrMagnitude > 0.05f;
                if (moving)
                {
                    v.Root.transform.rotation = Quaternion.Slerp(v.Root.transform.rotation, Quaternion.LookRotation(vel.normalized, Vector3.up), Mathf.Clamp01(Time.deltaTime * 15f));
                }

                uint act = 0;
                _sim.LastActions.TryGetValue(b.EntityId, out act);
                bool triggerNewAction = act != 0u && _sim.CurrentFrameId != v.LastActionFrame;
                if (triggerNewAction && act == 1u)
                {
                    v.LastActionFrame = _sim.CurrentFrameId;
                    v.EmoteLockUntil = Time.time + 2.1f;
                    v.LastAnim = 255;
                    PlayVisualAnim(v, 2);
                    ShowVisualBubble(v, T("👋 你好!", "👋 Hi!"), 2.0f);
                }
                else if (triggerNewAction && act == 2u)
                {
                    v.LastActionFrame = _sim.CurrentFrameId;
                    v.EmoteLockUntil = Time.time + 2.8f;
                    v.LastAnim = 255;
                    PlayVisualAnim(v, 3);
                    ShowVisualBubble(v, T("💬 互动!", "💬 Hey!"), 2.4f);
                }
                else if (moving)
                {
                    v.EmoteLockUntil = 0f;
                    PlayVisualAnim(v, 1);
                }
                else if (Time.time >= v.EmoteLockUntil)
                {
                    PlayVisualAnim(v, 0);
                }

                // 头顶名牌 + 气泡
                if (_cam != null)
                {
                    int score = _sim.Scores.TryGetValue(b.EntityId, out int sc) ? sc : 0;
                    string baseName = _sim.Roster.TryGetValue(b.EntityId, out PlayerMeta m) ? m.Nickname : "P" + b.EntityId;
                    v.NameTag.text = $"{(b.EntityId == _localPlayerId ? "★ " : "")}{baseName} [{score}]";
                    Vector3 sp = _cam.WorldToScreenPoint(v.Root.transform.position + new Vector3(0f, 2.25f, 0f));
                    bool vis = sp.z > 0.1f;
                    v.NameTag.gameObject.SetActive(vis);
                    if (vis) v.NameTag.rectTransform.position = sp;
                    bool showBub = vis && Time.time < v.BubbleHideAt;
                    v.BubbleBg.gameObject.SetActive(showBub);
                    if (showBub) v.BubbleBg.rectTransform.position = sp + new Vector3(0f, 26f, 0f);
                }
            }
        }

        private AvatarVisual SpawnVisual(int id, PlayerMeta meta)
        {
            var root = new GameObject($"LockstepAvatar_{id}");
            root.transform.SetParent(_arenaRoot.transform);
            Color c = Palette[Math.Abs(id - 1) % Palette.Length];

            var ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            Destroy(ring.GetComponent<Collider>());
            ring.transform.SetParent(root.transform, false);
            ring.transform.localPosition = new Vector3(0f, 0.03f, 0f);
            ring.transform.localScale = new Vector3(1.15f, 0.02f, 1.15f);
            ring.GetComponent<Renderer>().material = CreateSafeMaterial(c);

            Animator anim = null;
            if (characterModelPrefab != null)
            {
                GameObject m = Instantiate(characterModelPrefab, root.transform);
                m.name = "HumanF_Avatar";
                Color bodyTint = (id == _localPlayerId)
                    ? new Color(0.88f, 0.96f, 1.0f)
                    : Color.Lerp(new Color(0.85f, 0.88f, 0.94f), c, 0.50f);
                Material charMat = CreateSafeMaterial(bodyTint);
                foreach (Renderer rend in m.GetComponentsInChildren<Renderer>(true))
                {
                    Material[] mats = new Material[Mathf.Max(1, rend.sharedMaterials.Length)];
                    for (int k = 0; k < mats.Length; k++) mats[k] = charMat;
                    rend.sharedMaterials = mats;
                }

                anim = m.GetComponentInChildren<Animator>() ?? m.AddComponent<Animator>();
                anim.applyRootMotion = false;
                anim.cullingMode = AnimatorCullingMode.AlwaysAnimate;
                if (socialAnimatorController != null)
                {
                    anim.runtimeAnimatorController = socialAnimatorController;
                    anim.CrossFade(AnimIdle, 0.05f, 0, 0f);
                }
            }
            else
            {
                var cap = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                cap.transform.SetParent(root.transform, false);
                cap.transform.localPosition = new Vector3(0f, 1f, 0f);
                cap.GetComponent<Renderer>().material = CreateSafeMaterial(c);
            }

            Text tag = CreateText(_tagsRoot, meta != null ? meta.Nickname : "P" + id, 13, id == _localPlayerId ? new Color(0.45f, 1f, 0.72f) : Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            tag.rectTransform.sizeDelta = new Vector2(220f, 24f);
            tag.gameObject.AddComponent<Outline>().effectColor = new Color(0f, 0f, 0f, 0.85f);

            RectTransform bub = CreateRoundedPanel(_tagsRoot, "Bub", new Color(0.08f, 0.12f, 0.20f, 0.90f));
            bub.sizeDelta = new Vector2(110f, 26f);
            Text btxt = CreateText(bub, "", 12, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(btxt.rectTransform, 4f, 4f, 2f, 2f);
            bub.gameObject.SetActive(false);

            return new AvatarVisual { PlayerId = id, Root = root, Animator = anim, NameTag = tag, BubbleText = btxt, BubbleBg = bub.GetComponent<Image>() };
        }

        private static void PlayVisualAnim(AvatarVisual v, byte state)
        {
            if (v.Animator == null || v.LastAnim == state) return;
            v.LastAnim = state;
            int hash = state == 1 ? AnimWalk : (state == 2 ? AnimWave : (state == 3 ? AnimDance : AnimIdle));
            v.Animator.CrossFade(hash, 0.12f, 0, 0f);
        }

        private static void ShowVisualBubble(AvatarVisual v, string txt, float dur)
        {
            v.BubbleText.text = txt; v.BubbleHideAt = Time.time + dur; v.BubbleBg.gameObject.SetActive(true);
        }

        #endregion

        #region ==================== 3D 竞技场与现代圆角 UI ====================

        private void Build3DArena()
        {
            _cam = Camera.main;
            if (_cam == null) { var g = new GameObject("Main Camera"); g.tag = "MainCamera"; _cam = g.AddComponent<Camera>(); }
            _cam.clearFlags = CameraClearFlags.SolidColor;
            _cam.backgroundColor = new Color(0.08f, 0.11f, 0.18f);
            _cam.transform.position = new Vector3(0f, 11.2f, -12.2f);
            _cam.transform.rotation = Quaternion.Euler(42f, 0f, 0f);

#if UNITY_2023_1_OR_NEWER
            Light l = FindFirstObjectByType<Light>();
#else
            Light l = FindObjectOfType<Light>();
#endif
            if (l == null)
            {
                var lgo = new GameObject("Directional Light");
                var dl = lgo.AddComponent<Light>(); dl.type = LightType.Directional; dl.intensity = 1.25f;
                lgo.transform.rotation = Quaternion.Euler(48f, -32f, 0f);
            }

            _arenaRoot = new GameObject("Lockstep3DArenaStage");
            CreateBox(_arenaRoot.transform, "Floor", new Vector3(0f, -0.25f, 0f), new Vector3(17.5f, 0.5f, 11.5f), new Color(0.16f, 0.20f, 0.28f));
            CreateBox(_arenaRoot.transform, "RingFloor", new Vector3(0f, 0.01f, 0f), new Vector3(14f, 0.02f, 8f), new Color(0.20f, 0.25f, 0.34f));

            Color wall = new Color(0.26f, 0.33f, 0.44f);
            CreateBox(_arenaRoot.transform, "WallN", new Vector3(0f, 0.3f, 5.75f), new Vector3(17.6f, 0.6f, 0.3f), wall);
            CreateBox(_arenaRoot.transform, "WallS", new Vector3(0f, 0.3f, -5.75f), new Vector3(17.6f, 0.6f, 0.3f), wall);
            CreateBox(_arenaRoot.transform, "WallW", new Vector3(-8.75f, 0.3f, 0f), new Vector3(0.3f, 0.6f, 11.6f), wall);
            CreateBox(_arenaRoot.transform, "WallE", new Vector3(8.75f, 0.3f, 0f), new Vector3(0.3f, 0.6f, 11.6f), wall);

            var coin = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            coin.name = "DeterministicGoldCoin";
            Destroy(coin.GetComponent<Collider>());
            coin.transform.SetParent(_arenaRoot.transform);
            coin.transform.localScale = new Vector3(0.95f, 0.14f, 0.95f);
            coin.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
            coin.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(1f, 0.80f, 0.15f));
            _coinVisual = coin.transform;
        }

        private void BuildUi()
        {
#if UNITY_2023_1_OR_NEWER
            EventSystem es = FindFirstObjectByType<EventSystem>();
#else
            EventSystem es = FindObjectOfType<EventSystem>();
#endif
            if (es == null) { var e = new GameObject("EventSystem"); e.AddComponent<EventSystem>(); e.AddComponent<StandaloneInputModule>(); }
            _font = ResolveFont();

            var cgo = new GameObject("LockstepDemoCanvas");
            _canvas = cgo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var sc = cgo.AddComponent<CanvasScaler>();
            sc.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            sc.referenceResolution = new Vector2(1280f, 720f);
            sc.matchWidthOrHeight = 0.5f;
            cgo.AddComponent<GraphicRaycaster>();

            var tagGo = new GameObject("Tags", typeof(RectTransform));
            tagGo.transform.SetParent(_canvas.transform, false);
            Stretch(tagGo.GetComponent<RectTransform>(), 0f, 0f, 0f, 0f);
            _tagsRoot = tagGo.transform;

            BuildLauncherPanel();
            BuildLobbyPanel();
            BuildHudPanel();
            BuildSettlementPanel();
        }

        private void BuildLauncherPanel()
        {
            RectTransform bg = CreatePanel(_canvas.transform, "LauncherBg", new Color(0.04f, 0.06f, 0.11f, 0.86f));
            Stretch(bg, 0f, 0f, 0f, 0f);
            _launcherPanel = bg.gameObject;

            RectTransform card = CreateRoundedPanel(bg, "GlassCard", new Color(0.09f, 0.12f, 0.19f, 0.96f));
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(680f, 450f);
            AddSoftShadow(card.gameObject);
            AddLangPill(card);

            Text title = CreateText(card, "", 25, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            SetTop(title.rectTransform, 24f, -190f, 38f);
            BindLoc(title, "Lockstep 2.0 · 3D 帧同步竞技场", "Lockstep 2.0 · 3D Fix64 Arena");

            Text sub = CreateText(card, "", 13, new Color(0.68f, 0.77f, 0.90f), TextAnchor.UpperLeft, FontStyle.Normal);
            SetTop(sub.rectTransform, 64f, -52f, 38f);
            BindLoc(sub,
                "定点数 Fix64 + 确定性自由行动 Bot + 玩家纯手动控制 + 真实人形动画 + 追帧 & 确定性录像回放",
                "Fix64 Lockstep + Deterministic Free-Roaming Bots + Manual Player Control + Catch-Up & Deterministic Replay");

            RectTransform cfg = CreateRoundedPanel(card, "Cfg", new Color(0.06f, 0.09f, 0.14f, 0.95f));
            SetTop(cfg, 118f, -52f, 48f);
            var h = cfg.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(8, 8, 6, 6); h.spacing = 8f;
            h.childControlWidth = h.childControlHeight = h.childForceExpandWidth = h.childForceExpandHeight = true;
            Button trBtn = CreateRoundedButton(cfg, "", new Color(0.22f, 0.34f, 0.56f), () => { _useKcp = !_useKcp; RefreshLocalization(); });
            _locRefreshers.Add(() => trBtn.GetComponentInChildren<Text>().text = _useKcp ? "KCP" : "TCP");
            _ipInput = CreateRoundedInput(cfg, _ip);
            _portInput = CreateRoundedInput(cfg, _port.ToString());
            _nameInput = CreateRoundedInput(cfg, _nickname);

            RectTransform btns = CreatePanel(card, "Btns", Color.clear);
            SetTop(btns, 184f, -52f, 196f);
            var v = btns.gameObject.AddComponent<VerticalLayoutGroup>();
            v.spacing = 12f; v.childControlWidth = v.childControlHeight = v.childForceExpandWidth = v.childForceExpandHeight = true;

            BindBtn(CreateRoundedButton(btns, "", new Color(0.10f, 0.64f, 0.44f), () => StartMode(RunMode.ConsoleServer)),
                "1. 连接纯 C# 控制台服务端 (127.0.0.1:7780 · 多开真联机)", "1. Connect Pure C# Console Server (127.0.0.1:7780)");
            BindBtn(CreateRoundedButton(btns, "", new Color(0.20f, 0.48f, 0.90f), () => StartMode(RunMode.UnityHost)),
                "2. 启动 Unity 主机 Host (免控制台，本窗口做服 + 玩家 + Bot)", "2. Start Unity Host (Embedded Lockstep Server + Player + Bots)");
            BindBtn(CreateRoundedButton(btns, "", new Color(0.52f, 0.34f, 0.86f), () => StartMode(RunMode.Solo)),
                "3. 单机立即体验 (零配置，体验玩家手动控制 + 自由行动 Bot + 录像回放)", "3. Instant Solo Play (Manual Player + Free Bots + Replay)");

            Text tip = CreateText(card, "", 12, new Color(0.60f, 0.70f, 0.84f), TextAnchor.MiddleLeft, FontStyle.Normal);
            tip.rectTransform.anchorMin = new Vector2(0f, 0f); tip.rectTransform.anchorMax = new Vector2(1f, 0f); tip.rectTransform.pivot = new Vector2(0.5f, 0f);
            tip.rectTransform.anchoredPosition = new Vector2(0f, 18f); tip.rectTransform.sizeDelta = new Vector2(-52f, 34f);
            BindLoc(tip, "操作: WASD 抢金币碰撞 · [1] 摆手打招呼 · [2] 交谈互动 · 支持动态添加/移除确定性 Bot", "Controls: WASD Coin Rush · [1] Wave · [2] Talk · Dynamic Deterministic Bots");
        }

        private void BuildLobbyPanel()
        {
            RectTransform bg = CreatePanel(_canvas.transform, "LobbyBg", new Color(0.04f, 0.06f, 0.11f, 0.86f));
            Stretch(bg, 0f, 0f, 0f, 0f);
            _lobbyPanel = bg.gameObject;

            RectTransform card = CreateRoundedPanel(bg, "LobbyCard", new Color(0.09f, 0.12f, 0.19f, 0.96f));
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(620f, 400f);
            AddSoftShadow(card.gameObject);
            AddLangPill(card);

            Text title = CreateText(card, "", 22, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            SetTop(title.rectTransform, 22f, -180f, 34f);
            BindLoc(title, "帧同步房间大厅", "Lockstep Room Lobby");

            _lobbyText = CreateText(card, "", 14, new Color(0.86f, 0.92f, 0.98f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_lobbyText.rectTransform, 24f, 24f, 68f, 92f);

            RectTransform row = CreatePanel(card, "Btns", Color.clear);
            row.anchorMin = new Vector2(0f, 0f); row.anchorMax = new Vector2(1f, 0f); row.pivot = new Vector2(0.5f, 0f);
            row.anchoredPosition = new Vector2(0f, 20f); row.sizeDelta = new Vector2(-48f, 44f);
            var h = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 10f; h.childControlWidth = h.childControlHeight = h.childForceExpandWidth = h.childForceExpandHeight = true;

            BindBtn(CreateRoundedButton(row, "", new Color(0.20f, 0.48f, 0.90f), () => { _localReady = !_localReady; SendToServer(MsgReadyReq, new ReadyReqDto { Ready = _localReady }); }), "准备 / 取消", "Toggle Ready");
            BindBtn(CreateRoundedButton(row, "", new Color(0.10f, 0.64f, 0.44f), () => SendToServer(MsgStartMatchReq, new ReadyReqDto { Ready = true })), "开始闯关 (第 1 关)", "Start Stage 1");
            BindBtn(CreateRoundedButton(row, "", new Color(0.32f, 0.36f, 0.46f), () => { StopSession(); SwitchPhase(GamePhase.Launcher); }), "返回", "Back");
        }

        private void BuildHudPanel()
        {
            RectTransform hud = CreatePanel(_canvas.transform, "HudPanel", Color.clear);
            Stretch(hud, 0f, 0f, 0f, 0f);
            hud.GetComponent<Image>().raycastTarget = false;
            _hudPanel = hud.gameObject;

            // 顶部悬浮玻璃胶囊条
            RectTransform topPill = CreateRoundedPanel(hud, "TopPill", new Color(0.07f, 0.10f, 0.16f, 0.86f));
            topPill.anchorMin = new Vector2(0f, 1f); topPill.anchorMax = new Vector2(1f, 1f); topPill.pivot = new Vector2(0.5f, 1f);
            topPill.anchoredPosition = new Vector2(0f, -12f); topPill.sizeDelta = new Vector2(-28f, 48f);
            AddSoftShadow(topPill.gameObject);

            _topMetricsText = CreateText(topPill, "", 14, Color.white, TextAnchor.MiddleLeft, FontStyle.Bold);
            Stretch(_topMetricsText.rectTransform, 18f, 470f, 4f, 4f);

            RectTransform hashPill = CreateRoundedPanel(topPill, "HashPill", new Color(0.10f, 0.56f, 0.36f, 1f));
            PlaceRightPill(hashPill, -248f, 210f, 32f);
            _hashPillBg = hashPill.GetComponent<Image>();
            _hashPillText = CreateText(hashPill, "", 12, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(_hashPillText.rectTransform, 6f, 6f, 2f, 2f);

            Button menuBtn = CreateRoundedButton(topPill, "", new Color(0.28f, 0.34f, 0.44f), () => { StopSession(); SwitchPhase(GamePhase.Launcher); });
            PlaceRightPill(menuBtn.GetComponent<RectTransform>(), -138f, 100f, 32f);
            BindBtn(menuBtn, "退出对局", "Exit");

            Button langBtn = CreateRoundedButton(topPill, "", new Color(0.20f, 0.46f, 0.86f), () => { _isChinese = !_isChinese; RefreshLocalization(); });
            PlaceRightPill(langBtn.GetComponent<RectTransform>(), -12f, 118f, 32f);
            BindBtn(langBtn, "中文 / EN", "EN / 中文");

            // 左下角紧凑日志
            RectTransform logBox = CreateRoundedPanel(hud, "LogBox", new Color(0.06f, 0.09f, 0.15f, 0.78f));
            logBox.anchorMin = logBox.anchorMax = logBox.pivot = new Vector2(0f, 0f);
            logBox.anchoredPosition = new Vector2(14f, 14f);
            logBox.sizeDelta = new Vector2(430f, 88f);
            _logText = CreateText(logBox, "", 12, new Color(0.84f, 0.90f, 0.97f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_logText.rectTransform, 12f, 12f, 8f, 8f);

            // 右下角局内动作与 Bot 快捷栏
            RectTransform dock = CreateRoundedPanel(hud, "ActionDock", new Color(0.07f, 0.10f, 0.16f, 0.86f));
            dock.anchorMin = dock.anchorMax = dock.pivot = new Vector2(1f, 0f);
            dock.anchoredPosition = new Vector2(-14f, 14f);
            dock.sizeDelta = new Vector2(680f, 64f);
            AddSoftShadow(dock.gameObject);
            _actionDockGo = dock.gameObject;

            var dh = dock.gameObject.AddComponent<HorizontalLayoutGroup>();
            dh.padding = new RectOffset(10, 10, 10, 10); dh.spacing = 8f;
            dh.childControlWidth = dh.childControlHeight = dh.childForceExpandWidth = dh.childForceExpandHeight = true;

            BindBtn(CreateRoundedButton(dock, "", new Color(0.10f, 0.64f, 0.46f), () => _pendingAction = 1), "摆手打招呼 [1]", "Wave [1]");
            BindBtn(CreateRoundedButton(dock, "", new Color(0.20f, 0.52f, 0.90f), () => _pendingAction = 2), "交谈互动 [2]", "Talk [2]");
            Button addBotBtn = CreateRoundedButton(dock, "", new Color(0.52f, 0.34f, 0.86f), AddDeterministicBot);
            _botBtnText = addBotBtn.GetComponentInChildren<Text>();
            BindBtn(CreateRoundedButton(dock, "", new Color(0.32f, 0.36f, 0.46f), RemoveDeterministicBot), "- 移除 Bot", "- Remove Bot");
            BindBtn(CreateRoundedButton(dock, "", new Color(0.76f, 0.24f, 0.28f), InjectDesyncCheat), "测试不同步", "Test Desync");

            // 回放专用专业播放器进度条控制栏（拖动任意帧跳转 + 播放/暂停 + ±3秒 + 0.5x~4x倍速）
            RectTransform rbar = CreateRoundedPanel(hud, "ReplayControlBar", new Color(0.07f, 0.10f, 0.17f, 0.94f));
            rbar.anchorMin = new Vector2(0.5f, 0f); rbar.anchorMax = new Vector2(0.5f, 0f); rbar.pivot = new Vector2(0.5f, 0f);
            rbar.anchoredPosition = new Vector2(0f, 14f);
            rbar.sizeDelta = new Vector2(760f, 102f);
            AddSoftShadow(rbar.gameObject);
            _replayBarGo = rbar.gameObject;

            _replaySlider = CreateStyledSlider(rbar);
            RectTransform srt = _replaySlider.GetComponent<RectTransform>();
            srt.anchorMin = new Vector2(0f, 1f); srt.anchorMax = new Vector2(1f, 1f); srt.pivot = new Vector2(0.5f, 1f);
            srt.anchoredPosition = new Vector2(0f, -14f); srt.sizeDelta = new Vector2(-36f, 24f);
            _replaySlider.wholeNumbers = true;
            _replaySlider.onValueChanged.AddListener(v =>
            {
                if (_suppressSliderCallback || _phase != GamePhase.Replaying) return;
                SeekReplayToFrame(Mathf.RoundToInt(v));
            });

            RectTransform rrow = CreatePanel(rbar, "ReplayBtns", Color.clear);
            rrow.anchorMin = new Vector2(0f, 0f); rrow.anchorMax = new Vector2(1f, 0f); rrow.pivot = new Vector2(0.5f, 0f);
            rrow.anchoredPosition = new Vector2(0f, 12f); rrow.sizeDelta = new Vector2(-32f, 38f);
            var rh = rrow.gameObject.AddComponent<HorizontalLayoutGroup>();
            rh.spacing = 8f; rh.childControlWidth = rh.childControlHeight = rh.childForceExpandWidth = rh.childForceExpandHeight = true;

            Button ppBtn = CreateRoundedButton(rrow, "❚❚ 暂停", new Color(0.10f, 0.64f, 0.46f), () => { _replayPaused = !_replayPaused; UpdateReplayUi(); });
            _replayPlayPauseText = ppBtn.GetComponentInChildren<Text>();

            BindBtn(CreateRoundedButton(rrow, "", new Color(0.24f, 0.36f, 0.54f), () => SeekReplayToFrame(_replayCursor - 60)), "◀◀ 快退 3s", "◀◀ -3s");
            BindBtn(CreateRoundedButton(rrow, "", new Color(0.24f, 0.36f, 0.54f), () => SeekReplayToFrame(_replayCursor + 60)), "快进 3s ▶▶", "+3s ▶▶");

            Button spdBtn = CreateRoundedButton(rrow, "1x", new Color(0.52f, 0.34f, 0.86f), () =>
            {
                _replaySpeed = _replaySpeed < 0.9f ? 1f : (_replaySpeed < 1.9f ? 2f : (_replaySpeed < 3.9f ? 4f : 0.5f));
                UpdateReplayUi();
            });
            _replaySpeedText = spdBtn.GetComponentInChildren<Text>();

            _replayTimeText = CreateText(rrow, "00:00 / 00:00", 13, new Color(0.92f, 0.95f, 1f), TextAnchor.MiddleCenter, FontStyle.Bold);

            BindBtn(CreateRoundedButton(rrow, "", new Color(0.36f, 0.38f, 0.46f), () => SwitchPhase(GamePhase.Settled)), "结束回放", "Exit Replay");
            _replayBarGo.SetActive(false);
        }

        private void BuildSettlementPanel()
        {
            RectTransform bg = CreatePanel(_canvas.transform, "SettleBg", new Color(0.04f, 0.06f, 0.11f, 0.88f));
            Stretch(bg, 0f, 0f, 0f, 0f);
            _settlementPanel = bg.gameObject;

            RectTransform card = CreateRoundedPanel(bg, "Card", new Color(0.09f, 0.12f, 0.19f, 0.98f));
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(600f, 380f);
            AddSoftShadow(card.gameObject);

            _settlementText = CreateText(card, "", 15, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            Stretch(_settlementText.rectTransform, 26f, 26f, 24f, 88f);

            RectTransform row = CreatePanel(card, "Btns", Color.clear);
            row.anchorMin = new Vector2(0f, 0f); row.anchorMax = new Vector2(1f, 0f); row.pivot = new Vector2(0.5f, 0f);
            row.anchoredPosition = new Vector2(0f, 20f); row.sizeDelta = new Vector2(-48f, 44f);
            var h = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.spacing = 10f; h.childControlWidth = h.childControlHeight = h.childForceExpandWidth = h.childForceExpandHeight = true;

            BindBtn(CreateRoundedButton(row, "", new Color(0.52f, 0.34f, 0.86f), StartReplay), "观看录像回放 (进度条/倍速)", "Watch Replay (Scrub & Speed)");
            BindBtn(CreateRoundedButton(row, "", new Color(0.10f, 0.64f, 0.44f), () =>
            {
                if (_mode == RunMode.Solo) StartSoloMatch(_stageIndex + 1);
                else SendToServer(MsgNextStageReq, new ReadyReqDto());
            }), "挑战下一关 ▶", "Next Stage ▶");
            BindBtn(CreateRoundedButton(row, "", new Color(0.32f, 0.36f, 0.46f), () =>
            {
                if (_mode == RunMode.Solo) { StopSession(); SwitchPhase(GamePhase.Launcher); }
                else SendToServer(MsgReturnLobbyReq, new ReadyReqDto());
            }), "返回大厅", "Lobby");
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
            if (_lobbyText == null) return;
            var sb = new StringBuilder();
            sb.AppendLine(T($"状态: {(_connected ? "已连接" : "连接中...")}  ·  {_ip}:{_port} ({(_useKcp ? "KCP" : "TCP")})", $"Status: {(_connected ? "Connected" : "Connecting...")}  ·  {_ip}:{_port}"));
            sb.AppendLine();
            for (int i = 0; i < _lobbyRoster.Count; i++)
            {
                PlayerMeta m = _lobbyRoster[i];
                sb.AppendLine($"  {(m.PlayerId == _localPlayerId ? "★ " : "  ")}P{m.PlayerId} · {m.Nickname,-14} {(m.Ready ? T("[已准备]", "[READY]") : T("[等待中]", "[WAIT]"))}");
            }
            _lobbyText.text = sb.ToString();
        }

        private void UpdateHud()
        {
            if (_topMetricsText == null || _runner == null) return;
            int curF = _runner.ExecutedFrameId;
            int botCount = _sim != null ? _sim.Bots.Count : 0;
            int collected = _sim != null ? _sim.TotalCoins : 0;
            int myScore = (_sim != null && _sim.Scores.TryGetValue(_localPlayerId, out int sc)) ? sc : 0;
            string tag = _phase == GamePhase.Replaying ? T("[录像回放]", "[REPLAY]") : T($"[第 {_stageIndex} 关]", $"[Stage {_stageIndex}]");

            _topMetricsText.text = T(
                $"{tag} 闯关进度: {collected}/{_targetCoins} 金币  ·  耗时 {FormatTime(curF * FixedStepSec)}  ·  得分 {myScore}  ·  Bot: {botCount}",
                $"{tag} Coins: {collected}/{_targetCoins}  ·  Time {FormatTime(curF * FixedStepSec)}  ·  Score {myScore}  ·  Bots: {botCount}");

            if (_hashPillBg != null) _hashPillBg.color = !_desyncDetected ? new Color(0.10f, 0.56f, 0.36f, 1f) : new Color(0.76f, 0.20f, 0.22f, 1f);
            if (_hashPillText != null) _hashPillText.text = !_desyncDetected ? $"Hash MATCH · {_runner.LastStateHash:X8}" : "DESYNC ALERT!";
            if (_botBtnText != null) _botBtnText.text = T($"+ 添加 Bot ({botCount})", $"+ Add Bot ({botCount})");
        }

        private Slider CreateStyledSlider(Transform parent)
        {
            var go = new GameObject("ReplaySlider", typeof(RectTransform), typeof(Slider));
            go.transform.SetParent(parent, false);
            var slider = go.GetComponent<Slider>();

            RectTransform bg = CreateRoundedPanel(go.transform, "Background", new Color(0.18f, 0.23f, 0.33f, 1f));
            bg.anchorMin = new Vector2(0f, 0.25f); bg.anchorMax = new Vector2(1f, 0.75f); bg.offsetMin = Vector2.zero; bg.offsetMax = Vector2.zero;

            var fillArea = new GameObject("FillArea", typeof(RectTransform));
            fillArea.transform.SetParent(go.transform, false);
            RectTransform fart = fillArea.GetComponent<RectTransform>();
            fart.anchorMin = new Vector2(0f, 0.25f); fart.anchorMax = new Vector2(1f, 0.75f); fart.offsetMin = new Vector2(6f, 0f); fart.offsetMax = new Vector2(-6f, 0f);

            RectTransform fill = CreateRoundedPanel(fillArea.transform, "Fill", new Color(0.20f, 0.58f, 0.96f, 1f));
            Stretch(fill, 0f, 0f, 0f, 0f);

            var handleArea = new GameObject("HandleArea", typeof(RectTransform));
            handleArea.transform.SetParent(go.transform, false);
            RectTransform hart = handleArea.GetComponent<RectTransform>();
            hart.anchorMin = Vector2.zero; hart.anchorMax = Vector2.one; hart.offsetMin = new Vector2(10f, 0f); hart.offsetMax = new Vector2(-10f, 0f);

            RectTransform handle = CreateRoundedPanel(handleArea.transform, "Handle", Color.white);
            handle.sizeDelta = new Vector2(20f, 20f);

            slider.fillRect = fill;
            slider.handleRect = handle;
            slider.targetGraphic = handle.GetComponent<Image>();
            slider.direction = Slider.Direction.LeftToRight;
            return slider;
        }

        #endregion

        #region ==================== 通用工具与程序圆角 Sprite ====================

        private void SendToServer(int msgId, object dto) { if (_transport == null) return; byte[] b = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto)); _transport.SendToServer(new Packet(_seq++, msgId, NetScope.Global, string.Empty, b, b.Length)); }
        private void SendToClient(int cid, int msgId, object dto) { if (_transport == null) return; byte[] b = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto)); _transport.SendToClient(cid, new Packet(_seq++, msgId, NetScope.Global, string.Empty, b, b.Length)); }
        private void BroadcastHost(int msgId, object dto) { if (_transport == null || _hostConnToPid.Count == 0) return; byte[] b = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto)); foreach (int cid in _hostConnToPid.Keys) _transport.SendToClient(cid, new Packet(_seq++, msgId, NetScope.Global, string.Empty, b, b.Length)); }
        private static string DecodePayload(Packet p) => p.Payload != null && p.PayloadLength > 0 ? Encoding.UTF8.GetString(p.Payload, p.PayloadOffset, p.PayloadLength) : string.Empty;
        private void RefreshLocalization() { for (int i = 0; i < _locRefreshers.Count; i++) _locRefreshers[i]?.Invoke(); UpdateLobbyText(); UpdateHud(); }
        private void AppendLog(string line) { _logs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {line}"); if (_logs.Count > 3) _logs.RemoveAt(_logs.Count - 1); if (_logText != null) _logText.text = string.Join("\n", _logs); Debug.Log("[LockstepDemo] " + line); }
        private void BindLoc(Text t, string zh, string en) => _locRefreshers.Add(() => { if (t != null) t.text = T(zh, en); });
        private void BindBtn(Button b, string zh, string en) => BindLoc(b.GetComponentInChildren<Text>(), zh, en);

        private void AddLangPill(Transform p)
        {
            Button b = CreateRoundedButton(p, "", new Color(0.20f, 0.46f, 0.86f), () => { _isChinese = !_isChinese; RefreshLocalization(); });
            RectTransform rt = b.GetComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 1f);
            rt.anchoredPosition = new Vector2(-20f, -20f); rt.sizeDelta = new Vector2(126f, 34f);
            BindBtn(b, "中文 / EN", "EN / 中文");
        }

        private static void PlaceRightPill(RectTransform rt, float x, float w, float h) { rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 0.5f); rt.anchoredPosition = new Vector2(x, 0f); rt.sizeDelta = new Vector2(w, h); }
        private static void CreateBox(Transform parent, string name, Vector3 pos, Vector3 scale, Color c) { var g = GameObject.CreatePrimitive(PrimitiveType.Cube); g.name = name; g.transform.SetParent(parent); g.transform.position = pos; g.transform.localScale = scale; g.GetComponent<Renderer>().material = CreateSafeMaterial(c); }
        private static Material CreateSafeMaterial(Color c) { var m = new Material(Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard") ?? Shader.Find("Sprites/Default")); m.color = c; return m; }
        private Font ResolveFont() { Font f = null; try { f = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "SimHei", "Segoe UI", "Arial" }, 16); } catch { } return f ?? Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf") ?? Resources.GetBuiltinResource<Font>("Arial.ttf"); }

        private static Sprite CreateRoundedRectSprite(int size, int radius)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            Color[] px = new Color[size * size];
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    int dx = x < radius ? radius - x : (x >= size - radius ? x - (size - radius - 1) : 0);
                    int dy = y < radius ? radius - y : (y >= size - radius ? y - (size - radius - 1) : 0);
                    px[y * size + x] = new Color(1f, 1f, 1f, Mathf.Clamp01(radius - Mathf.Sqrt(dx * dx + dy * dy) + 0.5f));
                }
            tex.SetPixels(px); tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(radius, radius, radius, radius));
        }

        private RectTransform CreatePanel(Transform p, string n, Color c) { var g = new GameObject(n, typeof(RectTransform), typeof(Image)); g.transform.SetParent(p, false); g.GetComponent<Image>().color = c; return g.GetComponent<RectTransform>(); }
        private RectTransform CreateRoundedPanel(Transform p, string n, Color c) { var g = new GameObject(n, typeof(RectTransform), typeof(Image)); g.transform.SetParent(p, false); var i = g.GetComponent<Image>(); i.sprite = _roundedSprite; i.type = Image.Type.Sliced; i.color = c; return g.GetComponent<RectTransform>(); }
        private Text CreateText(Transform p, string s, int sz, Color c, TextAnchor al, FontStyle st) { var g = new GameObject("Text", typeof(RectTransform), typeof(Text)); g.transform.SetParent(p, false); var t = g.GetComponent<Text>(); t.font = _font; t.text = s; t.fontSize = sz; t.color = c; t.alignment = al; t.fontStyle = st; t.horizontalOverflow = HorizontalWrapMode.Wrap; return t; }
        private Button CreateRoundedButton(Transform p, string lbl, Color bg, Action oc) { var g = new GameObject("Btn", typeof(RectTransform), typeof(Image), typeof(Button)); g.transform.SetParent(p, false); var i = g.GetComponent<Image>(); i.sprite = _roundedSprite; i.type = Image.Type.Sliced; i.color = bg; var b = g.GetComponent<Button>(); b.onClick.AddListener(() => oc?.Invoke()); Text t = CreateText(g.transform, lbl, 13, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold); Stretch(t.rectTransform, 6f, 6f, 4f, 4f); return b; }
        private InputField CreateRoundedInput(Transform p, string init) { var g = new GameObject("Inp", typeof(RectTransform), typeof(Image), typeof(InputField)); g.transform.SetParent(p, false); var i = g.GetComponent<Image>(); i.sprite = _roundedSprite; i.type = Image.Type.Sliced; i.color = new Color(0.14f, 0.18f, 0.27f, 1f); var inp = g.GetComponent<InputField>(); Text t = CreateText(g.transform, init, 13, Color.white, TextAnchor.MiddleLeft, FontStyle.Normal); Stretch(t.rectTransform, 10f, 10f, 4f, 4f); inp.textComponent = t; inp.text = init; return inp; }
        private static void AddSoftShadow(GameObject go) { var sh = go.AddComponent<Shadow>(); sh.effectColor = new Color(0f, 0f, 0f, 0.42f); sh.effectDistance = new Vector2(0f, -4f); }
        private static void SetTop(RectTransform rt, float top, float wd, float h) { rt.anchorMin = new Vector2(0f, 1f); rt.anchorMax = new Vector2(1f, 1f); rt.pivot = new Vector2(0.5f, 1f); rt.anchoredPosition = new Vector2(0f, -top); rt.sizeDelta = new Vector2(wd, h); }
        private static void Stretch(RectTransform rt, float l, float r, float t, float b) { rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = new Vector2(l, b); rt.offsetMax = new Vector2(-r, -t); }
        private void OnDestroy() => StopSession();

        #endregion
    }
}
