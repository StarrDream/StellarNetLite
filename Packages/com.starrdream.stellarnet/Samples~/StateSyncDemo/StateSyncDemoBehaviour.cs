using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using StellarNet.Lite.HttpWeakNet.Client;
using StellarNet.Lite.HttpWeakNet.Shared;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.StateSync.Server;
using StellarNet.Lite.StateSync.Shared;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace StellarNet.Lite.Samples.StateSyncDemo
{
    /// <summary>
    /// StellarNet Lite 2.0 官方精品案例 1：状态同步 3D 社交广场（含自由行动 Bot + HTTP 弱联网资产/排行榜闭环）。
    /// - 玩家角色 100% 仅由玩家 WASD/方向键手动控制，绝对不自动乱跑
    /// - 支持随时点击「+ 添加 Bot / - 移除 Bot」生成自由漫步、停顿待机、随机摆手打招呼与交谈的 3D Bot
    /// - 100% 真实人形动画状态机（Idle / Walk / Wave 摆手打招呼 / Talk 交谈互动，applyRootMotion=false，移动立即打断动作）
    /// - 支持连接纯 C# 控制台服务端 (StateSync :7785 + HTTP :18080)、Unity 内置 Host 多开联机，或单机立即体验
    /// - 零 TMP 依赖（内置 UnityEngine.UI.Text + 程序圆角玻璃拟态 UI + 一键中英文切换）
    /// </summary>
    public sealed class StateSyncDemoBehaviour : MonoBehaviour
    {
        private const int MsgPlazaJoin = 9701;
        private const int MsgPlazaWelcome = 9702;
        private const int MsgPlazaMove = 9703;
        private const int MsgPlazaSnapshot = 9704;
        private const int MsgPlazaChat = 9705;
        private const int MsgPlazaAddBot = 9706;
        private const int MsgPlazaRemoveBot = 9707;

        [Header("3D 角色与动画素材 (由场景自动绑定)")]
        [SerializeField] private GameObject characterModelPrefab;
        [SerializeField] private RuntimeAnimatorController socialAnimatorController;

        private enum RunMode { None, ConsoleServer, UnityHost, OfflineLocal }

        // ==================== HTTP 弱联网 DTO (对接纯 C# 控制台服 :18080) ====================
        [Serializable] private sealed class LoginReq { public string Account; }
        [Serializable] private sealed class LoginResp { public string Token; public string Account; public int Gold; public int Wins; public long Version; public int UnreadMailCount; }
        [Serializable] private sealed class ClaimMailReq { public string MailId; }
        [Serializable] private sealed class ClaimMailResp { public int RewardGold; public int TotalGold; public int RemainingMails; public long Version; public string Message; }
        [Serializable] private sealed class LeaderboardItem { public string Account; public int Gold; public int Wins; }
        [Serializable] private sealed class LeaderboardResp { public List<LeaderboardItem> Players = new List<LeaderboardItem>(); }

        // ==================== StateSync 2.0 协议 DTO (对接 :7785) ====================
        [Serializable] private sealed class PlazaJoinDto { public string Account; public string Skin; }
        [Serializable] private sealed class PlazaWelcomeDto { public int EntityId; public float AoiRadius; }
        [Serializable] private sealed class PlazaMoveDto { public float X; public float Z; public float Yaw; public byte AnimState; public string BubbleText; }
        [Serializable] private sealed class PlazaChatDto { public string Sender; public string Text; }
        [Serializable] private sealed class PlazaEntitySnapDto { public int EntityId; public string Account; public bool IsBot; public byte[] QuantizedState; public byte AnimState; public string BubbleText; }
        [Serializable] private sealed class PlazaSnapshotBatchDto { public int ServerTick; public int VisibleCount; public int TotalOnline; public int BotCount; public List<PlazaEntitySnapDto> Entities = new List<PlazaEntitySnapDto>(); }

        private sealed class AvatarActor
        {
            public int EntityId;
            public string DisplayName;
            public bool IsLocalPlayer;
            public bool IsBot;
            public GameObject Root;
            public Animator Animator;
            public Text NameLabel;
            public Text BubbleLabel;
            public Image BubbleBg;
            public float BubbleHideAt;

            public Vector3 Position;
            public Vector3 TargetPosition;
            public float Yaw;
            public Quaternion TargetRotation = Quaternion.identity;
            public byte AnimState; // 0=Idle, 1=Walk, 2=Wave, 3=Talk
            public byte LastPlayedAnim = 255;
            public float EmoteLockUntil;

            // Bot 自主漫游状态
            public Vector3 BotWaypoint;
            public float BotDecisionTimer;
            public bool BotMoving;
        }

        private sealed class HostClientRecord
        {
            public int ConnId;
            public int EntityId;
            public string Account;
            public bool IsBot;
            public NetVector3 Pos;
            public float Yaw;
            public byte AnimState;
            public string BubbleText = string.Empty;
            public float BubbleExpireAt;
            // Bot 权威漫游数据 (仅 Host 服务端逻辑使用)
            public Vector3 BotWaypoint;
            public bool BotMoving;
            public float BotDecisionTimer;
            public float BotEmoteUntil;
        }

        // ==================== 运行状态 ====================
        private RunMode _mode = RunMode.None;
        private bool _isChinese = true;
        private bool _useKcp = true;
        private string _ip = "127.0.0.1";
        private int _plazaPort = 7785;
        private string _httpUrl = "http://127.0.0.1:18080";
        private string _account = "Explorer";

        // 传输与 Host 内置 StateSync 2.0 AOI
        private GameObject _transportGo;
        private INetworkTransport _transport;
        private uint _seq = 1;
        private readonly SpatialGridAoi _hostAoi = new SpatialGridAoi(cellSize: 6f);
        private readonly List<int> _hostVisibleScratch = new List<int>(64);
        private readonly Dictionary<int, HostClientRecord> _hostByConn = new Dictionary<int, HostClientRecord>();
        private readonly Dictionary<int, HostClientRecord> _hostByEntity = new Dictionary<int, HostClientRecord>();
        private readonly List<HostClientRecord> _hostBots = new List<HostClientRecord>();
        private int _hostNextEntityId = 100;
        private int _hostNextBotId = 500;
        private int _hostTick;
        private float _hostSnapAccum;

        // 客户端与本地角色
        private int _localEntityId = 1;
        private AvatarActor _localActor;
        private readonly Dictionary<int, AvatarActor> _remoteActors = new Dictionary<int, AvatarActor>();
        private readonly List<AvatarActor> _bots = new List<AvatarActor>(); // 仅 OfflineLocal 模式使用，在线模式全部由服务端权威同步!
        private int _nextBotId = 500;
        private int _syncedBotCount;
        private float _moveSendAccum;
        private string _pendingBubbleToSync = string.Empty;
        private int _aoiVisibleCount = 1;
        private int _aoiTotalCount = 1;
        private int _quantizedBytes = 28;
        private bool _onlineConnected;

        // HTTP 弱联网状态
        private StellarNetHttpClient _httpClient;
        private bool _httpOnline;
        private int _gold = 1000;
        private int _unreadMails = 1;
        private long _dbVersion = 1;

        // 3D 场景与相机
        private GameObject _worldRoot;
        private Camera _cam;

        // UI
        private Font _font;
        private Sprite _roundedSprite;
        private Canvas _canvas;
        private Transform _worldTagsRoot;
        private GameObject _launcherPanel;
        private GameObject _hudRoot;
        private GameObject _httpDrawer;

        private InputField _ipInput;
        private InputField _portInput;
        private InputField _nameInput;
        private InputField _chatInput;
        private Text _topInfoText;
        private Text _logText;
        private Text _httpInfoText;
        private Text _botCountText;

        private readonly List<string> _logs = new List<string>();
        private readonly List<Action> _locRefreshers = new List<Action>();

        private static readonly int AnimIdle = Animator.StringToHash("Idle");
        private static readonly int AnimWalk = Animator.StringToHash("Walk");
        private static readonly int AnimWave = Animator.StringToHash("Wave");
        private static readonly int AnimDance = Animator.StringToHash("Dance");

        private static readonly string[] BotNames = { "Luna", "Nova", "Kai", "Mira", "Orion", "Vega", "Echo", "Sora" };
        private static readonly Color[] AccentPalette =
        {
            new Color(0.16f, 0.82f, 0.56f),
            new Color(0.24f, 0.64f, 0.98f),
            new Color(0.96f, 0.62f, 0.22f),
            new Color(0.76f, 0.42f, 0.96f),
            new Color(0.96f, 0.80f, 0.22f),
            new Color(0.95f, 0.38f, 0.52f)
        };

        private string T(string zh, string en) => _isChinese ? zh : en;

        private void Awake()
        {
            Application.runInBackground = true;
            _account = "Player_" + UnityEngine.Random.Range(10, 99);
            _roundedSprite = CreateRoundedRectSprite(64, 14);
        }

        private void Start()
        {
            Build3DPlaza();
            BuildUi();
            _hudRoot.SetActive(false);
            _launcherPanel.SetActive(true);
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
                else if (string.Equals(a, "--port", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length && int.TryParse(args[++i], out int p)) _plazaPort = p;
                else if (string.Equals(a, "--name", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length) _account = args[++i];
            }
            if (string.Equals(modeArg, "host", StringComparison.OrdinalIgnoreCase)) _ = StartSessionAsync(RunMode.UnityHost);
            else if (string.Equals(modeArg, "client", StringComparison.OrdinalIgnoreCase)) _ = StartSessionAsync(RunMode.ConsoleServer);
            else if (string.Equals(modeArg, "local", StringComparison.OrdinalIgnoreCase)) _ = StartSessionAsync(RunMode.OfflineLocal);
        }

        #region ==================== 启动与联机 ====================

        private async Task StartSessionAsync(RunMode mode)
        {
            StopSession();
            if (_ipInput != null && !string.IsNullOrWhiteSpace(_ipInput.text)) _ip = _ipInput.text.Trim();
            if (_portInput != null && int.TryParse(_portInput.text.Trim(), out int p) && p > 0 && p <= 65535) _plazaPort = p;
            if (_nameInput != null && !string.IsNullOrWhiteSpace(_nameInput.text)) _account = _nameInput.text.Trim();
            _httpUrl = $"http://{_ip}:18080";

            _mode = mode;
            _launcherPanel.SetActive(false);
            _hudRoot.SetActive(true);
            _httpDrawer.SetActive(false);

            // 创建玩家本人角色（严格仅玩家手动控制！）
            _localActor = SpawnActor(1, _account, isLocal: true, isBot: false, new Vector3(0f, 0f, -2f), AccentPalette[0]);
            _syncedBotCount = 0;

            if (mode == RunMode.ConsoleServer || mode == RunMode.UnityHost)
            {
                _transportGo = new GameObject("StateSyncTransport");
                _transport = _useKcp
                    ? (INetworkTransport)_transportGo.AddComponent<KcpTransportProvider>()
                    : (INetworkTransport)_transportGo.AddComponent<TcpTransportProvider>();
                _transport.ApplyConfig(new NetConfig { Ip = _ip, Port = (ushort)_plazaPort, TickRate = 20 });

                if (mode == RunMode.UnityHost)
                {
                    _hostByConn.Clear();
                    _hostByEntity.Clear();
                    _hostBots.Clear();
                    _hostAoi.Clear();
                    _hostNextEntityId = 100;
                    _hostNextBotId = 500;
                    // Host 服务端权威预置 2 个 Bot，所有客户端通过快照看到完全一样的 Bot！
                    SpawnHostAuthoritativeBot();
                    SpawnHostAuthoritativeBot();
                    _transport.OnServerClientDisconnectedEvent += OnHostDisconnected;
                    _transport.OnServerReceivePacketEvent += OnHostReceive;
                }

                _transport.OnClientConnectedEvent += () =>
                {
                    _onlineConnected = true;
                    SendClientPacket(MsgPlazaJoin, new PlazaJoinDto { Account = _account, Skin = "humanf" });
                    AppendLog(T($"[StateSync 2.0 已连接] {_ip}:{_plazaPort} ({(_useKcp ? "KCP" : "TCP")})，全端权威同步已启用！",
                        $"[StateSync 2.0 Connected] {_ip}:{_plazaPort} ({(_useKcp ? "KCP" : "TCP")}) authoritative sync active!"));
                };
                _transport.OnClientDisconnectedEvent += () =>
                {
                    _onlineConnected = false;
                    AppendLog(T("[网络提示] StateSync 连接已断开。", "[Network] StateSync disconnected."));
                };
                _transport.OnClientReceivePacketEvent += OnClientReceive;

                if (mode == RunMode.UnityHost) _transport.StartHost();
                else _transport.StartClient();

                await TryHttpLoginAsync();
            }
            else
            {
                // 纯单机离线模式：本地创建 2 个自由行动 Bot
                AddFreeRoamingBot();
                AddFreeRoamingBot();
                AppendLog(T("[单机体验就绪] WASD 控制你的角色移动，[1] 摆手打招呼，[2] 交谈互动，可随时增删自由行动 Bot！",
                    "[Local Ready] WASD to steer your character, [1] Wave, [2] Talk, add/remove free-roaming Bots anytime!"));
            }

            RefreshLocalization();
        }

        private void StopSession()
        {
            if (_transport != null)
            {
                try { _transport.StopClient(); } catch { }
                try { _transport.StopServer(); } catch { }
            }
            if (_transportGo != null) { Destroy(_transportGo); _transportGo = null; _transport = null; }

            DestroyActor(_localActor);
            _localActor = null;
            foreach (var kv in _remoteActors) DestroyActor(kv.Value);
            _remoteActors.Clear();
            for (int i = 0; i < _bots.Count; i++) DestroyActor(_bots[i]);
            _bots.Clear();

            _onlineConnected = false;
            _httpOnline = false;
            _mode = RunMode.None;
        }

        #endregion

        #region ==================== 自由行动 Bot 管理 ====================

        private void AddFreeRoamingBot()
        {
            // 在线联机模式（纯 C# 控制台服 或 Unity Host）：统一发给服务端权威生成并同步给所有客户端！
            if (_mode == RunMode.ConsoleServer || _mode == RunMode.UnityHost)
            {
                if (_onlineConnected && _transport != null)
                {
                    SendClientPacket(MsgPlazaAddBot, new PlazaJoinDto());
                    AppendLog(T("[+ Bot] 已向服务端请求添加全端同步的自由行动 Bot...", "[+ Bot] Requested server to spawn synced Bot..."));
                }
                return;
            }

            // 纯单机离线模式：本地生成
            if (_bots.Count >= 8)
            {
                AppendLog(T("[提示] 广场最多同时存在 8 个自由行动 Bot。", "[Limit] Max 8 free-roaming Bots in plaza."));
                return;
            }

            int id = _nextBotId++;
            string name = "Bot · " + BotNames[_bots.Count % BotNames.Length];
            Color color = AccentPalette[(_bots.Count + 1) % AccentPalette.Length];
            Vector3 spawn = new Vector3(UnityEngine.Random.Range(-6.5f, 6.5f), 0f, UnityEngine.Random.Range(-3.5f, 3.5f));
            AvatarActor bot = SpawnActor(id, name, isLocal: false, isBot: true, spawn, color);
            bot.BotWaypoint = PickRandomPlazaPoint();
            bot.BotMoving = true;
            bot.BotDecisionTimer = UnityEngine.Random.Range(2f, 5f);
            _bots.Add(bot);

            ShowBubble(bot, T("你好呀!", "Hello!"), 2.2f);
            TriggerEmote(bot, 2);
            UpdateTopInfo();
            AppendLog(T($"[+ Bot] 已添加自由行动角色「{name}」（当前共 {_bots.Count} 个 Bot）", $"[+ Bot] Spawned free-roaming '{name}' (Total: {_bots.Count})"));
        }

        private void RemoveLastBot()
        {
            if (_mode == RunMode.ConsoleServer || _mode == RunMode.UnityHost)
            {
                if (_onlineConnected && _transport != null)
                {
                    SendClientPacket(MsgPlazaRemoveBot, new PlazaJoinDto());
                    AppendLog(T("[- Bot] 已向服务端请求移除 Bot...", "[- Bot] Requested server to remove Bot..."));
                }
                return;
            }

            if (_bots.Count == 0) return;
            AvatarActor last = _bots[_bots.Count - 1];
            _bots.RemoveAt(_bots.Count - 1);
            DestroyActor(last);
            UpdateTopInfo();
            AppendLog(T($"[- Bot] 已移除 {last.DisplayName}（剩余 {_bots.Count} 个 Bot）", $"[- Bot] Removed {last.DisplayName} (Remaining: {_bots.Count})"));
        }

        private void SpawnHostAuthoritativeBot()
        {
            if (_hostBots.Count >= 8) return;
            int id = _hostNextBotId++;
            var bot = new HostClientRecord
            {
                ConnId = -1,
                EntityId = id,
                Account = "Bot · " + BotNames[_hostBots.Count % BotNames.Length],
                IsBot = true,
                Pos = new NetVector3(UnityEngine.Random.Range(-5.5f, 5.5f), 0f, UnityEngine.Random.Range(-3.2f, 3.2f)),
                BotWaypoint = PickRandomPlazaPoint(),
                BotMoving = true,
                BotDecisionTimer = UnityEngine.Random.Range(2.5f, 5.0f),
                AnimState = 2,
                BotEmoteUntil = Time.time + 2.0f,
                BubbleText = T("你好呀!", "Hi!"),
                BubbleExpireAt = Time.time + 2.2f
            };
            _hostBots.Add(bot);
            _hostByEntity[bot.EntityId] = bot;
            _hostAoi.UpdateEntity(bot.EntityId, bot.Pos);
        }

        private void RemoveHostAuthoritativeBot()
        {
            if (_hostBots.Count == 0) return;
            HostClientRecord last = _hostBots[_hostBots.Count - 1];
            _hostBots.RemoveAt(_hostBots.Count - 1);
            _hostByEntity.Remove(last.EntityId);
            _hostAoi.RemoveEntity(last.EntityId);
        }

        private void TickHostAuthoritativeBots(float dt)
        {
            for (int i = 0; i < _hostBots.Count; i++)
            {
                HostClientRecord bot = _hostBots[i];
                if (Time.time > bot.BubbleExpireAt) bot.BubbleText = string.Empty;
                if (Time.time < bot.BotEmoteUntil) continue;

                bot.BotDecisionTimer -= dt;
                Vector3 cur = new Vector3(bot.Pos.X, 0f, bot.Pos.Z);
                if (bot.BotMoving)
                {
                    Vector3 diff = bot.BotWaypoint - cur;
                    diff.y = 0f;
                    float dist = diff.magnitude;
                    if (dist < 0.35f || bot.BotDecisionTimer <= 0f)
                    {
                        bot.BotMoving = false;
                        bot.BotDecisionTimer = UnityEngine.Random.Range(1.8f, 4.0f);
                        float roll = UnityEngine.Random.value;
                        if (roll < 0.38f)
                        {
                            bot.AnimState = 2;
                            bot.BotEmoteUntil = Time.time + 2.1f;
                            bot.BubbleText = T("你好!", "Hi!");
                            bot.BubbleExpireAt = Time.time + 2.1f;
                        }
                        else if (roll < 0.62f)
                        {
                            bot.AnimState = 3;
                            bot.BotEmoteUntil = Time.time + 2.8f;
                            bot.BubbleText = T("广场真热闹!", "Nice plaza!");
                            bot.BubbleExpireAt = Time.time + 2.6f;
                        }
                        else
                        {
                            bot.AnimState = 0;
                        }
                    }
                    else
                    {
                        Vector3 dir = diff / dist;
                        cur += dir * (2.8f * dt);
                        bot.Pos = new NetVector3(Mathf.Clamp(cur.x, -7.8f, 7.8f), 0f, Mathf.Clamp(cur.z, -4.6f, 4.6f));
                        bot.Yaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
                        bot.AnimState = 1;
                    }
                }
                else
                {
                    bot.AnimState = 0;
                    if (bot.BotDecisionTimer <= 0f)
                    {
                        bot.BotWaypoint = PickRandomPlazaPoint();
                        bot.BotMoving = true;
                        bot.BotDecisionTimer = UnityEngine.Random.Range(3.0f, 6.0f);
                    }
                }

                _hostAoi.UpdateEntity(bot.EntityId, bot.Pos);
            }
        }

        private void UpdateBots(float dt)
        {
            for (int i = 0; i < _bots.Count; i++)
            {
                AvatarActor bot = _bots[i];
                if (bot.Root == null) continue;

                // 动作锁定期间原地播放打招呼/交谈动画
                if (Time.time < bot.EmoteLockUntil)
                {
                    ApplyActorAnimation(bot, bot.AnimState);
                    continue;
                }

                bot.BotDecisionTimer -= dt;
                if (bot.BotMoving)
                {
                    Vector3 toTarget = bot.BotWaypoint - bot.Position;
                    toTarget.y = 0f;
                    float dist = toTarget.magnitude;
                    if (dist < 0.35f || bot.BotDecisionTimer <= 0f)
                    {
                        bot.BotMoving = false;
                        bot.BotDecisionTimer = UnityEngine.Random.Range(1.8f, 4.2f);
                        // 停下来时有 55% 概率面向玩家摆手打招呼或交谈互动！
                        float roll = UnityEngine.Random.value;
                        if (roll < 0.35f)
                        {
                            FaceLocalPlayer(bot);
                            TriggerEmote(bot, 2);
                            ShowBubble(bot, T("👋 嗨，你好!", "👋 Hey there!"), 2.2f);
                        }
                        else if (roll < 0.55f)
                        {
                            FaceLocalPlayer(bot);
                            TriggerEmote(bot, 3);
                            ShowBubble(bot, T("💬 广场真热闹!", "💬 Nice plaza!"), 2.6f);
                        }
                        else
                        {
                            bot.AnimState = 0;
                            ApplyActorAnimation(bot, 0);
                        }
                    }
                    else
                    {
                        Vector3 dir = toTarget / dist;
                        bot.Position += dir * (2.8f * dt);
                        bot.Yaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
                        bot.AnimState = 1;
                        ApplyActorAnimation(bot, 1);
                    }
                }
                else
                {
                    bot.AnimState = 0;
                    ApplyActorAnimation(bot, 0);
                    if (bot.BotDecisionTimer <= 0f)
                    {
                        bot.BotWaypoint = PickRandomPlazaPoint();
                        bot.BotMoving = true;
                        bot.BotDecisionTimer = UnityEngine.Random.Range(3.0f, 6.5f);
                    }
                }

                bot.Root.transform.position = bot.Position;
                bot.Root.transform.rotation = Quaternion.Slerp(bot.Root.transform.rotation, Quaternion.Euler(0f, bot.Yaw, 0f), Mathf.Clamp01(dt * 10f));
                UpdateActorWorldUi(bot);
            }
        }

        private void FaceLocalPlayer(AvatarActor bot)
        {
            if (_localActor == null) return;
            Vector3 d = _localActor.Position - bot.Position;
            d.y = 0f;
            if (d.sqrMagnitude > 0.01f) bot.Yaw = Mathf.Atan2(d.x, d.z) * Mathf.Rad2Deg;
        }

        private static Vector3 PickRandomPlazaPoint() => new Vector3(UnityEngine.Random.Range(-7.2f, 7.2f), 0f, UnityEngine.Random.Range(-4.2f, 4.2f));

        #endregion

        #region ==================== 主循环 Update (玩家 100% 手动控制 + 动画驱动) ====================

        private void Update()
        {
            if (_mode == RunMode.None) return;

            if (_mode == RunMode.UnityHost && _transport is IServerTransportPump pump)
            {
                pump.PumpServer();
                TickHostAuthoritativeBots(Time.deltaTime);
                TickHostAoiSnapshots();
            }

            UpdateLocalPlayerManualControl(Time.deltaTime);
            if (_mode == RunMode.OfflineLocal) UpdateBots(Time.deltaTime);
            UpdateRemoteActors(Time.deltaTime);
            UpdateCameraFollow(Time.deltaTime);
            UpdateTopInfo();
        }

        private void UpdateLocalPlayerManualControl(float dt)
        {
            if (_localActor == null || _localActor.Root == null) return;

            // 如果正在输入框打字，不响应移动和快捷键
            bool typing = _chatInput != null && _chatInput.isFocused;
            float h = typing ? 0f : Input.GetAxisRaw("Horizontal");
            float v = typing ? 0f : Input.GetAxisRaw("Vertical");

            if (!typing)
            {
                if (Input.GetKeyDown(KeyCode.Alpha1))
                {
                    TriggerEmote(_localActor, 2);
                    string b = T("大家好!", "Hello!");
                    ShowBubble(_localActor, b, 2.2f);
                    _pendingBubbleToSync = b;
                }
                else if (Input.GetKeyDown(KeyCode.Alpha2))
                {
                    TriggerEmote(_localActor, 3);
                    string b = T("聊聊吧!", "Let's talk!");
                    ShowBubble(_localActor, b, 2.8f);
                    _pendingBubbleToSync = b;
                }
            }

            Vector3 inputDir = new Vector3(h, 0f, v);
            bool moving = inputDir.sqrMagnitude > 0.01f;

            if (moving)
            {
                inputDir.Normalize();
                _localActor.Position += inputDir * (4.4f * dt);
                _localActor.Position.x = Mathf.Clamp(_localActor.Position.x, -8.2f, 8.2f);
                _localActor.Position.z = Mathf.Clamp(_localActor.Position.z, -5.0f, 5.0f);
                _localActor.Yaw = Mathf.Atan2(inputDir.x, inputDir.z) * Mathf.Rad2Deg;

                // 移动立即打断待机/打招呼动作，无缝切入 Walk！
                _localActor.EmoteLockUntil = 0f;
                _localActor.AnimState = 1;
                ApplyActorAnimation(_localActor, 1);
            }
            else if (Time.time < _localActor.EmoteLockUntil)
            {
                ApplyActorAnimation(_localActor, _localActor.AnimState);
            }
            else
            {
                _localActor.AnimState = 0;
                ApplyActorAnimation(_localActor, 0);
            }

            _localActor.Root.transform.position = _localActor.Position;
            _localActor.Root.transform.rotation = Quaternion.Slerp(_localActor.Root.transform.rotation, Quaternion.Euler(0f, _localActor.Yaw, 0f), Mathf.Clamp01(dt * 14f));
            UpdateActorWorldUi(_localActor);

            // 20Hz 上报 StateSync 坐标与动画状态
            if (_onlineConnected && _transport != null)
            {
                _moveSendAccum += dt;
                if (_moveSendAccum >= 0.05f)
                {
                    _moveSendAccum = 0f;
                    string bub = _pendingBubbleToSync;
                    _pendingBubbleToSync = string.Empty;
                    SendClientPacket(MsgPlazaMove, new PlazaMoveDto
                    {
                        X = _localActor.Position.x,
                        Z = _localActor.Position.z,
                        Yaw = _localActor.Yaw,
                        AnimState = _localActor.AnimState,
                        BubbleText = bub
                    });
                }
            }
        }

        private void UpdateRemoteActors(float dt)
        {
            foreach (var kv in _remoteActors)
            {
                AvatarActor r = kv.Value;
                if (r.Root == null) continue;
                r.Position = Vector3.Lerp(r.Position, r.TargetPosition, Mathf.Clamp01(dt * 14f));
                r.Root.transform.position = r.Position;
                r.Root.transform.rotation = Quaternion.Slerp(r.Root.transform.rotation, r.TargetRotation, Mathf.Clamp01(dt * 14f));
                ApplyActorAnimation(r, r.AnimState);
                UpdateActorWorldUi(r);
            }
        }

        private void UpdateCameraFollow(float dt)
        {
            if (_cam == null || _localActor == null) return;
            Vector3 desired = _localActor.Position + new Vector3(0f, 9.2f, -10.2f);
            desired.x = Mathf.Clamp(desired.x, -4f, 4f);
            desired.z = Mathf.Clamp(desired.z, -14f, -6f);
            _cam.transform.position = Vector3.Lerp(_cam.transform.position, desired, Mathf.Clamp01(dt * 5f));
            _cam.transform.LookAt(_localActor.Position + new Vector3(0f, 1.1f, 0f));
        }

        private static void TriggerEmote(AvatarActor actor, byte animState)
        {
            if (actor == null) return;
            actor.AnimState = animState;
            actor.EmoteLockUntil = Time.time + (animState == 2 ? 2.1f : 2.9f);
            actor.LastPlayedAnim = 255; // 强制从第 0 帧重播
            ApplyActorAnimation(actor, animState);
        }

        private static void ApplyActorAnimation(AvatarActor actor, byte state)
        {
            if (actor.Animator == null || actor.LastPlayedAnim == state) return;
            actor.LastPlayedAnim = state;
            int hash = state == 1 ? AnimWalk : (state == 2 ? AnimWave : (state == 3 ? AnimDance : AnimIdle));
            actor.Animator.CrossFade(hash, 0.12f, 0, 0f);
        }

        #endregion

        #region ==================== Host 内置 StateSync 2.0 服务端 & 客户端收包 ====================

        private void OnHostDisconnected(int connId)
        {
            if (_hostByConn.TryGetValue(connId, out HostClientRecord rec))
            {
                _hostByConn.Remove(connId);
                _hostByEntity.Remove(rec.EntityId);
                _hostAoi.RemoveEntity(rec.EntityId);
            }
        }

        private void OnHostReceive(int connId, Packet p)
        {
            string json = DecodePayload(p);
            if (p.MsgId == MsgPlazaJoin)
            {
                var req = JsonConvert.DeserializeObject<PlazaJoinDto>(json) ?? new PlazaJoinDto();
                int eid = _hostNextEntityId++;
                var rec = new HostClientRecord
                {
                    ConnId = connId,
                    EntityId = eid,
                    Account = string.IsNullOrWhiteSpace(req.Account) ? "Player_" + eid : req.Account,
                    Pos = new NetVector3((eid % 5 - 2) * 2f, 0f, -2f)
                };
                _hostByConn[connId] = rec;
                _hostByEntity[eid] = rec;
                _hostAoi.UpdateEntity(eid, rec.Pos);
                SendHostPacket(connId, MsgPlazaWelcome, new PlazaWelcomeDto { EntityId = eid, AoiRadius = 15f });
            }
            else if (p.MsgId == MsgPlazaMove && _hostByConn.TryGetValue(connId, out HostClientRecord mvRec))
            {
                var mv = JsonConvert.DeserializeObject<PlazaMoveDto>(json);
                if (mv != null)
                {
                    mvRec.Pos = new NetVector3(mv.X, 0f, mv.Z);
                    mvRec.Yaw = mv.Yaw;
                    mvRec.AnimState = mv.AnimState;
                    if (!string.IsNullOrEmpty(mv.BubbleText)) { mvRec.BubbleText = mv.BubbleText; mvRec.BubbleExpireAt = Time.time + 2.4f; }
                    _hostAoi.UpdateEntity(mvRec.EntityId, mvRec.Pos);
                }
            }
            else if (p.MsgId == MsgPlazaChat)
            {
                var chat = JsonConvert.DeserializeObject<PlazaChatDto>(json);
                if (chat != null)
                {
                    if (_hostByConn.TryGetValue(connId, out HostClientRecord sp)) { sp.BubbleText = chat.Text; sp.BubbleExpireAt = Time.time + 3.0f; }
                    foreach (int cid in _hostByConn.Keys) SendHostPacket(cid, MsgPlazaChat, chat);
                }
            }
            else if (p.MsgId == MsgPlazaAddBot)
            {
                SpawnHostAuthoritativeBot();
            }
            else if (p.MsgId == MsgPlazaRemoveBot)
            {
                RemoveHostAuthoritativeBot();
            }
        }

        private void TickHostAoiSnapshots()
        {
            _hostSnapAccum += Time.deltaTime;
            if (_hostSnapAccum < 0.05f || _hostByConn.Count == 0) return;
            _hostSnapAccum = 0f;
            _hostTick++;

            foreach (HostClientRecord viewer in _hostByConn.Values)
            {
                _hostAoi.QueryRadius(viewer.Pos, 18f, _hostVisibleScratch);
                var batch = new PlazaSnapshotBatchDto
                {
                    ServerTick = _hostTick,
                    VisibleCount = _hostVisibleScratch.Count,
                    TotalOnline = _hostByConn.Count + _hostBots.Count,
                    BotCount = _hostBots.Count
                };

                for (int i = 0; i < _hostVisibleScratch.Count; i++)
                {
                    int tid = _hostVisibleScratch[i];
                    if (!_hostByEntity.TryGetValue(tid, out HostClientRecord target)) continue;
                    batch.Entities.Add(new PlazaEntitySnapDto
                    {
                        EntityId = target.EntityId,
                        Account = target.Account,
                        IsBot = target.IsBot,
                        QuantizedState = EncodeQuantized(target.EntityId, target.Pos, target.Yaw),
                        AnimState = target.AnimState,
                        BubbleText = Time.time < target.BubbleExpireAt ? target.BubbleText : string.Empty
                    });
                }

                SendHostPacket(viewer.ConnId, MsgPlazaSnapshot, batch);
            }
        }

        private static byte[] EncodeQuantized(int entityId, NetVector3 pos, float yaw)
        {
            float half = yaw * 0.5f * Mathf.Deg2Rad;
            var snap = new QuantizedEntityDelta
            {
                NetId = entityId,
                ServerTick = 0,
                DirtyMask = StateDirtyMask.Position | StateDirtyMask.Rotation,
                Position = pos,
                Rotation = new NetQuaternion(0f, Mathf.Sin(half), 0f, Mathf.Cos(half))
            };
            using (var ms = new MemoryStream(32))
            using (var bw = new BinaryWriter(ms))
            {
                snap.Serialize(bw);
                return ms.ToArray();
            }
        }

        private void OnClientReceive(Packet p)
        {
            string json = DecodePayload(p);
            if (p.MsgId == MsgPlazaWelcome)
            {
                var w = JsonConvert.DeserializeObject<PlazaWelcomeDto>(json);
                if (w != null) _localEntityId = w.EntityId;
            }
            else if (p.MsgId == MsgPlazaSnapshot)
            {
                var batch = JsonConvert.DeserializeObject<PlazaSnapshotBatchDto>(json);
                if (batch == null) return;
                _aoiVisibleCount = batch.VisibleCount;
                _aoiTotalCount = batch.TotalOnline;
                _syncedBotCount = batch.BotCount;

                var alive = new HashSet<int>();
                for (int i = 0; i < batch.Entities.Count; i++)
                {
                    PlazaEntitySnapDto e = batch.Entities[i];
                    if (e.EntityId == _localEntityId) continue;

                    alive.Add(e.EntityId);
                    if (e.QuantizedState != null && e.QuantizedState.Length > 0) _quantizedBytes = e.QuantizedState.Length;

                    var delta = new QuantizedEntityDelta();
                    using (var ms = new MemoryStream(e.QuantizedState))
                    using (var br = new BinaryReader(ms))
                    {
                        delta.Deserialize(br);
                    }

                    if (!_remoteActors.TryGetValue(e.EntityId, out AvatarActor r))
                    {
                        Color col = AccentPalette[Math.Abs(e.EntityId) % AccentPalette.Length];
                        r = SpawnActor(e.EntityId, e.Account, isLocal: false, isBot: e.IsBot, new Vector3(delta.Position.X, 0f, delta.Position.Z), col);
                        _remoteActors[e.EntityId] = r;
                    }
                    r.TargetPosition = new Vector3(delta.Position.X, 0f, delta.Position.Z);
                    r.TargetRotation = new Quaternion(delta.Rotation.X, delta.Rotation.Y, delta.Rotation.Z, delta.Rotation.W);
                    r.AnimState = e.AnimState;
                    if (!string.IsNullOrEmpty(e.BubbleText)) ShowBubble(r, e.BubbleText, 1.5f);
                }

                // 清理离开 AOI 或离线的远端角色
                var toRemove = new List<int>();
                foreach (int id in _remoteActors.Keys)
                {
                    if (!alive.Contains(id)) toRemove.Add(id);
                }
                for (int i = 0; i < toRemove.Count; i++)
                {
                    DestroyActor(_remoteActors[toRemove[i]]);
                    _remoteActors.Remove(toRemove[i]);
                }
            }
            else if (p.MsgId == MsgPlazaChat)
            {
                var chat = JsonConvert.DeserializeObject<PlazaChatDto>(json);
                if (chat != null) AppendLog($"[聊天] {chat.Sender}: {chat.Text}");
            }
        }

        #endregion

        #region ==================== HTTP 弱联网与排行榜联动 ====================

        private async Task TryHttpLoginAsync()
        {
            _httpClient = new StellarNetHttpClient(new UnityWebRequestHttpTransportClient(_httpUrl, timeoutSeconds: 4));
            HttpResult<LoginResp> res = await _httpClient.PostAsync<LoginReq, LoginResp>("/api/demo/login", new LoginReq { Account = _account });
            if (res.Success && res.Data != null)
            {
                _httpOnline = true;
                _httpClient.BearerToken = res.Data.Token;
                _gold = res.Data.Gold;
                _unreadMails = res.Data.UnreadMailCount;
                _dbVersion = res.Data.Version;
                AppendLog(T($"[HTTP 弱联网已连接] 账号={_account}, 金币={_gold}G, 未读邮件={_unreadMails} (DB v{_dbVersion})",
                    $"[HTTP WeakNet OK] Account={_account}, Gold={_gold}G, Mails={_unreadMails} (DB v{_dbVersion})"));
                await RefreshHttpLeaderboardAsync();
            }
        }

        private async Task ClaimMailViaHttpAsync()
        {
            if (!_httpOnline || _httpClient == null)
            {
                _gold += 300;
                _unreadMails = Math.Max(0, _unreadMails - 1);
                TriggerEmote(_localActor, 2);
                ShowBubble(_localActor, T("🎉 领取 +300G!", "🎉 +300G!"), 2.2f);
                AppendLog(T("[本地演示] 已领取新手邮件 +300G（启动纯 C# 控制台服后将真实走 POST /api/demo/mail/claim 落库）", "[Local] Claimed +300G (Start Pure C# Server for real HTTP + DB persistence)"));
                UpdateHttpDrawerText(null);
                return;
            }

            HttpResult<ClaimMailResp> res = await _httpClient.PostAsync<ClaimMailReq, ClaimMailResp>(
                "/api/demo/mail/claim",
                new ClaimMailReq { MailId = "welcome_01" },
                idempotencyKey: $"mail-{_account}-01");

            if (res.Success && res.Data != null)
            {
                _gold = res.Data.TotalGold;
                _unreadMails = res.Data.RemainingMails;
                _dbVersion = res.Data.Version;
                TriggerEmote(_localActor, 2);
                ShowBubble(_localActor, T("🎉 领奖 +300G!", "🎉 +300G!"), 2.2f);
                AppendLog(T($"[HTTP /api/demo/mail/claim] {res.Data.Message} (v{_dbVersion})", $"[HTTP /mail/claim] +{res.Data.RewardGold}G (v{_dbVersion})"));
                await RefreshHttpLeaderboardAsync();
            }
            else
            {
                AppendLog(T($"[HTTP 返回] {res.StatusCode}: {res.ErrorMessage}", $"[HTTP] {res.StatusCode}: {res.ErrorMessage}"));
            }
        }

        private async Task RefreshHttpLeaderboardAsync()
        {
            if (!_httpOnline || _httpClient == null)
            {
                UpdateHttpDrawerText(null);
                return;
            }
            HttpResult<LeaderboardResp> lb = await _httpClient.GetAsync<LeaderboardResp>("/api/demo/leaderboard");
            UpdateHttpDrawerText(lb.Success ? lb.Data : null);
        }

        private void UpdateHttpDrawerText(LeaderboardResp lb)
        {
            if (_httpInfoText == null) return;
            var sb = new StringBuilder();
            sb.AppendLine(T($"HTTP 弱联网状态: {(_httpOnline ? "已连接纯 C# 控制台服" : "离线本地模式")}", $"HTTP Status: {(_httpOnline ? "Connected to Pure C# Server" : "Local Preview")}"));
            sb.AppendLine(T($"账号: {_account}  |  金币: {_gold}G  |  未读邮件: {_unreadMails}  |  DB v{_dbVersion}", $"Account: {_account}  |  Gold: {_gold}G  |  Mails: {_unreadMails}  |  DB v{_dbVersion}"));
            if (lb != null && lb.Players.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine(T("实时多端共享排行榜:", "Shared Multi-Client Leaderboard:"));
                for (int i = 0; i < lb.Players.Count && i < 6; i++)
                {
                    sb.AppendLine($"  #{i + 1} {lb.Players[i].Account,-14} {lb.Players[i].Gold}G  ({lb.Players[i].Wins}W)");
                }
            }
            _httpInfoText.text = sb.ToString();
        }

        #endregion

        #region ==================== 精致 3D 广场与真实人形角色构建 ====================

        private void Build3DPlaza()
        {
            _cam = Camera.main;
            if (_cam == null)
            {
                var cgo = new GameObject("Main Camera"); cgo.tag = "MainCamera";
                _cam = cgo.AddComponent<Camera>();
            }
            _cam.clearFlags = CameraClearFlags.SolidColor;
            _cam.backgroundColor = new Color(0.09f, 0.13f, 0.21f);
            _cam.transform.position = new Vector3(0f, 9.2f, -11.5f);
            _cam.transform.rotation = Quaternion.Euler(38f, 0f, 0f);

#if UNITY_2023_1_OR_NEWER
            Light existingLight = FindFirstObjectByType<Light>();
#else
            Light existingLight = FindObjectOfType<Light>();
#endif
            if (existingLight == null)
            {
                var lgo = new GameObject("Directional Light");
                var dl = lgo.AddComponent<Light>();
                dl.type = LightType.Directional;
                dl.intensity = 1.25f;
                dl.color = new Color(1f, 0.97f, 0.91f);
                lgo.transform.rotation = Quaternion.Euler(46f, -32f, 0f);
            }

            _worldRoot = new GameObject("StateSync3DPlaza");

            // 主广场基座 + 亮色边框 + 中央星辉徽章台
            CreateBox(_worldRoot.transform, "PlazaFloor", new Vector3(0f, -0.25f, 0f), new Vector3(18f, 0.5f, 12f), new Color(0.18f, 0.23f, 0.31f));
            CreateBox(_worldRoot.transform, "InnerCarpet", new Vector3(0f, 0.01f, 0f), new Vector3(13f, 0.03f, 7.6f), new Color(0.22f, 0.28f, 0.38f));

            var centerBadge = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            Destroy(centerBadge.GetComponent<Collider>());
            centerBadge.transform.SetParent(_worldRoot.transform);
            centerBadge.transform.position = new Vector3(0f, 0.03f, 0f);
            centerBadge.transform.localScale = new Vector3(3.4f, 0.03f, 3.4f);
            centerBadge.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(0.18f, 0.52f, 0.86f));

            // 精致矮围栏与四角发光灯柱
            Color rail = new Color(0.28f, 0.35f, 0.46f);
            CreateBox(_worldRoot.transform, "RailN", new Vector3(0f, 0.25f, 6.0f), new Vector3(18.2f, 0.5f, 0.3f), rail);
            CreateBox(_worldRoot.transform, "RailS", new Vector3(0f, 0.25f, -6.0f), new Vector3(18.2f, 0.5f, 0.3f), rail);
            CreateBox(_worldRoot.transform, "RailW", new Vector3(-9.0f, 0.25f, 0f), new Vector3(0.3f, 0.5f, 12.2f), rail);
            CreateBox(_worldRoot.transform, "RailE", new Vector3(9.0f, 0.25f, 0f), new Vector3(0.3f, 0.5f, 12.2f), rail);

            Vector3[] lamps = { new Vector3(-8.4f, 0f, 5.4f), new Vector3(8.4f, 0f, 5.4f), new Vector3(-8.4f, 0f, -5.4f), new Vector3(8.4f, 0f, -5.4f) };
            foreach (Vector3 lp in lamps)
            {
                var post = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
                post.transform.SetParent(_worldRoot.transform);
                post.transform.position = lp + new Vector3(0f, 1.3f, 0f);
                post.transform.localScale = new Vector3(0.22f, 1.3f, 0.22f);
                post.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(0.30f, 0.36f, 0.45f));

                var bulb = GameObject.CreatePrimitive(PrimitiveType.Sphere);
                Destroy(bulb.GetComponent<Collider>());
                bulb.transform.SetParent(_worldRoot.transform);
                bulb.transform.position = lp + new Vector3(0f, 2.75f, 0f);
                bulb.transform.localScale = Vector3.one * 0.45f;
                bulb.GetComponent<Renderer>().material = CreateSafeMaterial(new Color(0.45f, 0.85f, 1f));
            }
        }

        private AvatarActor SpawnActor(int entityId, string displayName, bool isLocal, bool isBot, Vector3 pos, Color ringColor)
        {
            var root = new GameObject($"Actor_{entityId}_{displayName}");
            root.transform.SetParent(_worldRoot.transform);
            root.transform.position = pos;

            // 脚底光环
            var ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            Destroy(ring.GetComponent<Collider>());
            ring.transform.SetParent(root.transform, false);
            ring.transform.localPosition = new Vector3(0f, 0.03f, 0f);
            ring.transform.localScale = new Vector3(1.15f, 0.02f, 1.15f);
            ring.GetComponent<Renderer>().material = CreateSafeMaterial(ringColor);

            // 实例化原生配套人形模型 (HumanF_Model.fbx + Social.controller，自动赋 URP 立体材质确保清晰无粉红)
            Animator anim = null;
            if (characterModelPrefab != null)
            {
                GameObject model = Instantiate(characterModelPrefab, root.transform);
                model.name = "HumanF_Avatar";
                model.transform.localPosition = Vector3.zero;
                model.transform.localRotation = Quaternion.identity;
                model.transform.localScale = Vector3.one;

                // 为 HumanF_Model 赋清爽的 URP Lit 角色材质，清晰区分玩家本人、远端玩家与 Bot
                Color bodyTint = isLocal
                    ? new Color(0.88f, 0.96f, 1.0f)
                    : Color.Lerp(new Color(0.85f, 0.88f, 0.94f), ringColor, 0.48f);
                Material charMat = CreateSafeMaterial(bodyTint);
                foreach (Renderer rend in model.GetComponentsInChildren<Renderer>(true))
                {
                    Material[] mats = new Material[Mathf.Max(1, rend.sharedMaterials.Length)];
                    for (int m = 0; m < mats.Length; m++) mats[m] = charMat;
                    rend.sharedMaterials = mats;
                }

                anim = model.GetComponentInChildren<Animator>() ?? model.AddComponent<Animator>();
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
                cap.GetComponent<Renderer>().material = CreateSafeMaterial(ringColor);
            }

            // 屏幕空间精致名字胶囊 + 聊天/互动气泡
            string label = isLocal ? $"★ {displayName}" : displayName;
            Text nameTxt = CreateText(_worldTagsRoot, label, 13, isLocal ? new Color(0.45f, 1f, 0.72f) : Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            nameTxt.rectTransform.sizeDelta = new Vector2(200f, 24f);
            var outline = nameTxt.gameObject.AddComponent<Outline>();
            outline.effectColor = new Color(0f, 0f, 0f, 0.85f);

            RectTransform bubRt = CreateRoundedPanel(_worldTagsRoot, "Bubble", new Color(0.08f, 0.12f, 0.20f, 0.90f));
            bubRt.sizeDelta = new Vector2(150f, 28f);
            Text bubTxt = CreateText(bubRt, "", 12, new Color(0.95f, 0.97f, 1f), TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(bubTxt.rectTransform, 6f, 6f, 2f, 2f);
            bubRt.gameObject.SetActive(false);

            return new AvatarActor
            {
                EntityId = entityId,
                DisplayName = displayName,
                IsLocalPlayer = isLocal,
                IsBot = isBot,
                Root = root,
                Animator = anim,
                NameLabel = nameTxt,
                BubbleLabel = bubTxt,
                BubbleBg = bubRt.GetComponent<Image>(),
                Position = pos,
                TargetPosition = pos
            };
        }

        private void ShowBubble(AvatarActor actor, string text, float duration)
        {
            if (actor == null || actor.BubbleBg == null) return;
            actor.BubbleLabel.text = text;
            actor.BubbleHideAt = Time.time + duration;
            actor.BubbleBg.gameObject.SetActive(true);
        }

        private void UpdateActorWorldUi(AvatarActor actor)
        {
            if (_cam == null || actor.Root == null) return;
            Vector3 sp = _cam.WorldToScreenPoint(actor.Root.transform.position + new Vector3(0f, 2.25f, 0f));
            bool vis = sp.z > 0.1f;
            if (actor.NameLabel != null)
            {
                actor.NameLabel.gameObject.SetActive(vis);
                if (vis) actor.NameLabel.rectTransform.position = sp;
            }
            if (actor.BubbleBg != null)
            {
                bool showBub = vis && Time.time < actor.BubbleHideAt;
                actor.BubbleBg.gameObject.SetActive(showBub);
                if (showBub) actor.BubbleBg.rectTransform.position = sp + new Vector3(0f, 28f, 0f);
            }
        }

        private static void DestroyActor(AvatarActor actor)
        {
            if (actor == null) return;
            if (actor.Root != null) Destroy(actor.Root);
            if (actor.NameLabel != null) Destroy(actor.NameLabel.gameObject);
            if (actor.BubbleBg != null) Destroy(actor.BubbleBg.gameObject);
        }

        #endregion

        #region ==================== 现代圆角玻璃拟态 UI 构建 (零 TMP) ====================

        private void BuildUi()
        {
#if UNITY_2023_1_OR_NEWER
            EventSystem es = FindFirstObjectByType<EventSystem>();
#else
            EventSystem es = FindObjectOfType<EventSystem>();
#endif
            if (es == null) { var e = new GameObject("EventSystem"); e.AddComponent<EventSystem>(); e.AddComponent<StandaloneInputModule>(); }
            _font = ResolveFont();

            var cgo = new GameObject("StateSyncDemoCanvas");
            _canvas = cgo.AddComponent<Canvas>();
            _canvas.renderMode = RenderMode.ScreenSpaceOverlay;
            var sc = cgo.AddComponent<CanvasScaler>();
            sc.uiScaleMode = CanvasScaler.ScaleMode.ScaleWithScreenSize;
            sc.referenceResolution = new Vector2(1280f, 720f);
            sc.matchWidthOrHeight = 0.5f;
            cgo.AddComponent<GraphicRaycaster>();

            var tagGo = new GameObject("WorldTags", typeof(RectTransform));
            tagGo.transform.SetParent(_canvas.transform, false);
            Stretch(tagGo.GetComponent<RectTransform>(), 0f, 0f, 0f, 0f);
            _worldTagsRoot = tagGo.transform;

            BuildLauncherCard();
            BuildModernHud();
        }

        private void BuildLauncherCard()
        {
            RectTransform bg = CreatePanel(_canvas.transform, "LauncherBackdrop", new Color(0.04f, 0.06f, 0.11f, 0.84f));
            Stretch(bg, 0f, 0f, 0f, 0f);
            _launcherPanel = bg.gameObject;

            RectTransform card = CreateRoundedPanel(bg, "GlassCard", new Color(0.09f, 0.12f, 0.19f, 0.96f));
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(680f, 450f);
            AddSoftShadow(card.gameObject);

            AddLangPill(card);

            Text title = CreateText(card, "", 25, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            SetTop(title.rectTransform, 24f, -190f, 38f);
            BindLoc(title, "StateSync 2.0 · 3D 社交广场", "StateSync 2.0 · 3D Social Plaza");

            Text sub = CreateText(card, "", 13, new Color(0.68f, 0.77f, 0.90f), TextAnchor.UpperLeft, FontStyle.Normal);
            SetTop(sub.rectTransform, 64f, -52f, 38f);
            BindLoc(sub,
                "状态同步 (AOI + 28B 量化) + 自由行动 Bot + 真实人形动画 (Idle/Walk/Wave/Talk) + HTTP 弱联网排行榜",
                "StateSync (AOI + 28B) + Free-Roaming Bots + Real Humanoid Animations (Idle/Walk/Wave/Talk) + HTTP Leaderboard");

            // 精致输入条
            RectTransform row = CreateRoundedPanel(card, "InputBar", new Color(0.06f, 0.09f, 0.14f, 0.95f));
            SetTop(row, 118f, -52f, 48f);
            var h = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(8, 8, 6, 6); h.spacing = 8f;
            h.childControlWidth = h.childControlHeight = h.childForceExpandWidth = h.childForceExpandHeight = true;

            Button trBtn = CreateRoundedButton(row, "", new Color(0.22f, 0.34f, 0.56f), () => { _useKcp = !_useKcp; RefreshLocalization(); });
            _locRefreshers.Add(() => trBtn.GetComponentInChildren<Text>().text = _useKcp ? "KCP" : "TCP");
            _ipInput = CreateRoundedInput(row, _ip);
            _portInput = CreateRoundedInput(row, _plazaPort.ToString());
            _nameInput = CreateRoundedInput(row, _account);

            // 启动按钮
            RectTransform btns = CreatePanel(card, "Buttons", Color.clear);
            SetTop(btns, 184f, -52f, 196f);
            var v = btns.gameObject.AddComponent<VerticalLayoutGroup>();
            v.spacing = 12f; v.childControlWidth = v.childControlHeight = v.childForceExpandWidth = v.childForceExpandHeight = true;

            BindBtn(CreateRoundedButton(btns, "", new Color(0.10f, 0.64f, 0.44f), () => _ = StartSessionAsync(RunMode.ConsoleServer)),
                "1. 连接纯 C# 控制台服务端 (推荐: 多开客户端 + HTTP 持久化)", "1. Connect Pure C# Console Server (Multi-Client + HTTP DB)");
            BindBtn(CreateRoundedButton(btns, "", new Color(0.20f, 0.48f, 0.90f), () => _ = StartSessionAsync(RunMode.UnityHost)),
                "2. 启动 Unity 主机 Host (本窗口做服 + 玩家，支持多开连入)", "2. Start Unity Host (Embedded AOI Server + Local Player)");
            BindBtn(CreateRoundedButton(btns, "", new Color(0.46f, 0.32f, 0.78f), () => _ = StartSessionAsync(RunMode.OfflineLocal)),
                "3. 单机立即体验 (零配置，体验玩家手动控制 + 自由行动 Bot)", "3. Instant Local Play (Manual Player + Free-Roaming Bots)");

            Text tip = CreateText(card, "", 12, new Color(0.60f, 0.70f, 0.84f), TextAnchor.MiddleLeft, FontStyle.Normal);
            tip.rectTransform.anchorMin = new Vector2(0f, 0f); tip.rectTransform.anchorMax = new Vector2(1f, 0f); tip.rectTransform.pivot = new Vector2(0.5f, 0f);
            tip.rectTransform.anchoredPosition = new Vector2(0f, 18f); tip.rectTransform.sizeDelta = new Vector2(-52f, 34f);
            BindLoc(tip, "操作: WASD 移动角色 · [1] 摆手打招呼 · [2] 交谈互动 · 右下方随时添加/移除自由行动 Bot", "Controls: WASD move · [1] Wave · [2] Talk · Add/Remove Bots anytime");
        }

        private void BuildModernHud()
        {
            RectTransform hud = CreatePanel(_canvas.transform, "HudRoot", Color.clear);
            Stretch(hud, 0f, 0f, 0f, 0f);
            hud.GetComponent<Image>().raycastTarget = false;
            _hudRoot = hud.gameObject;

            // 顶部悬浮玻璃胶囊条
            RectTransform topPill = CreateRoundedPanel(hud, "TopPill", new Color(0.07f, 0.10f, 0.16f, 0.86f));
            topPill.anchorMin = new Vector2(0f, 1f); topPill.anchorMax = new Vector2(1f, 1f); topPill.pivot = new Vector2(0.5f, 1f);
            topPill.anchoredPosition = new Vector2(0f, -12f); topPill.sizeDelta = new Vector2(-28f, 48f);
            AddSoftShadow(topPill.gameObject);

            _topInfoText = CreateText(topPill, "", 14, Color.white, TextAnchor.MiddleLeft, FontStyle.Bold);
            Stretch(_topInfoText.rectTransform, 18f, 360f, 4f, 4f);

            Button httpBtn = CreateRoundedButton(topPill, "", new Color(0.76f, 0.50f, 0.14f), () =>
            {
                _httpDrawer.SetActive(!_httpDrawer.activeSelf);
                if (_httpDrawer.activeSelf) _ = RefreshHttpLeaderboardAsync();
            });
            PlaceRightPill(httpBtn.GetComponent<RectTransform>(), -258f, 134f, 32f);
            BindBtn(httpBtn, "弱联网与排行", "HTTP & Rank");

            Button menuBtn = CreateRoundedButton(topPill, "", new Color(0.28f, 0.34f, 0.44f), () =>
            {
                StopSession();
                _hudRoot.SetActive(false);
                _launcherPanel.SetActive(true);
            });
            PlaceRightPill(menuBtn.GetComponent<RectTransform>(), -142f, 106f, 32f);
            BindBtn(menuBtn, "返回菜单", "Menu");

            Button langBtn = CreateRoundedButton(topPill, "", new Color(0.20f, 0.46f, 0.86f), () => { _isChinese = !_isChinese; RefreshLocalization(); });
            PlaceRightPill(langBtn.GetComponent<RectTransform>(), -12f, 120f, 32f);
            BindBtn(langBtn, "中文 / EN", "EN / 中文");

            // 右侧可折叠 HTTP 弱联网与排行榜抽屉
            RectTransform drawer = CreateRoundedPanel(hud, "HttpDrawer", new Color(0.08f, 0.11f, 0.18f, 0.94f));
            drawer.anchorMin = drawer.anchorMax = drawer.pivot = new Vector2(1f, 1f);
            drawer.anchoredPosition = new Vector2(-14f, -72f);
            drawer.sizeDelta = new Vector2(360f, 310f);
            AddSoftShadow(drawer.gameObject);
            _httpDrawer = drawer.gameObject;

            _httpInfoText = CreateText(drawer, "", 13, new Color(0.92f, 0.95f, 1f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_httpInfoText.rectTransform, 14f, 14f, 14f, 62f);

            Button claimBtn = CreateRoundedButton(drawer, "", new Color(0.12f, 0.64f, 0.46f), () => _ = ClaimMailViaHttpAsync());
            RectTransform crt = claimBtn.GetComponent<RectTransform>();
            crt.anchorMin = new Vector2(0f, 0f); crt.anchorMax = new Vector2(1f, 0f); crt.pivot = new Vector2(0.5f, 0f);
            crt.anchoredPosition = new Vector2(0f, 12f); crt.sizeDelta = new Vector2(-28f, 38f);
            BindBtn(claimBtn, "领取邮件 +300G (POST /api/demo/mail/claim)", "Claim Mail +300G (/api/demo/mail/claim)");

            // 左下角紧凑聊天与动态区
            RectTransform logBox = CreateRoundedPanel(hud, "LogBox", new Color(0.06f, 0.09f, 0.15f, 0.78f));
            logBox.anchorMin = logBox.anchorMax = logBox.pivot = new Vector2(0f, 0f);
            logBox.anchoredPosition = new Vector2(14f, 14f);
            logBox.sizeDelta = new Vector2(430f, 132f);

            _logText = CreateText(logBox, "", 12, new Color(0.84f, 0.90f, 0.97f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_logText.rectTransform, 12f, 12f, 10f, 44f);

            _chatInput = CreateRoundedInput(logBox, "");
            RectTransform cirt = _chatInput.GetComponent<RectTransform>();
            cirt.anchorMin = new Vector2(0f, 0f); cirt.anchorMax = new Vector2(1f, 0f); cirt.pivot = new Vector2(0f, 0f);
            cirt.anchoredPosition = new Vector2(10f, 8f); cirt.sizeDelta = new Vector2(-96f, 30f);

            Button sendBtn = CreateRoundedButton(logBox, "", new Color(0.20f, 0.50f, 0.88f), SendChatMessage);
            RectTransform sbrt = sendBtn.GetComponent<RectTransform>();
            sbrt.anchorMin = sbrt.anchorMax = sbrt.pivot = new Vector2(1f, 0f);
            sbrt.anchoredPosition = new Vector2(-10f, 8f); sbrt.sizeDelta = new Vector2(72f, 30f);
            BindBtn(sendBtn, "发送", "Send");

            // 右下角精致动作 & Bot 快捷栏
            RectTransform dock = CreateRoundedPanel(hud, "ActionDock", new Color(0.07f, 0.10f, 0.16f, 0.86f));
            dock.anchorMin = dock.anchorMax = dock.pivot = new Vector2(1f, 0f);
            dock.anchoredPosition = new Vector2(-14f, 14f);
            dock.sizeDelta = new Vector2(560f, 64f);
            AddSoftShadow(dock.gameObject);

            var dh = dock.gameObject.AddComponent<HorizontalLayoutGroup>();
            dh.padding = new RectOffset(10, 10, 10, 10); dh.spacing = 8f;
            dh.childControlWidth = dh.childControlHeight = dh.childForceExpandWidth = dh.childForceExpandHeight = true;

            BindBtn(CreateRoundedButton(dock, "", new Color(0.10f, 0.64f, 0.46f), () =>
            {
                TriggerEmote(_localActor, 2);
                ShowBubble(_localActor, T("👋 大家好!", "👋 Hello!"), 2.2f);
            }), "摆手打招呼 [1]", "Wave [1]");

            BindBtn(CreateRoundedButton(dock, "", new Color(0.20f, 0.52f, 0.90f), () =>
            {
                TriggerEmote(_localActor, 3);
                ShowBubble(_localActor, T("💬 聊聊吧!", "💬 Let's talk!"), 2.8f);
            }), "交谈互动 [2]", "Talk [2]");

            Button addBotBtn = CreateRoundedButton(dock, "", new Color(0.52f, 0.34f, 0.86f), AddFreeRoamingBot);
            _botCountText = addBotBtn.GetComponentInChildren<Text>();

            BindBtn(CreateRoundedButton(dock, "", new Color(0.32f, 0.36f, 0.46f), RemoveLastBot), "- 移除 Bot", "- Remove Bot");
        }

        private void SendChatMessage()
        {
            if (_chatInput == null || string.IsNullOrWhiteSpace(_chatInput.text)) return;
            string msg = _chatInput.text.Trim();
            _chatInput.text = string.Empty;
            ShowBubble(_localActor, msg, 3.0f);
            if (_onlineConnected && _transport != null)
            {
                SendClientPacket(MsgPlazaChat, new PlazaChatDto { Sender = _account, Text = msg });
            }
            else
            {
                AppendLog($"[聊天] {_account}: {msg}");
            }
        }

        private void UpdateTopInfo()
        {
            if (_topInfoText == null || !_hudRoot.activeSelf) return;
            int botCount = _onlineConnected ? _syncedBotCount : _bots.Count;
            int totalVis = _onlineConnected ? _aoiVisibleCount : (1 + _bots.Count);
            int totalAll = _onlineConnected ? _aoiTotalCount : (1 + _bots.Count);
            _topInfoText.text = T(
                $"StateSync 2.0 广场  ·  {_account} ({_gold}G)  ·  AOI 可见 {totalVis}/{totalAll}  ·  量化 {_quantizedBytes}B  ·  Bot: {botCount}",
                $"StateSync 2.0 Plaza  ·  {_account} ({_gold}G)  ·  AOI {totalVis}/{totalAll}  ·  {_quantizedBytes}B  ·  Bots: {botCount}");
            if (_botCountText != null) _botCountText.text = T($"+ 添加 Bot ({botCount})", $"+ Add Bot ({botCount})");
        }

        #endregion

        #region ==================== 通用辅助与程序圆角 Sprite ====================

        private void SendClientPacket(int msgId, object dto)
        {
            if (_transport == null) return;
            byte[] b = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            _transport.SendToServer(new Packet(_seq++, msgId, NetScope.Global, string.Empty, b, b.Length));
        }

        private void SendHostPacket(int connId, int msgId, object dto)
        {
            if (_transport == null) return;
            byte[] b = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            _transport.SendToClient(connId, new Packet(_seq++, msgId, NetScope.Global, string.Empty, b, b.Length));
        }

        private static string DecodePayload(Packet p) => p.Payload != null && p.PayloadLength > 0 ? Encoding.UTF8.GetString(p.Payload, p.PayloadOffset, p.PayloadLength) : string.Empty;
        private void RefreshLocalization() { for (int i = 0; i < _locRefreshers.Count; i++) _locRefreshers[i]?.Invoke(); UpdateTopInfo(); }
        private void AppendLog(string line) { _logs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {line}"); if (_logs.Count > 4) _logs.RemoveAt(_logs.Count - 1); if (_logText != null) _logText.text = string.Join("\n", _logs); Debug.Log("[StateSyncDemo] " + line); }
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

        private static void PlaceRightPill(RectTransform rt, float x, float w, float h)
        {
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 0.5f);
            rt.anchoredPosition = new Vector2(x, 0f); rt.sizeDelta = new Vector2(w, h);
        }

        private static void CreateBox(Transform parent, string name, Vector3 pos, Vector3 scale, Color color)
        {
            var g = GameObject.CreatePrimitive(PrimitiveType.Cube);
            g.name = name; g.transform.SetParent(parent); g.transform.position = pos; g.transform.localScale = scale;
            g.GetComponent<Renderer>().material = CreateSafeMaterial(color);
        }

        private static Material CreateSafeMaterial(Color c)
        {
            var m = new Material(Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard") ?? Shader.Find("Sprites/Default"));
            m.color = c; return m;
        }

        private Font ResolveFont()
        {
            Font f = null;
            try { f = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "SimHei", "Segoe UI", "Arial" }, 16); } catch { }
            return f ?? Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf") ?? Resources.GetBuiltinResource<Font>("Arial.ttf");
        }

        private static Sprite CreateRoundedRectSprite(int size, int radius)
        {
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false);
            tex.wrapMode = TextureWrapMode.Clamp;
            Color[] px = new Color[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    int dx = x < radius ? radius - x : (x >= size - radius ? x - (size - radius - 1) : 0);
                    int dy = y < radius ? radius - y : (y >= size - radius ? y - (size - radius - 1) : 0);
                    float dist = Mathf.Sqrt(dx * dx + dy * dy);
                    float alpha = Mathf.Clamp01(radius - dist + 0.5f);
                    px[y * size + x] = new Color(1f, 1f, 1f, alpha);
                }
            }
            tex.SetPixels(px);
            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), 100f, 0, SpriteMeshType.FullRect, new Vector4(radius, radius, radius, radius));
        }

        private RectTransform CreatePanel(Transform p, string n, Color c)
        {
            var g = new GameObject(n, typeof(RectTransform), typeof(Image));
            g.transform.SetParent(p, false);
            g.GetComponent<Image>().color = c;
            return g.GetComponent<RectTransform>();
        }

        private RectTransform CreateRoundedPanel(Transform p, string n, Color c)
        {
            var g = new GameObject(n, typeof(RectTransform), typeof(Image));
            g.transform.SetParent(p, false);
            var img = g.GetComponent<Image>();
            img.sprite = _roundedSprite;
            img.type = Image.Type.Sliced;
            img.color = c;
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

        private Button CreateRoundedButton(Transform p, string lbl, Color bg, Action onClick)
        {
            var g = new GameObject("Btn", typeof(RectTransform), typeof(Image), typeof(Button));
            g.transform.SetParent(p, false);
            var img = g.GetComponent<Image>();
            img.sprite = _roundedSprite; img.type = Image.Type.Sliced; img.color = bg;
            var b = g.GetComponent<Button>();
            b.onClick.AddListener(() => onClick?.Invoke());
            Text t = CreateText(g.transform, lbl, 13, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold);
            Stretch(t.rectTransform, 6f, 6f, 4f, 4f);
            return b;
        }

        private InputField CreateRoundedInput(Transform p, string init)
        {
            var g = new GameObject("Input", typeof(RectTransform), typeof(Image), typeof(InputField));
            g.transform.SetParent(p, false);
            var img = g.GetComponent<Image>();
            img.sprite = _roundedSprite; img.type = Image.Type.Sliced; img.color = new Color(0.14f, 0.18f, 0.27f, 1f);
            var inp = g.GetComponent<InputField>();
            Text t = CreateText(g.transform, init, 13, Color.white, TextAnchor.MiddleLeft, FontStyle.Normal);
            Stretch(t.rectTransform, 10f, 10f, 4f, 4f);
            inp.textComponent = t; inp.text = init;
            return inp;
        }

        private static void AddSoftShadow(GameObject go)
        {
            var sh = go.AddComponent<Shadow>();
            sh.effectColor = new Color(0f, 0f, 0f, 0.42f);
            sh.effectDistance = new Vector2(0f, -4f);
        }

        private static void SetTop(RectTransform rt, float top, float wd, float h)
        {
            rt.anchorMin = new Vector2(0f, 1f); rt.anchorMax = new Vector2(1f, 1f); rt.pivot = new Vector2(0.5f, 1f);
            rt.anchoredPosition = new Vector2(0f, -top); rt.sizeDelta = new Vector2(wd, h);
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
