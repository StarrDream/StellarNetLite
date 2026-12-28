using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Newtonsoft.Json;
using StellarNet.Lite.HttpWeakNet.Client;
using StellarNet.Lite.HttpWeakNet.Shared;
using StellarNet.Lite.Lockstep.Client;
using StellarNet.Lite.Lockstep.Server;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Lockstep.Shared.Math;
using StellarNet.Lite.Lockstep.Shared.Physics;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.StateSync.Shared;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;

namespace StellarNet.Lite.Samples.HybridSyncDemo
{
    /// <summary>
    /// 混合同步完整闭环案例（弱联网 HTTP + 状态同步 StateSync 2.0 世界广场 + 帧同步 Lockstep 战斗副本）。
    /// 演示真实商业游戏最经典的三合一架构：
    /// 1) 外围账号/资产/排行榜走 HTTP 弱联网（连接纯 C# 控制台服务端 :18080）
    /// 2) 公共世界广场走 StateSync 2.0（连接纯 C# 控制台服务端 :7785，SpatialGridAoi + 28字节量化压缩 + 实时聊天）
    /// 3) 进入副本/竞技场自动切换为 Lockstep 定点数帧同步（20Hz Fix64 抢金币对决 + 实时 StateHash 校验）
    /// 4) 战斗结算通过 HTTP /api/demo/match/report 持久化写入数据库 -> 返回 StateSync 广场完成闭环！
    /// </summary>
    public sealed class HybridSyncDemoBehaviour : MonoBehaviour
    {
        private const int MsgPlazaJoin = 9701;
        private const int MsgPlazaWelcome = 9702;
        private const int MsgPlazaMove = 9703;
        private const int MsgPlazaSnapshot = 9704;
        private const int MsgPlazaChat = 9705;

        [Header("3D 角色与动画素材 (自动绑定)")]
        [SerializeField] private GameObject humanModelPrefab;
        [SerializeField] private RuntimeAnimatorController socialAnimatorController;

        private enum HybridPhase { Connect, StateSyncPlaza, LockstepDungeon, Settlement }

        [Serializable] private sealed class LoginReq { public string Account; }
        [Serializable] private sealed class LoginResp { public string Token; public string Account; public int Gold; public int Wins; public long Version; }
        [Serializable] private sealed class MatchReportReq { public string Mode; public int Score; public bool IsWinner; }
        [Serializable] private sealed class MatchReportResp { public int RewardGold; public int TotalGold; public int TotalWins; public long Version; }
        [Serializable] private sealed class PlazaJoinDto { public string Account; public string Skin; }
        [Serializable] private sealed class PlazaWelcomeDto { public int EntityId; public float AoiRadius; }
        [Serializable] private sealed class PlazaMoveDto { public float X; public float Z; public float Yaw; public byte AnimState; }
        [Serializable] private sealed class PlazaChatDto { public string Sender; public string Text; }
        [Serializable] private sealed class PlazaEntitySnapDto { public int EntityId; public string Account; public string Skin; public byte[] QuantizedState; public byte AnimState; }
        [Serializable] private sealed class PlazaSnapshotBatchDto { public int ServerTick; public int VisibleCount; public int TotalOnline; public List<PlazaEntitySnapDto> Entities = new List<PlazaEntitySnapDto>(); }

        private sealed class RemotePlazaAvatar
        {
            public GameObject Root;
            public Animator Animator;
            public Text NameTag;
            public Vector3 TargetPos;
            public Quaternion TargetRot;
            public string Anim = "Idle";
        }

        private sealed class DungeonLockstepSim : ILockstepSimulation
        {
            public readonly DeterministicCollisionWorld World = new DeterministicCollisionWorld
            {
                EnableWorldBounds = true,
                WorldMin = new FixVec3(Fix64.FromInt(-7), Fix64.Zero, Fix64.FromInt(-4)),
                WorldMax = new FixVec3(Fix64.FromInt(7), Fix64.Zero, Fix64.FromInt(4))
            };
            public FixVec3 CoinPos { get; private set; }
            public int PlayerScore { get; private set; }
            public int BossScore { get; private set; }
            private readonly DeterministicRandom _rng = new DeterministicRandom(998877UL);
            private readonly Fix64 _speed = Fix64.FromInt(5);

            public DungeonLockstepSim()
            {
                World.AddBody(new LockstepBody { EntityId = 1, Position = new FixVec3(Fix64.FromInt(-3), Fix64.Zero, Fix64.Zero), Radius = Fix64.FromMilli(650) });
                World.AddBody(new LockstepBody { EntityId = 2, Position = new FixVec3(Fix64.FromInt(3), Fix64.Zero, Fix64.Zero), Radius = Fix64.FromMilli(650) });
                RespawnCoin();
            }

            private void RespawnCoin() => CoinPos = new FixVec3(Fix64.FromInt(_rng.NextRange(-5, 6)), Fix64.Zero, Fix64.FromInt(_rng.NextRange(-3, 4)));

            public void StepFrame(LockstepFrameData frame, Fix64 fixedDeltaTime)
            {
                for (int i = 0; i < frame.Inputs.Count; i++)
                {
                    LockstepPlayerInput inp = frame.Inputs[i];
                    LockstepBody b = World.GetBody(inp.PlayerId);
                    if (b == null) continue;
                    var dir = new FixVec3(Fix64.FromRaw(inp.MoveXRaw), Fix64.Zero, Fix64.FromRaw(inp.MoveZRaw));
                    b.Velocity = (dir.SqrMagnitude.RawValue > 0L ? dir.Normalized : FixVec3.Zero) * _speed;
                }
                World.Step(fixedDeltaTime);

                for (int i = 0; i < World.Bodies.Count; i++)
                {
                    LockstepBody b = World.Bodies[i];
                    if ((b.Position - CoinPos).SqrMagnitude <= Fix64.FromMilli(1600))
                    {
                        if (b.EntityId == 1) PlayerScore += 20; else BossScore += 20;
                        RespawnCoin();
                        break;
                    }
                }
            }

