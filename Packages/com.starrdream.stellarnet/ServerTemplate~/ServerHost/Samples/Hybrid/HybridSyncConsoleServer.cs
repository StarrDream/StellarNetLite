using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.StateSync.Server;
using StellarNet.Lite.StateSync.Shared;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;

namespace StellarNet.ServerHost.Samples.Hybrid
{
    /// <summary>
    /// 纯 C# 控制台 StateSync 2.0 社交广场服务端（AOI 裁剪 + 28字节量化 + 全端权威同步 Bot + 聊天）。
    /// 所有 Bot 100% 由服务端权威创建、自主漫步、停顿待机、摆手打招呼与交谈，任意客户端点击增删 Bot 后全端完全一致！
    /// </summary>
    public sealed class HybridSyncConsoleServer : IDisposable
    {
        private const int MsgPlazaJoin = 9701;
        private const int MsgPlazaWelcome = 9702;
        private const int MsgPlazaMove = 9703;
        private const int MsgPlazaSnapshot = 9704;
        private const int MsgPlazaChat = 9705;
        private const int MsgPlazaAddBot = 9706;
        private const int MsgPlazaRemoveBot = 9707;

        [Serializable] private sealed class PlazaJoinDto { public string Account = string.Empty; public string Skin = string.Empty; }
        [Serializable] private sealed class PlazaWelcomeDto { public int EntityId; public float AoiRadius; }
        [Serializable] private sealed class PlazaMoveDto { public float X; public float Z; public float Yaw; public byte AnimState; public string BubbleText = string.Empty; }
        [Serializable] private sealed class PlazaChatDto { public string Sender = string.Empty; public string Text = string.Empty; }

        [Serializable]
        private sealed class PlazaEntitySnapDto
        {
            public int EntityId;
            public string Account;
            public bool IsBot;
            public byte[] QuantizedState;
            public byte AnimState;
            public string BubbleText;
        }

        [Serializable]
        private sealed class PlazaSnapshotBatchDto
        {
            public int ServerTick;
            public int VisibleCount;
            public int TotalOnline;
            public int BotCount;
            public List<PlazaEntitySnapDto> Entities = new List<PlazaEntitySnapDto>();
        }

        private sealed class PlazaEntity
        {
            public int ConnId;
            public int EntityId;
            public string Account;
            public bool IsBot;
            public NetVector3 Position;
            public float Yaw;
            public byte AnimState;
            public string BubbleText = string.Empty;
            public double BubbleExpireSec;

            // Bot 权威漫游状态
            public float WaypointX;
            public float WaypointZ;
            public bool BotMoving;
            public double BotNextDecisionSec;
            public double BotEmoteUntilSec;
        }

        private static readonly string[] BotNames = { "Bot · Luna", "Bot · Nova", "Bot · Kai", "Bot · Mira", "Bot · Orion", "Bot · Vega", "Bot · Echo", "Bot · Sora" };

        private readonly INetworkTransport _transport;
        private readonly bool _useKcp;
        private readonly ushort _port;
        private readonly object _lock = new object();
        private readonly Random _rng = new Random();

        private readonly SpatialGridAoi _aoi = new SpatialGridAoi(cellSize: 6f);
        private readonly List<int> _visibleScratch = new List<int>(64);
        private readonly Dictionary<int, PlazaEntity> _byConn = new Dictionary<int, PlazaEntity>();
        private readonly Dictionary<int, PlazaEntity> _byEntity = new Dictionary<int, PlazaEntity>();
        private readonly List<PlazaEntity> _bots = new List<PlazaEntity>();

        private int _nextEntityId = 100;
        private int _nextBotId = 500;
        private int _tick;
        private uint _seq = 1;
        private Thread _loopThread;
        private volatile bool _running;
        private readonly Stopwatch _clock = Stopwatch.StartNew();

        public int OnlineCount { get { lock (_lock) return _byConn.Count; } }
        public ushort Port => _port;

