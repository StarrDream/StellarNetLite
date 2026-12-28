using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using StellarNet.Lite.Lockstep.Server;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Server.Security;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using StellarNet.ServerHost.Samples.Database;

namespace StellarNet.ServerHost.Samples.Lockstep
{
    /// <summary>
    /// 纯 C# 控制台帧同步竞技场服务端（完整闭环 + 全端 100% 同步的确定性自由行动 Bot）。
    /// 任意客户端发送 MsgAddBotReq / MsgRemoveBotReq，服务端均在精确的下一权威逻辑帧下发 JoinedPlayers / RemovedBotIds，
    /// 所有在线及晚加入追帧的客户端在同一逻辑帧执行完全一致的确定性 Bot 增删，确保 StateHash 100% 比特一致！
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
        private const int MsgAddBotReq = 9612;
        private const int MsgRemoveBotReq = 9613;
        private const int MsgStageClearedReport = 9614;
        private const int MsgNextStageReq = 9615;

        private const int LogicTickRate = 20;
        private int _stageIndex = 1;
        private int TargetCoinsForStage(int stage) => 5 + (Math.Max(1, stage) - 1) * 3; // 第1关5枚、第2关8枚、第3关11枚...

        private static readonly string[] BotNames = { "Bot_Rex", "Bot_Kai", "Bot_Aria", "Bot_Zed", "Bot_Mei", "Bot_Leo" };

        [Serializable] private sealed class PlayerMeta { public int PlayerId; public string Nickname = string.Empty; public bool Ready; public bool IsBot; }
        [Serializable] private sealed class JoinReqDto { public string Nickname = string.Empty; }
        [Serializable] private sealed class ReadyReqDto { public bool Ready; }
        [Serializable] private sealed class InputItemDto { public int PlayerId; public long MoveXRaw; public long MoveZRaw; public uint ActionButtons; }
        [Serializable]
        private sealed class FramePacketDto
        {
            public int FrameId;
            public List<InputItemDto> Inputs = new List<InputItemDto>();
            public List<PlayerMeta> JoinedPlayers = new List<PlayerMeta>();
            public List<int> RemovedBotIds = new List<int>();
        }
        [Serializable]
        private sealed class WelcomeDto
        {
            public int AssignedPlayerId;
            public ulong RandomSeed;
            public int TickRate;
            public int Phase;
            public int StageIndex;
            public int TargetCoins;
            public List<PlayerMeta> Roster = new List<PlayerMeta>();
            public List<FramePacketDto> HistoryFrames = new List<FramePacketDto>();
        }
        [Serializable]
        private sealed class RoomStateDto
        {
            public int Phase;
            public ulong RandomSeed;
            public int StageIndex;
            public int TargetCoins;
            public List<PlayerMeta> Roster = new List<PlayerMeta>();
        }
        [Serializable] private sealed class HashReportDto { public int FrameId; public int PlayerId; public ulong StateHash; }
        [Serializable] private sealed class SyncStatusDto { public int FrameId; public bool Matched; public int OnlineCount; public string Detail = string.Empty; }
        [Serializable] private sealed class MatchResultDto { public int TotalFrames; public string Summary = string.Empty; public List<string> PlayerNames = new List<string>(); }

        private readonly DatabaseDemoService _db;
        private readonly INetworkTransport _transport;
        private readonly bool _useKcp;
        private readonly ushort _port;
        private readonly object _syncRoot = new object();
        private readonly ConnectionRateLimiter _rateLimiter = new ConnectionRateLimiter(packetsPerSecond: 60, burstCapacity: 100, maxPacketBytes: 8192, strikesBeforeKick: 15);

        private readonly Dictionary<int, int> _connToPlayer = new Dictionary<int, int>();
        private readonly Dictionary<int, PlayerMeta> _roster = new Dictionary<int, PlayerMeta>();
        private readonly List<int> _activeBotIds = new List<int>();
        private readonly List<PlayerMeta> _pendingJoins = new List<PlayerMeta>();
        private readonly List<int> _pendingBotRemovals = new List<int>();
        private readonly List<FramePacketDto> _historyFrames = new List<FramePacketDto>();

        private LockstepFrameServer _frameServer;
        private int _phase; // 0=Lobby, 1=Playing, 2=Settled
        private ulong _matchSeed = 20260501UL;
        private int _nextPlayerId = 1;
        private int _nextBotId = 100;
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

            if (useKcp) { var kcp = new KcpTransportProvider(); kcp.Initialize(); _transport = kcp; }
            else { var tcp = new TcpTransportProvider(); tcp.Initialize(); _transport = tcp; }