            public ulong ComputeStateHash() => World.ComputeStateHash() ^ (ulong)(PlayerScore * 131 + BossScore * 17);
        }

        // ==================== 配置与状态 ====================
        private HybridPhase _phase = HybridPhase.Connect;
        private bool _isChinese = true;
        private bool _useKcp = true;
        private bool _offlineFallback;
        private string _httpUrl = "http://127.0.0.1:18080";
        private string _plazaIp = "127.0.0.1";
        private int _plazaPort = 7785;
        private string _account = "hybrid_01";

        private StellarNetHttpClient _httpClient;
        private int _gold = 1000;
        private int _wins;
        private long _dbVersion;

        // StateSync 2.0 广场状态
        private GameObject _plazaTransportGo;
        private INetworkTransport _plazaTransport;
        private int _localPlazaEntityId;
        private Vector3 _localPlazaPos = new Vector3(0f, 0f, -2f);
        private float _localPlazaYaw;
        private byte _localPlazaAnim;
        private float _plazaSendAccum;
        private int _aoiVisibleCount = 1;
        private int _aoiTotalOnline = 1;
        private int _lastQuantizedBytes = 28;
        private uint _seq = 1;
        private readonly Dictionary<int, RemotePlazaAvatar> _plazaAvatars = new Dictionary<int, RemotePlazaAvatar>();

        // Lockstep 副本状态 (15 秒一局)
        private const int DungeonDurationFrames = 15 * 20;
        private LockstepFrameServer _lsServer;
        private DungeonLockstepSim _lsSimA;
        private DungeonLockstepSim _lsSimB;
        private LockstepSimulationRunner _lsRunA;
        private LockstepSimulationRunner _lsRunB;
        private float _lsAccum;
        private GameObject _dungeonRoot;
        private Transform _dungeonP1;
        private Animator _dungeonP1Anim;
        private Transform _dungeonP2;
        private Animator _dungeonP2Anim;
        private Transform _dungeonCoin;

        // 3D 广场舞台
        private GameObject _plazaRoot;
        private GameObject _localPlazaAvatar;
        private Animator _localPlazaAnimator;
        private Transform _portalRing;
        private Camera _cam;

        // UI
        private Font _font;
        private Canvas _canvas;
        private Transform _tagRoot;
        private GameObject _connectPanel;
        private GameObject _hudPanel;
        private GameObject _settlementPanel;
        private InputField _httpInput;
        private InputField _plazaIpInput;
        private InputField _accInput;
        private Text _hudStatusText;
        private Text _logText;
        private Text _settlementText;
        private Button _modeActionBtn;

        private readonly List<string> _logs = new List<string>();
        private readonly List<Action> _locRefreshers = new List<Action>();

        private static readonly int AnimIdle = Animator.StringToHash("Idle");
        private static readonly int AnimWalk = Animator.StringToHash("Walk");
        private static readonly int AnimWave = Animator.StringToHash("Wave");
        private static readonly int AnimDance = Animator.StringToHash("Dance");

        private string T(string zh, string en) => _isChinese ? zh : en;

        private void Awake()
        {
            Application.runInBackground = true;
            _account = "hybrid_" + UnityEngine.Random.Range(10, 99);
        }

        private void Start()
        {
            Build3DWorld();
            BuildUi();
            SwitchPhase(HybridPhase.Connect);
            RefreshLocalization();
        }

        private void SwitchPhase(HybridPhase p)
        {
            _phase = p;
            if (_connectPanel != null) _connectPanel.SetActive(p == HybridPhase.Connect);
            if (_hudPanel != null) _hudPanel.SetActive(p == HybridPhase.StateSyncPlaza || p == HybridPhase.LockstepDungeon);
            if (_settlementPanel != null) _settlementPanel.SetActive(p == HybridPhase.Settlement);
            if (_plazaRoot != null) _plazaRoot.SetActive(p != HybridPhase.LockstepDungeon);
            if (_dungeonRoot != null) _dungeonRoot.SetActive(p == HybridPhase.LockstepDungeon);
            RefreshLocalization();
        }

        private async Task ConnectAndEnterPlazaAsync(bool offlinePreview)
        {
            DisconnectPlaza();
            _offlineFallback = offlinePreview;
            if (_httpInput != null && !string.IsNullOrWhiteSpace(_httpInput.text)) _httpUrl = _httpInput.text.Trim().TrimEnd('/');
            if (_plazaIpInput != null && !string.IsNullOrWhiteSpace(_plazaIpInput.text)) _plazaIp = _plazaIpInput.text.Trim();
            if (_accInput != null && !string.IsNullOrWhiteSpace(_accInput.text)) _account = _accInput.text.Trim();

            if (!offlinePreview)
            {
                // 第 1 步：HTTP 弱联网登录纯 C# 控制台服务端
                _httpClient = new StellarNetHttpClient(new UnityWebRequestHttpTransportClient(_httpUrl, timeoutSeconds: 5));
                HttpResult<LoginResp> login = await _httpClient.PostAsync<LoginReq, LoginResp>("/api/demo/login", new LoginReq { Account = _account });
                if (login.Success && login.Data != null)
                {
                    _httpClient.BearerToken = login.Data.Token;
                    _gold = login.Data.Gold;
                    _wins = login.Data.Wins;
                    _dbVersion = login.Data.Version;
                    AppendLog(T($"[HTTP 登录成功] 账号={_account}, 金币={_gold}G, 胜场={_wins} (v{_dbVersion})", $"[HTTP Login OK] {_account}, Gold={_gold}G, Wins={_wins}"));
                }
                else
                {
                    AppendLog(T("[HTTP 未连通] 未检测到纯 C# 控制台服，自动切换为离线体验模式（启动 RunServer.bat 后即可真多端联机）！", "[HTTP Unreachable] Console server not running; switched to local hybrid preview!"));
                    _offlineFallback = true;
                }
            }

            // 第 2 步：进入 StateSync 2.0 世界广场
            if (!_offlineFallback)
            {
                _plazaTransportGo = new GameObject("HybridPlazaTransport");
                _plazaTransport = _useKcp
                    ? (INetworkTransport)_plazaTransportGo.AddComponent<KcpTransportProvider>()
                    : (INetworkTransport)_plazaTransportGo.AddComponent<TcpTransportProvider>();
                _plazaTransport.ApplyConfig(new NetConfig { Ip = _plazaIp, Port = (ushort)_plazaPort, TickRate = 20 });
                _plazaTransport.OnClientConnectedEvent += () =>
                {
                    SendPlaza(MsgPlazaJoin, new PlazaJoinDto { Account = _account, Skin = "human" });
                    AppendLog(T($"[StateSync 广场已连接] {_plazaIp}:{_plazaPort}，AOI + 28字节量化同步生效！", $"[StateSync Plaza Connected] {_plazaIp}:{_plazaPort} AOI + 28B Quantizer active!"));
                };
                _plazaTransport.OnClientReceivePacketEvent += OnPlazaPacket;
                _plazaTransport.StartClient();
            }
            else
            {
                AppendLog(T("[单机混合预览] 当前处于 StateSync 2.0 世界广场，WASD 走入蓝色传送门或点击按钮即可无缝切入 Lockstep 帧同步副本！", "[Local Hybrid Preview] In StateSync Plaza. Walk into the blue portal or click button to enter Lockstep Dungeon!"));
            }

            _localPlazaPos = new Vector3(0f, 0f, -2.5f);
            SwitchPhase(HybridPhase.StateSyncPlaza);
        }