        public HybridSyncConsoleServer(ushort port = 7785, bool useKcp = true)
        {
            _port = port;
            _useKcp = useKcp;

            if (useKcp)
            {
                var kcp = new KcpTransportProvider();
                kcp.Initialize();
                _transport = kcp;
            }
            else
            {
                var tcp = new TcpTransportProvider();
                tcp.Initialize();
                _transport = tcp;
            }

            _transport.ApplyConfig(new NetConfig { Ip = "0.0.0.0", Port = port, TickRate = 20 });
            _transport.OnServerClientDisconnectedEvent += OnDisconnected;
            _transport.OnServerReceivePacketEvent += OnReceive;

            // 预置 2 个服务端权威 Bot，任意多开客户端进入都会看到完全相同的 Bot！
            SpawnBotLocked();
            SpawnBotLocked();
        }

        public void Start()
        {
            _transport.StartServer();
            _running = true;
            _loopThread = new Thread(Loop) { IsBackground = true, Name = "StateSyncPlazaServerLoop" };
            _loopThread.Start();
            NetLogger.LogInfo("StateSyncPlaza", $"StateSync 2.0 社交广场服务端已启动: {(_useKcp ? "KCP" : "TCP")} Port={_port} (默认权威 Bot={_bots.Count})");
        }

        private void Loop()
        {
            double lastTickSec = _clock.Elapsed.TotalSeconds;
            double nextTickMs = 0;
            const double stepMs = 50.0; // 20Hz StateSync

            while (_running)
            {
                if (_transport is IServerTransportPump pump) pump.PumpServer();

                double nowMs = _clock.Elapsed.TotalMilliseconds;
                if (nowMs >= nextTickMs)
                {
                    double nowSec = nowMs * 0.001;
                    float dt = (float)Math.Clamp(nowSec - lastTickSec, 0.01, 0.15);
                    lastTickSec = nowSec;
                    nextTickMs = Math.Max(nextTickMs + stepMs, nowMs);

                    TickBotsAndBroadcast(dt, nowSec);
                }

                Thread.Sleep(5);
            }
        }

        private void TickBotsAndBroadcast(float dt, double nowSec)
        {
            lock (_lock)
            {
                // 1. 服务端权威推进所有自由行动 Bot
                for (int i = 0; i < _bots.Count; i++)
                {
                    PlazaEntity bot = _bots[i];
                    if (nowSec > bot.BubbleExpireSec) bot.BubbleText = string.Empty;

                    if (nowSec < bot.BotEmoteUntilSec) continue;

                    if (bot.BotMoving)
                    {
                        float dx = bot.WaypointX - bot.Position.X;
                        float dz = bot.WaypointZ - bot.Position.Z;
                        float distSq = dx * dx + dz * dz;
                        if (distSq < 0.16f || nowSec >= bot.BotNextDecisionSec)
                        {
                            bot.BotMoving = false;
                            bot.BotNextDecisionSec = nowSec + 1.8 + _rng.NextDouble() * 2.5;
                            double roll = _rng.NextDouble();
                            if (roll < 0.38)
                            {
                                FaceNearestHumanLocked(bot);
                                bot.AnimState = 2; // Wave
                                bot.BotEmoteUntilSec = nowSec + 2.1;
                                bot.BubbleText = "Hi!";
                                bot.BubbleExpireSec = nowSec + 2.1;
                            }
                            else if (roll < 0.62)
                            {
                                FaceNearestHumanLocked(bot);
                                bot.AnimState = 3; // Talk
                                bot.BotEmoteUntilSec = nowSec + 2.8;
                                bot.BubbleText = "Nice plaza!";
                                bot.BubbleExpireSec = nowSec + 2.6;
                            }
                            else
                            {
                                bot.AnimState = 0; // Idle
                            }
                        }
                        else
                        {
                            float dist = (float)Math.Sqrt(distSq);
                            float nx = dx / dist;
                            float nz = dz / dist;
                            bot.Position = new NetVector3(
                                Math.Clamp(bot.Position.X + nx * 2.8f * dt, -7.8f, 7.8f),
                                0f,
                                Math.Clamp(bot.Position.Z + nz * 2.8f * dt, -4.6f, 4.6f));
                            bot.Yaw = (float)(Math.Atan2(nx, nz) * (180.0 / Math.PI));
                            bot.AnimState = 1; // Walk
                        }
                    }
                    else
                    {
                        bot.AnimState = 0;
                        if (nowSec >= bot.BotNextDecisionSec)
                        {
                            bot.WaypointX = (float)(_rng.NextDouble() * 14.0 - 7.0);
                            bot.WaypointZ = (float)(_rng.NextDouble() * 8.0 - 4.0);
                            bot.BotMoving = true;
                            bot.BotNextDecisionSec = nowSec + 3.0 + _rng.NextDouble() * 3.5;
                        }
                    }

                    _aoi.UpdateEntity(bot.EntityId, bot.Position);
                }

                // 2. 向所有在线玩家下发 20Hz AOI 量化快照（包含人类玩家 + 权威 Bot）
                if (_byConn.Count == 0) return;
                _tick++;

                foreach (PlazaEntity viewer in _byConn.Values)
                {
                    _aoi.QueryRadius(viewer.Position, 18f, _visibleScratch);
                    var batch = new PlazaSnapshotBatchDto
                    {
                        ServerTick = _tick,
                        TotalOnline = _byConn.Count + _bots.Count,
                        VisibleCount = _visibleScratch.Count,
                        BotCount = _bots.Count
                    };

                    for (int i = 0; i < _visibleScratch.Count; i++)
                    {
                        int tid = _visibleScratch[i];
                        if (!_byEntity.TryGetValue(tid, out PlazaEntity target)) continue;
                        batch.Entities.Add(new PlazaEntitySnapDto
                        {
                            EntityId = target.EntityId,
                            Account = target.Account,
                            IsBot = target.IsBot,
                            QuantizedState = EncodeQuantized(target),
                            AnimState = target.AnimState,
                            BubbleText = nowSec < target.BubbleExpireSec ? target.BubbleText : string.Empty
                        });
                    }

                    Send(viewer.ConnId, MsgPlazaSnapshot, batch);
                }
            }
        }