            _transport.ApplyConfig(new NetConfig { Ip = "0.0.0.0", Port = port, TickRate = LogicTickRate });
            _transport.OnServerClientConnectedEvent += cid => NetLogger.LogInfo("LockstepConsole", $"玩家物理接入: ConnId={cid}");
            _transport.OnServerClientDisconnectedEvent += OnClientDisconnected;
            _transport.OnServerReceivePacketEvent += OnReceivePacket;
        }

        public void Start()
        {
            _transport.StartServer();
            _running = true;
            _loopThread = new Thread(ServerLoop) { IsBackground = true, Name = "LockstepConsoleServerLoop" };
            _loopThread.Start();
            NetLogger.LogInfo("LockstepConsole", $"帧同步竞技场服务端已启动: {(_useKcp ? "KCP" : "TCP")} Port={_port} (支持全端同步确定性 Bot)");
        }

        private void ServerLoop()
        {
            var sw = Stopwatch.StartNew();
            double nextFrameMs = 0;
            const double stepMs = 1000.0 / LogicTickRate;

            while (_running)
            {
                if (_transport is IServerTransportPump pump) pump.PumpServer();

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
                if (_pendingJoins.Count > 0) { dto.JoinedPlayers.AddRange(_pendingJoins); _pendingJoins.Clear(); }
                if (_pendingBotRemovals.Count > 0) { dto.RemovedBotIds.AddRange(_pendingBotRemovals); _pendingBotRemovals.Clear(); }

                for (int i = 0; i < sealedFrame.Inputs.Count; i++)
                {
                    LockstepPlayerInput inp = sealedFrame.Inputs[i];
                    dto.Inputs.Add(new InputItemDto { PlayerId = inp.PlayerId, MoveXRaw = inp.MoveXRaw, MoveZRaw = inp.MoveZRaw, ActionButtons = inp.ActionMask });
                }

                _historyFrames.Add(dto);
                Broadcast(MsgFrame, dto);
                // 闯关模式无倒计时强制结束：玩家吃满本关目标金币才触发结算！
            }
        }

        private void StartMatchLocked(int stageIndex = 1)
        {
            _stageIndex = Math.Max(1, stageIndex);
            _matchSeed = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            _frameServer = new LockstepFrameServer(_matchSeed, LogicTickRate);
            _frameServer.OnDesyncDetected += report =>
            {
                _desyncFlag = true;
                _desyncDetail = $"Frame #{report.FrameId}: P{report.PlayerA}={report.HashA:X16} vs P{report.PlayerB}={report.HashB:X16}";
                Broadcast(MsgSyncStatus, new SyncStatusDto { FrameId = report.FrameId, Matched = false, OnlineCount = _connToPlayer.Count, Detail = _desyncDetail });
            };

            _historyFrames.Clear();
            _pendingJoins.Clear();
            _pendingBotRemovals.Clear();
            _activeBotIds.Clear();
            _nextBotId = 100;
            _desyncFlag = false;
            _desyncDetail = string.Empty;

            foreach (PlayerMeta meta in _roster.Values)
            {
                _frameServer.RegisterPlayer(meta.PlayerId);
                _pendingJoins.Add(meta);
            }

            // 开局默认注入 2 个全端同步的确定性自由行动 Bot
            QueueAddBotLocked();
            QueueAddBotLocked();

            _phase = 1;
            BroadcastRoomStateLocked();
            NetLogger.LogInfo("LockstepConsole", $"对局开始! Humans={_roster.Count}, Bots={_activeBotIds.Count}, Seed={_matchSeed}");
        }

        private void QueueAddBotLocked()
        {
            if (_activeBotIds.Count >= 6) return;
            int bid = _nextBotId++;
            var bot = new PlayerMeta { PlayerId = bid, Nickname = BotNames[_activeBotIds.Count % BotNames.Length], Ready = true, IsBot = true };
            _activeBotIds.Add(bid);
            _pendingJoins.Add(bot);
            NetLogger.LogInfo("LockstepConsole", $"已向下一确定性帧注入 Bot: {bot.Nickname} (Id={bid})");
        }

        private void QueueRemoveBotLocked()
        {
            if (_activeBotIds.Count == 0) return;
            int bid = _activeBotIds[_activeBotIds.Count - 1];
            _activeBotIds.RemoveAt(_activeBotIds.Count - 1);
            _pendingBotRemovals.Add(bid);
            NetLogger.LogInfo("LockstepConsole", $"已向下一确定性帧广播移除 Bot: Id={bid}");
        }

        private void FinishMatchLocked()
        {
            _phase = 2;
            var names = new List<string>();
            foreach (PlayerMeta m in _roster.Values)
            {
                names.Add(m.Nickname);
                m.Ready = false;
                if (_db != null) _ = _db.RecordMatchResultAsync(m.Nickname, isWinner: m.PlayerId == 1, rewardGold: 150);
            }

            BroadcastRoomStateLocked();
            Broadcast(MsgMatchResult, new MatchResultDto
            {
                TotalFrames = _historyFrames.Count,
                Summary = $"恭喜通关第 {_stageIndex} 关（共耗时 {_historyFrames.Count / (float)LogicTickRate:F1} 秒 / {_historyFrames.Count} 帧），战绩与奖励已写入数据库！",
                PlayerNames = names
            });
        }

        private void OnClientDisconnected(int connId)
        {
            _rateLimiter.RemoveConnection(connId);
            lock (_syncRoot)
            {
                if (_connToPlayer.TryGetValue(connId, out int pid))
                {
                    _connToPlayer.Remove(connId);
                    _roster.Remove(pid);
                    if (_connToPlayer.Count == 0) { _phase = 0; _historyFrames.Clear(); _activeBotIds.Clear(); }
                    else BroadcastRoomStateLocked();
                }
            }
        }

        private void OnReceivePacket(int connId, Packet packet)
        {
            RateLimitDecision rl = _rateLimiter.Evaluate(connId, Math.Max(1, packet.PayloadLength));
            if (rl == RateLimitDecision.Drop) return;
            if (rl == RateLimitDecision.Kick)
            {
                NetLogger.LogWarning("LockstepConsole", $"连接 {connId} 触发发包限流阈值，强制踢出");
                try { _transport.DisconnectClient(connId); } catch { }
                return;
            }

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
                        var meta = new PlayerMeta { PlayerId = pid, Nickname = string.IsNullOrWhiteSpace(req.Nickname) ? "Hero_" + pid : req.Nickname.Trim(), Ready = false, IsBot = false };
                        _roster[pid] = meta;

                        if (_phase == 1 && _frameServer != null)
                        {
                            _frameServer.RegisterPlayer(pid);
                            _pendingJoins.Add(meta);
                        }

                        Send(connId, MsgWelcome, new WelcomeDto
                        {
                            AssignedPlayerId = pid, RandomSeed = _matchSeed, TickRate = LogicTickRate, Phase = _phase,
                            StageIndex = _stageIndex, TargetCoins = TargetCoinsForStage(_stageIndex), Roster = new List<PlayerMeta>(_roster.Values),
                            HistoryFrames = _phase == 1 ? new List<FramePacketDto>(_historyFrames) : new List<FramePacketDto>()
                        });
                        BroadcastRoomStateLocked();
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
                        if (_phase != 1 && _roster.Count > 0) StartMatchLocked(1);
                        break;
                    }
                    case MsgNextStageReq:
                    {
                        if (_phase != 1 && _roster.Count > 0) StartMatchLocked(_stageIndex + 1);
                        break;
                    }
                    case MsgStageClearedReport:
                    {
                        if (_phase == 1) FinishMatchLocked();
                        break;
                    }
                    case MsgReturnLobbyReq:
                    {
                        _phase = 0; _historyFrames.Clear(); _activeBotIds.Clear();
                        foreach (var m in _roster.Values) m.Ready = false;
                        BroadcastRoomStateLocked();
                        break;
                    }
                    case MsgAddBotReq:
                    {
                        if (_phase == 1) QueueAddBotLocked();
                        break;
                    }
                    case MsgRemoveBotReq:
                    {
                        if (_phase == 1) QueueRemoveBotLocked();
                        break;
                    }
                    case MsgInput:
                    {
                        if (_phase == 1 && _frameServer != null && _connToPlayer.TryGetValue(connId, out int pid))
                        {
                            var inp = JsonConvert.DeserializeObject<InputItemDto>(json);
                            if (inp != null) _frameServer.SubmitInput(new LockstepPlayerInput { PlayerId = pid, MoveXRaw = inp.MoveXRaw, MoveZRaw = inp.MoveZRaw, ActionMask = inp.ActionButtons });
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
                                    Broadcast(MsgSyncStatus, new SyncStatusDto { FrameId = rep.FrameId, Matched = !_desyncFlag, OnlineCount = _connToPlayer.Count, Detail = _desyncFlag ? _desyncDetail : "OK" });
                                }
                            }
                        }
                        break;
                    }
                }
            }
        }

        private void BroadcastRoomStateLocked() => Broadcast(MsgRoomState, new RoomStateDto { Phase = _phase, RandomSeed = _matchSeed, StageIndex = _stageIndex, TargetCoins = TargetCoinsForStage(_stageIndex), Roster = new List<PlayerMeta>(_roster.Values) });

        private void Send(int connId, int msgId, object dto)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            _transport.SendToClient(connId, new Packet(_seq++, msgId, NetScope.Global, string.Empty, bytes, bytes.Length));
        }

        private void Broadcast(int msgId, object dto)
        {
            if (_connToPlayer.Count == 0) return;
            byte[] bytes = Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(dto));
            foreach (int connId in _connToPlayer.Keys) _transport.SendToClient(connId, new Packet(_seq++, msgId, NetScope.Global, string.Empty, bytes, bytes.Length));
        }

        public void Dispose()
        {
            _running = false;
            try { _transport.StopServer(); } catch { }
            if (_transport is IDisposable disp) disp.Dispose();
        }
    }
}