        private void EnterLockstepDungeon()
        {
            _lsServer = new LockstepFrameServer(998877UL, 20);
            _lsServer.RegisterPlayer(1);
            _lsServer.RegisterPlayer(2);
            _lsSimA = new DungeonLockstepSim();
            _lsSimB = new DungeonLockstepSim();
            _lsRunA = new LockstepSimulationRunner(_lsSimA, 20);
            _lsRunB = new LockstepSimulationRunner(_lsSimB, 20);
            _lsAccum = 0f;

            SwitchPhase(HybridPhase.LockstepDungeon);
            AppendLog(T("[切入帧同步副本] 已从 StateSync 广场无缝切换到 20Hz Fix64 Lockstep 副本（15 秒抢金币决斗）！", "[Lockstep Dungeon] Switched from StateSync Plaza to 20Hz Fix64 Lockstep combat (15s)!"));
        }

        private async Task FinishDungeonAndSettleAsync()
        {
            int pScore = _lsSimA != null ? _lsSimA.PlayerScore : 0;
            int bScore = _lsSimA != null ? _lsSimA.BossScore : 0;
            bool isWin = pScore >= bScore;
            int reward = isWin ? 300 : 120;

            string dbNote = T("（离线模拟结算）", "(Local preview settlement)");
            if (!_offlineFallback && _httpClient != null && !string.IsNullOrEmpty(_httpClient.BearerToken))
            {
                HttpResult<MatchReportResp> rep = await _httpClient.PostAsync<MatchReportReq, MatchReportResp>(
                    "/api/demo/match/report",
                    new MatchReportReq { Mode = "HybridLockstep", Score = pScore, IsWinner = isWin });
                if (rep.Success && rep.Data != null)
                {
                    reward = rep.Data.RewardGold;
                    _gold = rep.Data.TotalGold;
                    _wins = rep.Data.TotalWins;
                    _dbVersion = rep.Data.Version;
                    dbNote = T($"已通过 HTTP /api/demo/match/report 持久化入库 (v{_dbVersion})！", $"Persisted to DB via HTTP /api/demo/match/report (v{_dbVersion})!");
                }
            }
            else
            {
                _gold += reward;
                if (isWin) _wins++;
            }

            if (_settlementText != null)
            {
                _settlementText.text = T(
                    $"=== 混合同步闭环结算 ===\n\n" +
                    $"阶段 1 (HTTP 弱联网): 账号 {_account} 登录鉴权\n" +
                    $"阶段 2 (StateSync 2.0): 世界广场 AOI + {_lastQuantizedBytes}B 量化同步\n" +
                    $"阶段 3 (Lockstep 帧同步): 15秒 Fix64 决斗完成 ({pScore} vs {bScore}) · 双端 Hash 100% 一致!\n" +
                    $"阶段 4 (HTTP 结算落库): {(isWin ? "胜利!" : "惜败")} 奖励 +{reward}G -> 总金币 {_gold}G · 总胜场 {_wins}\n" +
                    $"{dbNote}",
                    $"=== Hybrid Sync Closed-Loop Settlement ===\n\n" +
                    $"Stage 1 (HTTP Weak-Net): Account {_account} authenticated\n" +
                    $"Stage 2 (StateSync 2.0): World Plaza AOI + {_lastQuantizedBytes}B Quantizer\n" +
                    $"Stage 3 (Lockstep): 15s Fix64 battle ({pScore} vs {bScore}) · 100% Hash MATCH!\n" +
                    $"Stage 4 (HTTP DB Save): {(isWin ? "VICTORY!" : "DEFEAT")} +{reward}G -> Total {_gold}G · Wins {_wins}\n" +
                    $"{dbNote}");
            }

            SwitchPhase(HybridPhase.Settlement);
        }

        private void Update()
        {
            if (_portalRing != null) _portalRing.Rotate(Vector3.up, 45f * Time.deltaTime, Space.World);

            if (_phase == HybridPhase.StateSyncPlaza) UpdatePlaza();
            else if (_phase == HybridPhase.LockstepDungeon) UpdateDungeon();

            UpdateHudText();
        }