        private void FaceNearestHumanLocked(PlazaEntity bot)
        {
            float bestDistSq = float.MaxValue;
            PlazaEntity nearest = null;
            foreach (PlazaEntity p in _byConn.Values)
            {
                float dx = p.Position.X - bot.Position.X;
                float dz = p.Position.Z - bot.Position.Z;
                float d2 = dx * dx + dz * dz;
                if (d2 < bestDistSq) { bestDistSq = d2; nearest = p; }
            }
            if (nearest != null && bestDistSq > 0.01f)
            {
                bot.Yaw = (float)(Math.Atan2(nearest.Position.X - bot.Position.X, nearest.Position.Z - bot.Position.Z) * (180.0 / Math.PI));
            }
        }

        private void SpawnBotLocked()
        {
            if (_bots.Count >= 8) return;
            int id = _nextBotId++;
            double now = _clock.Elapsed.TotalSeconds;
            var bot = new PlazaEntity
            {
                ConnId = -1,
                EntityId = id,
                Account = BotNames[_bots.Count % BotNames.Length],
                IsBot = true,
                Position = new NetVector3((float)(_rng.NextDouble() * 10.0 - 5.0), 0f, (float)(_rng.NextDouble() * 6.0 - 3.0)),
                WaypointX = (float)(_rng.NextDouble() * 12.0 - 6.0),
                WaypointZ = (float)(_rng.NextDouble() * 7.0 - 3.5),
                BotMoving = true,
                BotNextDecisionSec = now + 3.0,
                AnimState = 2,
                BotEmoteUntilSec = now + 1.8,
                BubbleText = "Hi!",
                BubbleExpireSec = now + 2.0
            };
            _bots.Add(bot);
            _byEntity[bot.EntityId] = bot;
            _aoi.UpdateEntity(bot.EntityId, bot.Position);
            NetLogger.LogInfo("StateSyncPlaza", $"权威 Bot 已添加: {bot.Account} (Id={bot.EntityId}, TotalBots={_bots.Count})");
        }

        private void RemoveBotLocked()
        {
            if (_bots.Count == 0) return;
            PlazaEntity last = _bots[_bots.Count - 1];
            _bots.RemoveAt(_bots.Count - 1);
            _byEntity.Remove(last.EntityId);
            _aoi.RemoveEntity(last.EntityId);
            NetLogger.LogInfo("StateSyncPlaza", $"权威 Bot 已移除: {last.Account} (RemainingBots={_bots.Count})");
        }

