using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using StellarNet.Lite.Lockstep.Server;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using StellarNet.ServerHost.Samples.Database;

namespace StellarNet.ServerHost.Samples.Lockstep
{
    /// <summary>
    /// 纯 C# 控制台帧同步竞技场服务端（完整闭环：登录入房 -> 准备 -> 20Hz 帧同步抢金币对局 -> 结算入库 -> 回放/返回大厅）。
    /// 支持 KCP / TCP 真实网络，多开 Unity 客户端或独立 .exe 可直接连入同屏竞技。
    /// </summary>
    public sealed class LockstepArenaConsoleServer : IDisposable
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
        private const int MatchDurationFrames = 20 * 20; // 20 秒一局完整闭环

        [Serializable]
        private sealed class PlayerMeta
        {
            public int PlayerId;
            public string Nickname;
            public bool Ready;
        }

        [Serializable]
        private sealed class JoinReqDto { public string Nickname; }
        [Serializable]
        private sealed class ReadyReqDto { public bool Ready; }

        [Serializable]
        private sealed class InputItemDto
        {
            public int PlayerId;
            public long MoveXRaw;
            public long MoveZRaw;
            public uint ActionButtons;
        }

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
            public int Phase; // 0=Lobby, 1=Playing, 2=Settled
            public int MatchDurationFrames;
            public List<PlayerMeta> Roster = new List<PlayerMeta>();
            public List<FramePacketDto> HistoryFrames = new List<FramePacketDto>();
        }

        [Serializable]
        private sealed class RoomStateDto
        {
            public int Phase; // 0=Lobby, 1=Playing, 2=Settled
            public ulong RandomSeed;
            public int MatchDurationFrames;
            public List<PlayerMeta> Roster = new List<PlayerMeta>();
        }

        [Serializable]
        private sealed class HashReportDto { public int FrameId; public int PlayerId; public ulong StateHash; }

        [Serializable]
        private sealed class SyncStatusDto
        {
            public int FrameId;
            public bool Matched;
            public int OnlineCount;
            public string Detail;
        }

        [Serializable]
        private sealed class MatchResultDto
        {
            public int TotalFrames;
            public string Summary;
            public List<string> PlayerNames = new List<string>();
        }

        private readonly DatabaseDemoService _db;
        private readonly INetworkTransport _transport;
        private readonly bool _useKcp;
        private readonly ushort _port;
        private readonly object _syncRoot = new object();

        private readonly Dictionary<int, int> _connToPlayer = new Dictionary<int, int>();
        private readonly Dictionary<int, PlayerMeta> _roster = new Dictionary<int, PlayerMeta>();
        private readonly List<PlayerMeta> _pendingJoins = new List<PlayerMeta>();
        private readonly List<FramePacketDto> _historyFrames = new List<FramePacketDto>();

        private LockstepFrameServer _frameServer;
        private int _phase; // 0=Lobby, 1=Playing, 2=Settled
        private ulong _matchSeed = 20260501UL;
        private int _nextPlayerId = 1;
        private uint _seq = 1;
        private bool _desyncFlag;
        private string _desyncDetail = string.Empty;

        private Thread _loopThread;
        private volatile bool _running;

        public int OnlinePlayerCount { get { lock (_syncRoot) return _connToPlayer.Count; } }
        public int CurrentPhase => _phase;
        public ushort Port => _port;

        public LockstepArenaConsoleServer(DatabaseDemoService db, ushort port = 7780, bool useKcp = true)
        {
            _db = db;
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

            _transport.ApplyConfig(new NetConfig { Ip = "0.0.0.0", Port = port, TickRate = LogicTickRate });
            _transport.OnServerClientConnectedEvent += OnClientConnected;
            _transport.OnServerClientDisconnectedEvent += OnClientDisconnected;
            _transport.OnServerReceivePacketEvent += OnReceivePacket;
        }

        public void Start()
        {
            _transport.StartServer();
            _running = true;
            _loopThread = new Thread(ServerLoop) { IsBackground = true, Name = "LockstepConsoleServerLoop" };
            _loopThread.Start();
            NetLogger.LogInfo("LockstepConsole", $"帧同步竞技场服务端已启动: {(_useKcp ? "KCP" : "TCP")} Port={_port} (20Hz 闭环房间)");
        }

        private void ServerLoop()
        {
            var sw = Stopwatch.StartNew();
            double nextFrameMs = 0;
            const double stepMs = 1000.0 / LogicTickRate;

            while (_running)
            {
                if (_transport is IServerTransportPump pump)
                {
                    pump.PumpServer();
                }

                double nowMs = sw.Elapsed.TotalMilliseconds;
                if (_phase == 1 && nowMs >= nextFrameMs)
                {
                    nextFrameMs = Math.Max(nextFrameMs + stepMs, nowMs);
                    TickMatchFrame();
                }
                else if (_phase != 1)
                {
                    nextFrameMs = nowMs + stepMs;
                }

                Thread.Sleep(5);
            }
        }

        private void TickMatchFrame()
        {
            lock (_syncRoot)
            {
                if (_phase != 1 || _frameServer == null) return;

                LockstepFrameData sealedFrame = _frameServer.SealNextFrame();
                var dto = new FramePacketDto { FrameId = sealedFrame.FrameId };
                if (_pendingJoins.Count > 0)
                {
                    dto.JoinedPlayers.AddRange(_pendingJoins);
                    _pendingJoins.Clear();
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

                _historyFrames.Add(dto);
                Broadcast(MsgFrame, dto);

                if (sealedFrame.FrameId >= MatchDurationFrames)
                {
                    FinishMatchLocked();
                }
            }
        }

        private void StartMatchLocked()
        {
            _matchSeed = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _frameServer = new LockstepFrameServer(_matchSeed, LogicTickRate);
            _frameServer.OnDesyncDetected += report =>
            {
                _desyncFlag = true;
                _desyncDetail = $"Frame #{report.FrameId}: P{report.PlayerA}={report.HashA:X16} vs P{report.PlayerB}={report.HashB:X16}";
                Broadcast(MsgSyncStatus, new SyncStatusDto
                {
                    FrameId = report.FrameId,
                    Matched = false,
                    OnlineCount = _connToPlayer.Count,
                    Detail = _desyncDetail
                });
            };

            _historyFrames.Clear();
            _pendingJoins.Clear();
            _desyncFlag = false;
            _desyncDetail = string.Empty;

            foreach (PlayerMeta meta in _roster.Values)
            {
                _frameServer.RegisterPlayer(meta.PlayerId);
                _pendingJoins.Add(meta);
            }

            _phase = 1;
            BroadcastRoomStateLocked();
            NetLogger.LogInfo("LockstepConsole", $"对局正式开始! Players={_roster.Count}, Seed={_matchSeed}, Duration={MatchDurationFrames} frames");
        }

        private void FinishMatchLocked()
        {
            _phase = 2;
            var names = new List<string>();
            foreach (PlayerMeta m in _roster.Values)
            {
                names.Add(m.Nickname);
                m.Ready = false;
                if (_db != null)
                {
                    // 自动将参战奖励异步写入数据库，形成完整闭环
                    _ = _db.RecordMatchResultAsync(m.Nickname, isWinner: m.PlayerId == 1, rewardGold: 150);
                }
            }

            BroadcastRoomStateLocked();
            Broadcast(MsgMatchResult, new MatchResultDto
            {
                TotalFrames = _historyFrames.Count,
                Summary = $"对局完成 ({_historyFrames.Count} 帧确定性模拟结束)，战绩与奖励已写入数据库！",
                PlayerNames = names
            });
            NetLogger.LogInfo("LockstepConsole", $"对局结束并已结算入库: TotalFrames={_historyFrames.Count}");
        }

        private void OnClientConnected(int connId)
        {
            NetLogger.LogInfo("LockstepConsole", $"玩家物理接入: ConnId={connId}");
        }

        private void OnClientDisconnected(int connId)
        {
            lock (_syncRoot)
            {
                if (_connToPlayer.TryGetValue(connId, out int pid))
                {
                    _connToPlayer.Remove(connId);
                    _roster.Remove(pid);
                    if (_connToPlayer.Count == 0)
                    {
                        _phase = 0;
                        _historyFrames.Clear();
                    }
                    else
                    {
                        BroadcastRoomStateLocked();
                    }
                }
            }
        }

        private void OnReceivePacket(int connId, Packet packet)
        {
            string json = packet.Payload != null && packet.PayloadLength > 0
                ? Encoding.UTF8.GetString(packet.Payload, packet.PayloadOffset, packet.PayloadLength)
                : string.Empty;

            lock (_syncRoot)
            {
                switch (packet.MsgId)
                {
                    case MsgJoinReq:
                    {
                        var req = JsonConvert.DeserializeObject<JoinReqDto>(json) ?? new JoinReqDto { Nickname = "Hero" };
                        int pid = _nextPlayerId++;
                        _connToPlayer[connId] = pid;
                        var meta = new PlayerMeta
                        {
                            PlayerId = pid,
                            Nickname = string.IsNullOrWhiteSpace(req.Nickname) ? "Hero_" + pid : req.Nickname.Trim(),
                            Ready = false
                        };
                        _roster[pid] = meta;

                        if (_phase == 1 && _frameServer != null)
                        {
                            _frameServer.RegisterPlayer(pid);
                            _pendingJoins.Add(meta);
                        }

                        var welcome = new WelcomeDto
                        {
                            AssignedPlayerId = pid,
                            RandomSeed = _matchSeed,
                            TickRate = LogicTickRate,
                            Phase = _phase,
                            MatchDurationFrames = MatchDurationFrames,
                            Roster = new List<PlayerMeta>(_roster.Values),
                            HistoryFrames = _phase == 1 ? new List<FramePacketDto>(_historyFrames) : new List<FramePacketDto>()
                        };
                        Send(connId, MsgWelcome, welcome);
                        BroadcastRoomStateLocked();
                        NetLogger.LogInfo("LockstepConsole", $"玩家 {meta.Nickname} 加入房间 (P{pid}), 当前阶段={_phase}, 追帧数={welcome.HistoryFrames.Count}");
                        break;
                    }
                    case MsgReadyReq:
                    {
                        if (_connToPlayer.TryGetValue(connId, out int pid) && _roster.TryGetValue(pid, out PlayerMeta meta))
                        {
                            var req = JsonConvert.DeserializeObject<ReadyReqDto>(json);
                            meta.Ready = req != null ? req.Ready : !meta.Ready;
                            BroadcastRoomStateLocked();
                        }
                        break;
                    }
                    case MsgStartMatchReq:
                    {
                        if (_phase != 1 && _roster.Count > 0)
                        {
                            StartMatchLocked();
                        }
                        break;
                    }
                    case MsgReturnLobbyReq:
                    {
                        _phase = 0;
                        _historyFrames.Clear();
                        foreach (var m in _roster.Values) m.Ready = false;
                        BroadcastRoomStateLocked();
                        break;
                    }
                    case MsgInput:
                    {
                        if (_phase == 1 && _frameServer != null && _connToPlayer.TryGetValue(connId, out int pid))
                        {
                            var inp = JsonConvert.DeserializeObject<InputItemDto>(json);
                            if (inp != null)
                            {
                                _frameServer.SubmitInput(new LockstepPlayerInput
                                {
                                    PlayerId = pid,
                                    MoveXRaw = inp.MoveXRaw,
                                    MoveZRaw = inp.MoveZRaw,
                                    ActionMask = inp.ActionButtons
                                });
                            }
                        }
                        break;
                    }
                    case MsgHashReport:
                    {
                        if (_phase == 1 && _frameServer != null && _connToPlayer.TryGetValue(connId, out int pid))
                        {
                            var rep = JsonConvert.DeserializeObject<HashReportDto>(json);
                            if (rep != null)
                            {
                                _frameServer.ReportClientStateHash(rep.FrameId, pid, rep.StateHash, out _);
                                if (rep.FrameId % 20 == 0)
                                {
                                    Broadcast(MsgSyncStatus, new SyncStatusDto
                                    {
                                        FrameId = rep.FrameId,
                                        Matched = !_desyncFlag,
                                        OnlineCount = _connToPlayer.Count,
                                        Detail = _desyncFlag ? _desyncDetail : "OK"
                                    });
                                }
                            }
                        }
                        break;
                    }
                }
            }
        }

        private void BroadcastRoomStateLocked()
        {
            Broadcast(MsgRoomState, new RoomStateDto
            {
                Phase = _phase,
                RandomSeed = _matchSeed,
                MatchDurationFrames = MatchDurationFrames,
                Roster = new List<PlayerMeta>(_roster.Values)
            });
        }

        private void Send(int connId, int msgId, object dto)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            _transport.SendToClient(connId, new Packet(_seq++, msgId, NetScope.Global, string.Empty, bytes, bytes.Length));
        }

        private void Broadcast(int msgId, object dto)
        {
            if (_connToPlayer.Count == 0) return;
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            foreach (int connId in _connToPlayer.Keys)
            {
                _transport.SendToClient(connId, new Packet(_seq++, msgId, NetScope.Global, string.Empty, bytes, bytes.Length));
            }
        }

        public void Dispose()
        {
            _running = false;
            try { _transport.StopServer(); } catch { }
            if (_transport is IDisposable disp) disp.Dispose();
        }
    }
}