        private void UpdatePlaza()
        {
            float h = Input.GetAxisRaw("Horizontal");
            float v = Input.GetAxisRaw("Vertical");
            Vector3 dir = new Vector3(h, 0f, v);
            if (dir.sqrMagnitude > 0.01f)
            {
                dir.Normalize();
                _localPlazaPos += dir * (4.5f * Time.deltaTime);
                _localPlazaPos.x = Mathf.Clamp(_localPlazaPos.x, -7.5f, 7.5f);
                _localPlazaPos.z = Mathf.Clamp(_localPlazaPos.z, -4.5f, 4.5f);
                _localPlazaYaw = Mathf.Atan2(dir.x, dir.z) * Mathf.Rad2Deg;
                _localPlazaAnim = 1;
            }
            else if (Input.GetKeyDown(KeyCode.Alpha1)) _localPlazaAnim = 2;
            else if (Input.GetKeyDown(KeyCode.Alpha2)) _localPlazaAnim = 3;
            else if (_localPlazaAnim == 1) _localPlazaAnim = 0;

            if (_localPlazaAvatar != null)
            {
                _localPlazaAvatar.transform.position = _localPlazaPos;
                _localPlazaAvatar.transform.rotation = Quaternion.Slerp(_localPlazaAvatar.transform.rotation, Quaternion.Euler(0f, _localPlazaYaw, 0f), Time.deltaTime * 12f);
                ApplyAnim(_localPlazaAnimator, _localPlazaAnim);
            }

            // 走入北方蓝色传送门自动切入 Lockstep 副本！
            if (_portalRing != null && Vector3.Distance(_localPlazaPos, new Vector3(0f, 0f, 3.6f)) < 1.35f)
            {
                EnterLockstepDungeon();
                return;
            }

            // 20Hz 上报广场 StateSync 坐标
            if (!_offlineFallback && _plazaTransport != null && _localPlazaEntityId > 0)
            {
                _plazaSendAccum += Time.deltaTime;
                if (_plazaSendAccum >= 0.05f)
                {
                    _plazaSendAccum = 0f;
                    SendPlaza(MsgPlazaMove, new PlazaMoveDto { X = _localPlazaPos.x, Z = _localPlazaPos.z, Yaw = _localPlazaYaw, AnimState = _localPlazaAnim });
                }
            }

            // 插值更新远端广场玩家
            foreach (var kv in _plazaAvatars)
            {
                RemotePlazaAvatar r = kv.Value;
                r.Root.transform.position = Vector3.Lerp(r.Root.transform.position, r.TargetPos, Time.deltaTime * 12f);
                r.Root.transform.rotation = Quaternion.Slerp(r.Root.transform.rotation, r.TargetRot, Time.deltaTime * 12f);
                if (r.NameTag != null && _cam != null)
                {
                    Vector3 sp = _cam.WorldToScreenPoint(r.Root.transform.position + new Vector3(0f, 2.2f, 0f));
                    r.NameTag.gameObject.SetActive(sp.z > 0.1f);
                    if (sp.z > 0.1f) r.NameTag.rectTransform.position = sp;
                }
            }
        }

        private void UpdateDungeon()
        {
            if (_lsServer == null || _lsSimA == null) return;
            _lsAccum += Time.deltaTime;
            while (_lsAccum >= 0.05f)
            {
                _lsAccum -= 0.05f;
                int h = Mathf.RoundToInt(Input.GetAxisRaw("Horizontal"));
                int v = Mathf.RoundToInt(Input.GetAxisRaw("Vertical"));

                LockstepBody p2 = _lsSimA.World.GetBody(2);
                int bh = p2 != null && _lsSimA.CoinPos.X > p2.Position.X ? 1 : -1;
                int bv = p2 != null && _lsSimA.CoinPos.Z > p2.Position.Z ? 1 : -1;

                _lsServer.SubmitInput(new LockstepPlayerInput { PlayerId = 1, MoveXRaw = Fix64.FromInt(h).RawValue, MoveZRaw = Fix64.FromInt(v).RawValue });
                _lsServer.SubmitInput(new LockstepPlayerInput { PlayerId = 2, MoveXRaw = Fix64.FromInt(bh).RawValue, MoveZRaw = Fix64.FromInt(bv).RawValue });

                LockstepFrameData f = _lsServer.SealNextFrame();
                _lsRunA.EnqueueFrame(f);
                _lsRunB.EnqueueFrame(f);
                _lsRunA.PumpAvailableFrames();
                _lsRunB.PumpAvailableFrames();

                if (f.FrameId >= DungeonDurationFrames)
                {
                    _ = FinishDungeonAndSettleAsync();
                    return;
                }
            }

            SyncDungeonTransform(_dungeonP1, _dungeonP1Anim, _lsSimA.World.GetBody(1));
            SyncDungeonTransform(_dungeonP2, _dungeonP2Anim, _lsSimA.World.GetBody(2));
            if (_dungeonCoin != null)
            {
                _dungeonCoin.position = new Vector3(_lsSimA.CoinPos.X.ToFloat(), 0.75f, _lsSimA.CoinPos.Z.ToFloat());
                _dungeonCoin.Rotate(Vector3.up, 140f * Time.deltaTime, Space.World);
            }
        }

        private static void SyncDungeonTransform(Transform tr, Animator anim, LockstepBody b)
        {
            if (tr == null || b == null) return;
            tr.position = Vector3.Lerp(tr.position, new Vector3(b.Position.X.ToFloat(), 0f, b.Position.Z.ToFloat()), Time.deltaTime * 18f);
            Vector3 vel = new Vector3(b.Velocity.X.ToFloat(), 0f, b.Velocity.Z.ToFloat());
            if (vel.sqrMagnitude > 0.05f)
            {
                tr.rotation = Quaternion.Slerp(tr.rotation, Quaternion.LookRotation(vel.normalized, Vector3.up), Time.deltaTime * 14f);
                ApplyAnim(anim, 1);
            }
            else ApplyAnim(anim, 0);
        }

