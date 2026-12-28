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
    /// 纯 C# 控制台混合同步世界广场服务端（StateSync 2.0：SpatialGridAoi 视野裁剪 + StateQuantizer 28字节量化广播 + 广场聊天）。
    /// 与 HTTP 弱联网服务端 (18080) 和 Lockstep 帧同步竞技场服务端 (7780) 共同组成「弱联网 + 状态同步 + 帧同步」三合一混合同步闭环！
    /// </summary>
    public sealed class HybridSyncConsoleServer : IDisposable
    {
        private const int MsgPlazaJoin = 9701;
        private const int MsgPlazaWelcome = 9702;
        private const int MsgPlazaMove = 9703;
        private const int MsgPlazaSnapshot = 9704;
        private const int MsgPlazaChat = 9705;

        [Serializable]
        private sealed class PlazaJoinDto { public string Account; public string Skin; }
        [Serializable]
        private sealed class PlazaWelcomeDto { public int EntityId; public float AoiRadius; }
        [Serializable]
        private sealed class PlazaMoveDto { public float X; public float Z; public float Yaw; public byte AnimState; }
        [Serializable]
        private sealed class PlazaChatDto { public string Sender; public string Text; }

        [Serializable]
        private sealed class PlazaEntitySnapDto
        {
            public int EntityId;
            public string Account;
            public string Skin;
            public byte[] QuantizedState; // StateQuantizer 压缩后的紧凑字节数组
            public byte AnimState;
        }

        [Serializable]
        private sealed class PlazaSnapshotBatchDto
        {
            public int ServerTick;
            public int VisibleCount;
            public int TotalOnline;
            public List<PlazaEntitySnapDto> Entities = new List<PlazaEntitySnapDto>();
        }

        private sealed class PlazaPlayer
        {
            public int ConnId;
            public int EntityId;
            public string Account;
            public string Skin;
            public NetVector3 Position;
            public float Yaw;
            public byte AnimState;
        }

        private readonly INetworkTransport _transport;
        private readonly bool _useKcp;
        private readonly ushort _port;
        private readonly object _lock = new object();

        private readonly SpatialGridAoi _aoi = new SpatialGridAoi(cellSize: 6f);
        private readonly List<int> _visibleScratch = new List<int>(64);
        private readonly Dictionary<int, PlazaPlayer> _byConn = new Dictionary<int, PlazaPlayer>();
        private readonly Dictionary<int, PlazaPlayer> _byEntity = new Dictionary<int, PlazaPlayer>();

        private int _nextEntityId = 100;
        private int _tick;
        private uint _seq = 1;
        private Thread _loopThread;
        private volatile bool _running;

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
        }

        public void Start()
        {
            _transport.StartServer();
            _running = true;
            _loopThread = new Thread(Loop) { IsBackground = true, Name = "HybridPlazaServerLoop" };
            _loopThread.Start();
            NetLogger.LogInfo("HybridPlaza", $"StateSync 2.0 混合同步世界广场服务端已启动: {(_useKcp ? "KCP" : "TCP")} Port={_port}");
        }

        private void Loop()
        {
            var sw = Stopwatch.StartNew();
            double nextTickMs = 0;
            const double stepMs = 50.0; // 20Hz StateSync

            while (_running)
            {
                if (_transport is IServerTransportPump pump) pump.PumpServer();

                double now = sw.Elapsed.TotalMilliseconds;
                if (now >= nextTickMs)
                {
                    nextTickMs = Math.Max(nextTickMs + stepMs, now);
                    BroadcastAoiSnapshots();
                }

                Thread.Sleep(5);
            }
        }

        private void BroadcastAoiSnapshots()
        {
            lock (_lock)
            {
                if (_byConn.Count == 0) return;
                _tick++;

                foreach (PlazaPlayer viewer in _byConn.Values)
                {
                    // 基于 SpatialGridAoi 计算当前玩家视野范围内的可见实体集合
                    _aoi.QueryRadius(viewer.Position, 14f, _visibleScratch);

                    var batch = new PlazaSnapshotBatchDto
                    {
                        ServerTick = _tick,
                        TotalOnline = _byConn.Count,
                        VisibleCount = _visibleScratch.Count
                    };

                    for (int i = 0; i < _visibleScratch.Count; i++)
                    {
                        int targetId = _visibleScratch[i];
                        if (!_byEntity.TryGetValue(targetId, out PlazaPlayer target)) continue;
                        batch.Entities.Add(new PlazaEntitySnapDto
                        {
                            EntityId = target.EntityId,
                            Account = target.Account,
                            Skin = target.Skin,
                            QuantizedState = EncodeQuantized(target),
                            AnimState = target.AnimState
                        });
                    }

                    Send(viewer.ConnId, MsgPlazaSnapshot, batch);
                }
            }
        }

        private static byte[] EncodeQuantized(PlazaPlayer p)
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
                if (_byConn.TryGetValue(connId, out PlazaPlayer p))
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
                    var p = new PlazaPlayer
                    {
                        ConnId = connId,
                        EntityId = eid,
                        Account = string.IsNullOrWhiteSpace(req.Account) ? "Visitor_" + eid : req.Account,
                        Skin = string.IsNullOrWhiteSpace(req.Skin) ? "human" : req.Skin,
                        Position = new NetVector3((eid % 5 - 2) * 2.0f, 0f, -2f)
                    };
                    _byConn[connId] = p;
                    _byEntity[eid] = p;
                    _aoi.UpdateEntity(eid, p.Position);

                    Send(connId, MsgPlazaWelcome, new PlazaWelcomeDto { EntityId = eid, AoiRadius = 14f });
                    NetLogger.LogInfo("HybridPlaza", $"玩家 {p.Account} 进入 StateSync 广场 (EntityId={eid})");
                }
                else if (packet.MsgId == MsgPlazaMove)
                {
                    if (_byConn.TryGetValue(connId, out PlazaPlayer p))
                    {
                        var mv = JsonConvert.DeserializeObject<PlazaMoveDto>(json);
                        if (mv != null)
                        {
                            p.Position = new NetVector3(mv.X, 0f, mv.Z);
                            p.Yaw = mv.Yaw;
                            p.AnimState = mv.AnimState;
                            _aoi.UpdateEntity(p.EntityId, p.Position);
                        }
                    }
                }
                else if (packet.MsgId == MsgPlazaChat)
                {
                    var chat = JsonConvert.DeserializeObject<PlazaChatDto>(json);
                    if (chat != null)
                    {
                        foreach (int cid in _byConn.Keys)
                        {
                            Send(cid, MsgPlazaChat, chat);
                        }
                    }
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