        private static byte[] EncodeQuantized(PlazaEntity p)
        {
            float halfRad = p.Yaw * 0.5f * ((float)Math.PI / 180f);
            var rot = new NetQuaternion(0f, (float)Math.Sin(halfRad), 0f, (float)Math.Cos(halfRad));
            var snap = new QuantizedEntityDelta
            {
                NetId = p.EntityId,
                ServerTick = 0,
                DirtyMask = StateDirtyMask.Position | StateDirtyMask.Rotation,
                Position = p.Position,
                Rotation = rot
            };
            using var ms = new MemoryStream(32);
            using var bw = new BinaryWriter(ms);
            snap.Serialize(bw);
            return ms.ToArray();
        }

        private void OnDisconnected(int connId)
        {
            lock (_lock)
            {
                if (_byConn.TryGetValue(connId, out PlazaEntity p))
                {
                    _byConn.Remove(connId);
                    _byEntity.Remove(p.EntityId);
                    _aoi.RemoveEntity(p.EntityId);
                }
            }
        }

        private void OnReceive(int connId, Packet packet)
        {
            string json = packet.Payload != null && packet.PayloadLength > 0
                ? Encoding.UTF8.GetString(packet.Payload, packet.PayloadOffset, packet.PayloadLength)
                : string.Empty;

            lock (_lock)
            {
                if (packet.MsgId == MsgPlazaJoin)
                {
                    var req = JsonConvert.DeserializeObject<PlazaJoinDto>(json) ?? new PlazaJoinDto();
                    int eid = _nextEntityId++;
                    var p = new PlazaEntity
                    {
                        ConnId = connId,
                        EntityId = eid,
                        Account = string.IsNullOrWhiteSpace(req.Account) ? "Player_" + eid : req.Account,
                        IsBot = false,
                        Position = new NetVector3((eid % 5 - 2) * 2.0f, 0f, -2f)
                    };
                    _byConn[connId] = p;
                    _byEntity[eid] = p;
                    _aoi.UpdateEntity(eid, p.Position);
                    Send(connId, MsgPlazaWelcome, new PlazaWelcomeDto { EntityId = eid, AoiRadius = 18f });
                    NetLogger.LogInfo("StateSyncPlaza", $"玩家 {p.Account} 进入广场 (EntityId={eid})");
                }
                else if (packet.MsgId == MsgPlazaMove && _byConn.TryGetValue(connId, out PlazaEntity mp))
                {
                    var mv = JsonConvert.DeserializeObject<PlazaMoveDto>(json);
                    if (mv != null)
                    {
                        mp.Position = new NetVector3(mv.X, 0f, mv.Z);
                        mp.Yaw = mv.Yaw;
                        mp.AnimState = mv.AnimState;
                        if (!string.IsNullOrEmpty(mv.BubbleText))
                        {
                            mp.BubbleText = mv.BubbleText;
                            mp.BubbleExpireSec = _clock.Elapsed.TotalSeconds + 2.5;
                        }
                        _aoi.UpdateEntity(mp.EntityId, mp.Position);
                    }
                }
                else if (packet.MsgId == MsgPlazaChat)
                {
                    var chat = JsonConvert.DeserializeObject<PlazaChatDto>(json);
                    if (chat != null)
                    {
                        if (_byConn.TryGetValue(connId, out PlazaEntity sp))
                        {
                            sp.BubbleText = chat.Text;
                            sp.BubbleExpireSec = _clock.Elapsed.TotalSeconds + 3.0;
                        }
                        foreach (int cid in _byConn.Keys) Send(cid, MsgPlazaChat, chat);
                    }
                }
                else if (packet.MsgId == MsgPlazaAddBot)
                {
                    SpawnBotLocked();
                }
                else if (packet.MsgId == MsgPlazaRemoveBot)
                {
                    RemoveBotLocked();
                }
            }
        }

        private void Send(int connId, int msgId, object dto)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            _transport.SendToClient(connId, new Packet(_seq++, msgId, NetScope.Global, string.Empty, bytes, bytes.Length));
        }

        public void Dispose()
        {
            _running = false;
            try { _transport.StopServer(); } catch { }
            if (_transport is IDisposable disp) disp.Dispose();
        }
    }
}