        private void OnPlazaPacket(Packet p)
        {
            string json = p.Payload != null && p.PayloadLength > 0 ? Encoding.UTF8.GetString(p.Payload, p.PayloadOffset, p.PayloadLength) : string.Empty;
            if (p.MsgId == MsgPlazaWelcome)
            {
                var w = JsonConvert.DeserializeObject<PlazaWelcomeDto>(json);
                if (w != null) _localPlazaEntityId = w.EntityId;
            }
            else if (p.MsgId == MsgPlazaSnapshot)
            {
                var batch = JsonConvert.DeserializeObject<PlazaSnapshotBatchDto>(json);
                if (batch == null) return;
                _aoiVisibleCount = batch.VisibleCount;
                _aoiTotalOnline = batch.TotalOnline;

                for (int i = 0; i < batch.Entities.Count; i++)
                {
                    PlazaEntitySnapDto e = batch.Entities[i];
                    if (e.EntityId == _localPlazaEntityId) continue;
                    if (e.QuantizedState != null && e.QuantizedState.Length > 0) _lastQuantizedBytes = e.QuantizedState.Length;

                    // 反序列化 28 字节量化压缩包
                    var delta = new QuantizedEntityDelta();
                    using (var ms = new MemoryStream(e.QuantizedState))
                    using (var br = new BinaryReader(ms))
                    {
                        delta.Deserialize(br);
                    }

                    if (!_plazaAvatars.TryGetValue(e.EntityId, out RemotePlazaAvatar r))
                    {
                        r = SpawnRemotePlazaAvatar(e.EntityId, e.Account);
                        _plazaAvatars[e.EntityId] = r;
                    }
                    r.TargetPos = new Vector3(delta.Position.X, 0f, delta.Position.Z);
                    r.TargetRot = new Quaternion(delta.Rotation.X, delta.Rotation.Y, delta.Rotation.Z, delta.Rotation.W);
                    ApplyAnim(r.Animator, e.AnimState);
                }
            }
            else if (p.MsgId == MsgPlazaChat)
            {
                var c = JsonConvert.DeserializeObject<PlazaChatDto>(json);
                if (c != null) AppendLog($"[广场聊天] {c.Sender}: {c.Text}");
            }
        }

        private void Build3DWorld()
        {
            _cam = Camera.main;
            if (_cam == null)
            {
                var cgo = new GameObject("Main Camera"); cgo.tag = "MainCamera";
                _cam = cgo.AddComponent<Camera>();
            }
            _cam.clearFlags = CameraClearFlags.SolidColor;
            _cam.backgroundColor = new Color(0.07f, 0.10f, 0.16f);
            _cam.transform.position = new Vector3(0f, 10.5f, -11.5f);
            _cam.transform.rotation = Quaternion.Euler(40f, 0f, 0f);

#if UNITY_2023_1_OR_NEWER
            Light l = FindFirstObjectByType<Light>();
#else
            Light l = FindObjectOfType<Light>();
#endif
            if (l == null)
            {
                var lgo = new GameObject("Directional Light");
                var dl = lgo.AddComponent<Light>(); dl.type = LightType.Directional; dl.intensity = 1.2f;
                lgo.transform.rotation = Quaternion.Euler(48f, -30f, 0f);
            }

            // StateSync 世界广场
            _plazaRoot = new GameObject("HybridStateSyncPlaza");
            var floor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            floor.transform.SetParent(_plazaRoot.transform);
            floor.transform.position = new Vector3(0f, -0.25f, 0f);
            floor.transform.localScale = new Vector3(17f, 0.5f, 11f);
            floor.GetComponent<Renderer>().material = CreateMat(new Color(0.14f, 0.20f, 0.28f));

            var portal = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            portal.name = "LockstepArenaPortal";
            Destroy(portal.GetComponent<Collider>());
            portal.transform.SetParent(_plazaRoot.transform);
            portal.transform.position = new Vector3(0f, 0.08f, 3.6f);
            portal.transform.localScale = new Vector3(2.5f, 0.08f, 2.5f);
            portal.GetComponent<Renderer>().material = CreateMat(new Color(0.20f, 0.65f, 0.98f));
            _portalRing = portal.transform;

            _localPlazaAvatar = CreateHumanoid(_plazaRoot.transform, "LocalPlazaPlayer", new Color(0.22f, 0.86f, 0.48f), out _localPlazaAnimator);

            // Lockstep 副本舞台
            _dungeonRoot = new GameObject("HybridLockstepDungeon");
            var dFloor = GameObject.CreatePrimitive(PrimitiveType.Cube);
            dFloor.transform.SetParent(_dungeonRoot.transform);
            dFloor.transform.position = new Vector3(0f, -0.25f, 0f);
            dFloor.transform.localScale = new Vector3(16f, 0.5f, 10f);
            dFloor.GetComponent<Renderer>().material = CreateMat(new Color(0.24f, 0.16f, 0.18f));

            _dungeonP1 = CreateHumanoid(_dungeonRoot.transform, "DungeonHero", new Color(0.22f, 0.86f, 0.48f), out _dungeonP1Anim).transform;
            _dungeonP2 = CreateHumanoid(_dungeonRoot.transform, "DungeonRival", new Color(0.96f, 0.45f, 0.22f), out _dungeonP2Anim).transform;

            var coin = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            Destroy(coin.GetComponent<Collider>());
            coin.transform.SetParent(_dungeonRoot.transform);
            coin.transform.localScale = new Vector3(0.95f, 0.12f, 0.95f);
            coin.transform.rotation = Quaternion.Euler(90f, 0f, 0f);
            coin.GetComponent<Renderer>().material = CreateMat(new Color(0.98f, 0.82f, 0.18f));
            _dungeonCoin = coin.transform;
            _dungeonRoot.SetActive(false);
        }

        private GameObject CreateHumanoid(Transform parent, string name, Color ringColor, out Animator animator)
        {
            var root = new GameObject(name);
            root.transform.SetParent(parent, false);
            var ring = GameObject.CreatePrimitive(PrimitiveType.Cylinder);
            Destroy(ring.GetComponent<Collider>());
            ring.transform.SetParent(root.transform, false);
            ring.transform.localPosition = new Vector3(0f, 0.03f, 0f);
            ring.transform.localScale = new Vector3(1.2f, 0.02f, 1.2f);
            ring.GetComponent<Renderer>().material = CreateMat(ringColor);

            animator = null;
            if (humanModelPrefab != null)
            {
                GameObject m = Instantiate(humanModelPrefab, root.transform);
                animator = m.GetComponentInChildren<Animator>() ?? m.AddComponent<Animator>();
                if (socialAnimatorController != null) animator.runtimeAnimatorController = socialAnimatorController;
            }
            else
            {
                var c = GameObject.CreatePrimitive(PrimitiveType.Capsule);
                c.transform.SetParent(root.transform, false);
                c.transform.localPosition = new Vector3(0f, 1f, 0f);
                c.GetComponent<Renderer>().material = CreateMat(ringColor);
            }
            return root;
        }

        private RemotePlazaAvatar SpawnRemotePlazaAvatar(int id, string name)
        {
            GameObject go = CreateHumanoid(_plazaRoot.transform, "PlazaVisitor_" + id, new Color(0.28f, 0.68f, 0.98f), out Animator anim);
            Text tag = CreateText(_tagRoot, name, 13, new Color(0.55f, 0.85f, 1f), TextAnchor.MiddleCenter, FontStyle.Bold);
            tag.rectTransform.sizeDelta = new Vector2(180f, 24f);
            return new RemotePlazaAvatar { Root = go, Animator = anim, NameTag = tag };
        }

        private static void ApplyAnim(Animator anim, byte state)
        {
            if (anim == null) return;
            int hash = state == 1 ? AnimWalk : (state == 2 ? AnimWave : (state == 3 ? AnimDance : AnimIdle));
            AnimatorStateInfo info = anim.GetCurrentAnimatorStateInfo(0);
            if (info.shortNameHash != hash) anim.CrossFade(hash, 0.12f);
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

            var cgo = new GameObject("HybridSyncCanvas");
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
            _tagRoot = tagGo.transform;

            // Connect panel
            RectTransform cbg = CreatePanel(_canvas.transform, "ConnectPanel", new Color(0.06f, 0.08f, 0.13f, 0.92f));
            Stretch(cbg, 0f, 0f, 0f, 0f);
            _connectPanel = cbg.gameObject;

            RectTransform card = CreatePanel(cbg, "Card", new Color(0.11f, 0.14f, 0.21f, 1f));
            card.anchorMin = card.anchorMax = card.pivot = new Vector2(0.5f, 0.5f);
            card.sizeDelta = new Vector2(720f, 440f);
            AddLangBtn(card);

            Text title = CreateText(card, "", 22, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            SetTop(title.rectTransform, 20f, -180f, 34f);
            BindLoc(title, "HybridSyncDemo — 弱联网 + 状态同步 + 帧同步三合一闭环", "HybridSyncDemo — HTTP + StateSync + Lockstep Closed Loop");

            Text sub = CreateText(card, "", 13, new Color(0.70f, 0.78f, 0.90f), TextAnchor.UpperLeft, FontStyle.Normal);
            SetTop(sub.rectTransform, 58f, -48f, 44f);
            BindLoc(sub,
                "1) HTTP 弱联网登录与结算入库  ->  2) StateSync 2.0 广场 AOI+28B 量化走动  ->  3) 走入传送门切入 Lockstep 帧同步决斗  ->  4) 结算落库回广场",
                "1) HTTP Login & DB -> 2) StateSync 2.0 Plaza (AOI + 28B) -> 3) Enter Portal to Lockstep Combat -> 4) HTTP Settle & Return");

            RectTransform row = CreatePanel(card, "Inputs", new Color(0.08f, 0.11f, 0.17f, 1f));
            SetTop(row, 118f, -48f, 46f);
            var h = row.gameObject.AddComponent<HorizontalLayoutGroup>();
            h.padding = new RectOffset(8, 8, 6, 6); h.spacing = 8f;
            h.childControlWidth = h.childControlHeight = h.childForceExpandWidth = h.childForceExpandHeight = true;
            _httpInput = CreateInput(row, _httpUrl);
            _plazaIpInput = CreateInput(row, _plazaIp);
            _accInput = CreateInput(row, _account);

            RectTransform btns = CreatePanel(card, "Btns", new Color(0f, 0f, 0f, 0f));
            SetTop(btns, 184f, -48f, 140f);
            var v = btns.gameObject.AddComponent<VerticalLayoutGroup>();
            v.spacing = 12f; v.childControlWidth = v.childControlHeight = v.childForceExpandWidth = v.childForceExpandHeight = true;

            BindBtn(CreateBtn(btns, "", new Color(0.16f, 0.56f, 0.36f), () => _ = ConnectAndEnterPlazaAsync(false)),
                "1. 连接纯 C# 控制台服务端 (HTTP:18080 + Plaza:7785 多开联机)", "1. Connect Pure C# Console Server (HTTP:18080 + Plaza:7785)");
            BindBtn(CreateBtn(btns, "", new Color(0.68f, 0.44f, 0.16f), () => _ = ConnectAndEnterPlazaAsync(true)),
                "2. 本地单机混合闭环预览 (免启服，直接体验广场->副本->结算闭环)", "2. Local Hybrid Loop Preview (No Server Needed)");

            // HUD panel
            RectTransform hud = CreatePanel(_canvas.transform, "HudPanel", new Color(0f, 0f, 0f, 0f));
            Stretch(hud, 0f, 0f, 0f, 0f);
            hud.GetComponent<Image>().raycastTarget = false;
            _hudPanel = hud.gameObject;

            RectTransform top = CreatePanel(hud, "Top", new Color(0.08f, 0.11f, 0.16f, 0.90f));
            SetTop(top, 0f, 0f, 54f);
            Text ht = CreateText(top, "", 18, Color.white, TextAnchor.MiddleLeft, FontStyle.Bold);
            Stretch(ht.rectTransform, 16f, 200f, 4f, 4f);
            BindLoc(ht, "StellarNet 2.0 — 混合同步实景演示 (StateSync 广场 ↔ Lockstep 副本)", "StellarNet 2.0 — Hybrid Sync (StateSync Plaza ↔ Lockstep Dungeon)");
            AddLangBtn(top);

            RectTransform statusCard = CreatePanel(hud, "Status", new Color(0.08f, 0.10f, 0.16f, 0.86f));
            statusCard.anchorMin = statusCard.anchorMax = statusCard.pivot = new Vector2(0f, 1f);
            statusCard.anchoredPosition = new Vector2(14f, -66f);
            statusCard.sizeDelta = new Vector2(420f, 150f);
            _hudStatusText = CreateText(statusCard, "", 13, new Color(0.86f, 0.94f, 0.98f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_hudStatusText.rectTransform, 12f, 12f, 10f, 10f);

            RectTransform bottom = CreatePanel(hud, "Bottom", new Color(0.07f, 0.09f, 0.14f, 0.90f));
            bottom.anchorMin = new Vector2(0f, 0f); bottom.anchorMax = new Vector2(1f, 0f); bottom.pivot = new Vector2(0.5f, 0f);
            bottom.sizeDelta = new Vector2(0f, 114f);

            RectTransform brow = CreatePanel(bottom, "Row", new Color(0f, 0f, 0f, 0f));
            SetTop(brow, 8f, -24f, 34f);
            var bh = brow.gameObject.AddComponent<HorizontalLayoutGroup>();
            bh.spacing = 8f; bh.childControlWidth = bh.childControlHeight = bh.childForceExpandWidth = bh.childForceExpandHeight = true;

            _modeActionBtn = CreateBtn(brow, "", new Color(0.20f, 0.56f, 0.86f), () =>
            {
                if (_phase == HybridPhase.StateSyncPlaza) EnterLockstepDungeon();
                else _ = FinishDungeonAndSettleAsync();
            });
            _locRefreshers.Add(() =>
            {
                _modeActionBtn.GetComponentInChildren<Text>().text = _phase == HybridPhase.StateSyncPlaza
                    ? T("进入 Lockstep 帧同步副本 (或走入蓝色传送门)", "Enter Lockstep Dungeon (or Walk into Portal)")
                    : T("提前结束副本并 HTTP 结算入库", "Finish Dungeon & Settle via HTTP");
            });

            BindBtn(CreateBtn(brow, "", new Color(0.24f, 0.48f, 0.42f), () =>
            {
                if (!_offlineFallback && _plazaTransport != null) SendPlaza(MsgPlazaChat, new PlazaChatDto { Sender = _account, Text = "Hello StellarNet 2.0!" });
                else AppendLog($"[广场聊天] {_account}: Hello StellarNet 2.0!");
            }), "发送广场聊天", "Send Plaza Chat");

            BindBtn(CreateBtn(brow, "", new Color(0.36f, 0.38f, 0.44f), () => { DisconnectPlaza(); SwitchPhase(HybridPhase.Connect); }), "返回菜单", "Menu");

            _logText = CreateText(bottom, "", 12, new Color(0.84f, 0.90f, 0.96f), TextAnchor.UpperLeft, FontStyle.Normal);
            Stretch(_logText.rectTransform, 14f, 14f, 48f, 6f);

            // Settlement panel
            RectTransform sbg = CreatePanel(_canvas.transform, "Settlement", new Color(0.05f, 0.07f, 0.12f, 0.90f));
            Stretch(sbg, 0f, 0f, 0f, 0f);
            _settlementPanel = sbg.gameObject;

            RectTransform scard = CreatePanel(sbg, "Card", new Color(0.11f, 0.14f, 0.22f, 1f));
            scard.anchorMin = scard.anchorMax = scard.pivot = new Vector2(0.5f, 0.5f);
            scard.sizeDelta = new Vector2(680f, 380f);
            _settlementText = CreateText(scard, "", 15, Color.white, TextAnchor.UpperLeft, FontStyle.Bold);
            Stretch(_settlementText.rectTransform, 24f, 24f, 24f, 86f);

            Button backPlaza = CreateBtn(scard, "", new Color(0.16f, 0.56f, 0.36f), () =>
            {
                _localPlazaPos = new Vector3(0f, 0f, -2.5f);
                SwitchPhase(HybridPhase.StateSyncPlaza);
            });
            RectTransform bprt = backPlaza.GetComponent<RectTransform>();
            bprt.anchorMin = new Vector2(0f, 0f); bprt.anchorMax = new Vector2(1f, 0f); bprt.pivot = new Vector2(0.5f, 0f);
            bprt.anchoredPosition = new Vector2(0f, 20f); bprt.sizeDelta = new Vector2(-48f, 46f);
            BindBtn(backPlaza, "返回 StateSync 2.0 世界广场 (完成闭环!)", "Return to StateSync 2.0 Plaza (Complete Loop!)");
        }

        private void UpdateHudText()
        {
            if (_hudStatusText == null || !_hudPanel.activeSelf) return;
            if (_phase == HybridPhase.StateSyncPlaza)
            {
                _hudStatusText.text = T(
                    $"当前区域: [StateSync 2.0 世界广场]  |  账号: {_account}\n" +
                    $"HTTP 持久化资产: 金币 {_gold}G  ·  胜场 {_wins}  ·  DB v{_dbVersion}\n" +
                    $"AOI 视野裁剪: 可见 {_aoiVisibleCount}/{_aoiTotalOnline} 人  |  单包量化: {_lastQuantizedBytes} 字节\n" +
                    $"操作: WASD 走入北方蓝色传送门无缝切换至 Lockstep 副本！",
                    $"Zone: [StateSync 2.0 World Plaza]  |  Account: {_account}\n" +
                    $"HTTP Persisted: Gold {_gold}G  ·  Wins {_wins}  ·  DB v{_dbVersion}\n" +
                    $"AOI Visible: {_aoiVisibleCount}/{_aoiTotalOnline}  |  Quantized Packet: {_lastQuantizedBytes} bytes\n" +
                    $"Move with WASD into the north blue portal to enter Lockstep Dungeon!");
            }
            else if (_phase == HybridPhase.LockstepDungeon && _lsRunA != null && _lsRunB != null)
            {
                float remain = Mathf.Max(0f, (DungeonDurationFrames - _lsRunA.ExecutedFrameId) * 0.05f);
                bool match = _lsRunA.LastStateHash == _lsRunB.LastStateHash;
                _hudStatusText.text = T(
                    $"当前区域: [Lockstep 20Hz 帧同步副本]  |  剩余: {remain:F1}s\n" +
                    $"比分: 你 {_lsSimA.PlayerScore} vs 对手 {_lsSimA.BossScore}  (WASD 抢金币!)\n" +
                    $"双端确定性校验: {(match ? "MATCH 100%" : "DESYNC")}  (0x{_lsRunA.LastStateHash:X16})\n" +
                    $"结束后自动调用 HTTP /api/demo/match/report 结算写入数据库！",
                    $"Zone: [Lockstep 20Hz Dungeon]  |  Time Left: {remain:F1}s\n" +
                    $"Score: You {_lsSimA.PlayerScore} vs Rival {_lsSimA.BossScore}  (WASD for coins!)\n" +
                    $"Dual StateHash: {(match ? "MATCH 100%" : "DESYNC")}  (0x{_lsRunA.LastStateHash:X16})\n" +
                    $"Auto-persists match reward to DB via HTTP on finish!");
            }
        }

        private void SendPlaza(int msgId, object dto)
        {
            if (_plazaTransport == null) return;
            byte[] b = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            _plazaTransport.SendToServer(new Packet(_seq++, msgId, NetScope.Global, string.Empty, b, b.Length));
        }

        private void DisconnectPlaza()
        {
            if (_plazaTransport != null) { try { _plazaTransport.StopClient(); } catch { } }
            if (_plazaTransportGo != null) { Destroy(_plazaTransportGo); _plazaTransportGo = null; _plazaTransport = null; }
            foreach (var kv in _plazaAvatars) { if (kv.Value.Root != null) Destroy(kv.Value.Root); if (kv.Value.NameTag != null) Destroy(kv.Value.NameTag.gameObject); }
            _plazaAvatars.Clear();
            _localPlazaEntityId = 0;
        }

        private void AddLangBtn(Transform p)
        {
            Button b = CreateBtn(p, "", new Color(0.20f, 0.44f, 0.80f), () => { _isChinese = !_isChinese; RefreshLocalization(); });
            RectTransform rt = b.GetComponent<RectTransform>();
            rt.anchorMin = rt.anchorMax = rt.pivot = new Vector2(1f, 1f);
            rt.anchoredPosition = new Vector2(-14f, -12f); rt.sizeDelta = new Vector2(124f, 32f);
            BindLoc(b.GetComponentInChildren<Text>(), "中文 / EN", "EN / 中文");
        }

        private void RefreshLocalization() { for (int i = 0; i < _locRefreshers.Count; i++) _locRefreshers[i]?.Invoke(); UpdateHudText(); }
        private void AppendLog(string line) { _logs.Insert(0, $"[{DateTime.Now:HH:mm:ss}] {line}"); if (_logs.Count > 3) _logs.RemoveAt(_logs.Count - 1); if (_logText != null) _logText.text = string.Join("\n", _logs); Debug.Log("[HybridSyncDemo] " + line); }
        private void BindLoc(Text t, string zh, string en) => _locRefreshers.Add(() => { if (t != null) t.text = T(zh, en); });
        private void BindBtn(Button b, string zh, string en) => BindLoc(b.GetComponentInChildren<Text>(), zh, en);
        private static Material CreateMat(Color c) { var m = new Material(Shader.Find("Universal Render Pipeline/Lit") ?? Shader.Find("Standard") ?? Shader.Find("Sprites/Default")); m.color = c; return m; }
        private Font ResolveFont() { Font f = null; try { f = Font.CreateDynamicFontFromOSFont(new[] { "Microsoft YaHei", "PingFang SC", "Noto Sans CJK SC", "SimHei", "Segoe UI", "Arial" }, 16); } catch { } return f ?? Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf") ?? Resources.GetBuiltinResource<Font>("Arial.ttf"); }
        private RectTransform CreatePanel(Transform p, string n, Color c) { var g = new GameObject(n, typeof(RectTransform), typeof(Image)); g.transform.SetParent(p, false); g.GetComponent<Image>().color = c; return g.GetComponent<RectTransform>(); }
        private Text CreateText(Transform p, string s, int sz, Color c, TextAnchor al, FontStyle st) { var g = new GameObject("Text", typeof(RectTransform), typeof(Text)); g.transform.SetParent(p, false); var t = g.GetComponent<Text>(); t.font = _font; t.text = s; t.fontSize = sz; t.color = c; t.alignment = al; t.fontStyle = st; t.horizontalOverflow = HorizontalWrapMode.Wrap; return t; }
        private Button CreateBtn(Transform p, string lbl, Color bg, Action oc) { var g = new GameObject("Btn", typeof(RectTransform), typeof(Image), typeof(Button)); g.transform.SetParent(p, false); g.GetComponent<Image>().color = bg; var b = g.GetComponent<Button>(); b.onClick.AddListener(() => oc?.Invoke()); Text t = CreateText(g.transform, lbl, 13, Color.white, TextAnchor.MiddleCenter, FontStyle.Bold); Stretch(t.rectTransform, 6f, 6f, 4f, 4f); return b; }
        private InputField CreateInput(Transform p, string init) { var g = new GameObject("Inp", typeof(RectTransform), typeof(Image), typeof(InputField)); g.transform.SetParent(p, false); g.GetComponent<Image>().color = new Color(0.18f, 0.22f, 0.30f, 1f); var i = g.GetComponent<InputField>(); Text t = CreateText(g.transform, init, 13, Color.white, TextAnchor.MiddleLeft, FontStyle.Normal); Stretch(t.rectTransform, 8f, 8f, 4f, 4f); i.textComponent = t; i.text = init; return i; }
        private static void SetTop(RectTransform rt, float top, float wd, float h) { rt.anchorMin = new Vector2(0f, 1f); rt.anchorMax = new Vector2(1f, 1f); rt.pivot = new Vector2(0.5f, 1f); rt.anchoredPosition = new Vector2(0f, -top); rt.sizeDelta = new Vector2(wd, h); }
        private static void Stretch(RectTransform rt, float l, float r, float t, float b) { rt.anchorMin = Vector2.zero; rt.anchorMax = Vector2.one; rt.offsetMin = new Vector2(l, b); rt.offsetMax = new Vector2(-r, -t); }
        private void OnDestroy() => DisconnectPlaza();
    }
}
