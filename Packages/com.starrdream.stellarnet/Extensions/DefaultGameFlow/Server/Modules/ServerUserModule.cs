using System;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Shared.Protocol;

namespace StellarNet.Lite.Server.Modules
{
    /// <summary>
    /// 用户鉴权与登录模块。
    /// </summary>
    [ServerModule("ServerUserModule", "用户鉴权与登录模块")]
    public sealed class ServerUserModule
    {
        /// <summary>
        /// 可插拔登录鉴权钩子（纯底座扩展点，由业务层在启动时注入 JWT / 平台票据 / 数据库校验逻辑）。
        /// 未设置时默认仅校验账号非空与最低版本号。
        /// </summary>
        public static Func<Session, C2S_Login, (bool Allowed, string RejectReason)> CustomAuthValidator { get; set; }

        // 当前服务端应用实例。
        private readonly ServerApp _app;

        /// <summary>
        /// 创建用户鉴权模块。
        /// </summary>
        public ServerUserModule(ServerApp app)
        {
            _app = app;
        }

        /// <summary>
        /// 处理登录请求。
        /// </summary>
        [NetHandler]
        public void OnC2S_Login(Session session, C2S_Login msg)
        {
            string accountId = string.IsNullOrWhiteSpace(msg.AccountId) ? string.Empty : msg.AccountId.Trim();
            NetLogger.LogInfo(
                "ServerUserModule",
                "登录请求",
                sessionId: session.SessionId,
                extraContext: $"AccountId:{accountId}, Version:{msg.ClientVersion}");

            if (string.IsNullOrWhiteSpace(msg.AccountId))
            {
                NetLogger.LogWarning("ServerUserModule", "登录拒绝: AccountId 为空", sessionId: session.SessionId);
                return;
            }

            if (string.IsNullOrWhiteSpace(msg.ClientVersion))
            {
                _app.SendMessageToSession(session, new S2C_LoginResult { Success = false, Reason = "客户端版本过旧，请更新游戏" });
                NetLogger.LogWarning(
                    "ServerUserModule",
                    "登录拒绝: ClientVersion 为空",
                    sessionId: session.SessionId,
                    extraContext: $"AccountId:{accountId}");
                return;
            }

            string minClientVersion = _app.Config != null ? _app.Config.MinClientVersion : "0.0.1";
            if (Version.TryParse(msg.ClientVersion, out Version clientVer) && Version.TryParse(minClientVersion, out Version minVer))
            {
                if (clientVer < minVer)
                {
                    _app.SendMessageToSession(
                        session,
                        new S2C_LoginResult { Success = false, Reason = $"客户端版本过旧，请更新至 {minClientVersion} 或以上" });
                    NetLogger.LogWarning(
                        "ServerUserModule",
                        $"登录拒绝: 版本过旧, Client:{msg.ClientVersion}, Min:{minClientVersion}",
                        sessionId: session.SessionId,
                        extraContext: $"AccountId:{accountId}");
                    return;
                }
            }
            else if (!string.Equals(msg.ClientVersion, minClientVersion, StringComparison.Ordinal))
            {
                _app.SendMessageToSession(
                    session,
                    new S2C_LoginResult { Success = false, Reason = $"客户端版本不匹配，请更新至 {minClientVersion}" });
                NetLogger.LogWarning(
                    "ServerUserModule",
                    $"登录拒绝: 版本不匹配, Client:{msg.ClientVersion}, Min:{minClientVersion}",
                    sessionId: session.SessionId,
                    extraContext: $"AccountId:{accountId}");
                return;
            }

            // 业务自定义鉴权钩子（在顶号和创建正式 Session 之前拦截非法登录）
            var validator = CustomAuthValidator;
            if (validator != null)
            {
                var (allowed, rejectReason) = validator(session, msg);
                if (!allowed)
                {
                    string reason = string.IsNullOrWhiteSpace(rejectReason) ? "鉴权未通过" : rejectReason;
                    _app.SendMessageToSession(session, new S2C_LoginResult { Success = false, Reason = reason });
                    NetLogger.LogWarning("ServerUserModule", $"登录拒绝(自定义鉴权): {reason}", sessionId: session.SessionId, extraContext: $"AccountId:{accountId}");
                    return;
                }
            }

            Session oldSession = _app.GetSessionByAccountId(accountId);
            if (oldSession != null)
            {
                if (oldSession == session)
                {
                    bool hasRoom = TryGetRecoverableRoom(oldSession, out _, out _);
                    _app.SendMessageToSession(
                        oldSession,
                        new S2C_LoginResult { Success = true, SessionId = oldSession.SessionId, HasReconnectRoom = hasRoom });
                    NetLogger.LogInfo(
                        "ServerUserModule",
                        $"登录复用完成: HasReconnectRoom:{hasRoom}",
                        oldSession.CurrentRoomId,
                        oldSession.SessionId,
                        $"AccountId:{accountId}");
                    return;
                }

                if (oldSession.IsOnline)
                {
                    NetLogger.LogWarning(
                        "ServerUserModule",
                        "挤下线旧会话: 账号在其他连接登录",
                        oldSession.CurrentRoomId,
                        oldSession.SessionId,
                        $"AccountId:{accountId}");
                    _app.SendMessageToSession(oldSession, new S2C_KickOut { Reason = "账号在其他设备登录" });
                    _app.UnbindConnection(oldSession);
                }

                // 先移除当前临时会话，再把物理连接切回旧会话。
                _app.RemoveSession(session.SessionId);
                _app.BindConnection(oldSession, session.ConnectionId);
                oldSession.ResetSeq(session.LastReceivedSeq);

                bool hasReconnectRoom = TryGetRecoverableRoom(oldSession, out _, out _);
                _app.SendMessageToSession(
                    oldSession,
                    new S2C_LoginResult { Success = true, SessionId = oldSession.SessionId, HasReconnectRoom = hasReconnectRoom });

                NetLogger.LogInfo(
                    "ServerUserModule",
                    $"重登完成: HasReconnectRoom:{hasReconnectRoom}",
                    oldSession.CurrentRoomId,
                    oldSession.SessionId,
                    $"AccountId:{accountId}, ConnectionId:{session.ConnectionId}");
                ServerLobbyModule.BroadcastPlayerStateChange(_app, oldSession, false);
                return;
            }

            _app.RemoveSession(session.SessionId);

            var authSession = new Session(session.SessionId, accountId, session.ConnectionId, _app.CurrentRealtimeSinceStartup);
            authSession.ResetSeq(session.LastReceivedSeq);
            _app.RegisterSession(authSession);

            _app.SendMessageToSession(
                authSession,
                new S2C_LoginResult { Success = true, SessionId = authSession.SessionId, HasReconnectRoom = false });

            NetLogger.LogInfo(
                "ServerUserModule",
                "首次登录完成",
                sessionId: authSession.SessionId,
                extraContext: $"AccountId:{accountId}");
            ServerLobbyModule.BroadcastPlayerStateChange(_app, authSession, false);
        }

        /// <summary>
        /// 处理重连确认请求。
        /// </summary>
        [NetHandler]
        public void OnC2S_ConfirmReconnect(Session session, C2S_ConfirmReconnect msg)
        {
            string roomId = session.CurrentRoomId;
            NetLogger.LogInfo(
                "ServerUserModule",
                $"重连确认请求: Accept:{msg.Accept}",
                roomId,
                session.SessionId);

            if (!msg.Accept)
            {
                string recoverableRoomId = !string.IsNullOrEmpty(session.CurrentRoomId) ? session.CurrentRoomId : session.RecoverableRoomId;
                Room room = string.IsNullOrEmpty(recoverableRoomId) ? null : _app.GetRoom(recoverableRoomId);
                if (room != null)
                {
                    room.RemoveMember(session);
                }
                else
                {
                    session.UnbindRoom();
                }

                session.ClearRecoverableRoom();

                _app.SendMessageToSession(session, new S2C_ReconnectResult { Success = false, Reason = "已放弃重连" });
                NetLogger.LogInfo("ServerUserModule", "重连放弃完成", roomId, session.SessionId);
                return;
            }

            if (!TryGetRecoverableRoom(session, out Room roomOut, out string reason))
            {
                _app.SendMessageToSession(session, new S2C_ReconnectResult { Success = false, Reason = reason });
                NetLogger.LogWarning("ServerUserModule", $"重连拒绝: {reason}", roomId, session.SessionId);
                return;
            }

            _app.SendMessageToSession(
                session,
                new S2C_ReconnectResult { Success = true, RoomId = roomOut.RoomId, ComponentIds = roomOut.ComponentIds });
            NetLogger.LogInfo(
                "ServerUserModule",
                $"重连确认完成: ComponentCount:{roomOut.ComponentIds.Length}",
                roomOut.RoomId,
                session.SessionId);
        }

        /// <summary>
        /// 处理重连就绪请求。
        /// </summary>
        [NetHandler]
        public void OnC2S_ReconnectReady(Session session, C2S_ReconnectReady msg)
        {
            string roomId = !string.IsNullOrEmpty(session.CurrentRoomId) ? session.CurrentRoomId : session.RecoverableRoomId;
            NetLogger.LogInfo("ServerUserModule", "重连就绪请求", roomId, session.SessionId);
            if (string.IsNullOrEmpty(roomId))
            {
                _app.SendMessageToSession(session, new S2C_RoomSetupResult { Success = false, RoomId = string.Empty, Reason = "当前没有可恢复房间" });
                NetLogger.LogWarning("ServerUserModule", "重连就绪跳过: 当前未绑定房间", sessionId: session.SessionId);
                return;
            }

            if (!TryGetRecoverableRoom(session, out Room room, out string reason))
            {
                _app.SendMessageToSession(session, new S2C_RoomSetupResult { Success = false, RoomId = roomId, Reason = reason });
                NetLogger.LogWarning("ServerUserModule", $"重连就绪跳过: {reason}", roomId, session.SessionId);
                return;
            }

            if (string.IsNullOrEmpty(session.CurrentRoomId))
            {
                if (!room.ResumeMember(session, out string resumeReason))
                {
                    _app.SendMessageToSession(session, new S2C_RoomSetupResult { Success = false, RoomId = roomId, Reason = resumeReason });
                    NetLogger.LogWarning("ServerUserModule", $"重连就绪跳过: {resumeReason}", roomId, session.SessionId);
                    return;
                }
            }

            _app.SendMessageToSession(session, new S2C_RoomSetupResult { Success = true, RoomId = room.RoomId });
            session.SetRoomReady(true);
            room.TriggerReconnectSnapshot(session);
            NetLogger.LogInfo("ServerUserModule", "重连快照触发完成", roomId, session.SessionId);
        }

        private bool TryGetRecoverableRoom(Session session, out Room room, out string reason)
        {
            room = null;
            reason = string.Empty;
            string recoverableRoomId = !string.IsNullOrEmpty(session?.CurrentRoomId) ? session.CurrentRoomId : session?.RecoverableRoomId;
            if (session == null || string.IsNullOrEmpty(recoverableRoomId))
            {
                reason = "当前没有可恢复房间";
                return false;
            }

            room = _app.GetRoom(recoverableRoomId);
            if (room == null)
            {
                session.UnbindRoom();
                session.ClearRecoverableRoom();
                reason = "房间已解散";
                return false;
            }

            RoomRuntimeSnapshot snapshot = room.GetRuntimeSnapshot();
            if (snapshot != null && snapshot.State == RoomState.Finished)
            {
                if (room.GetMember(session.SessionId) != null)
                {
                    room.RemoveMember(session);
                }
                else
                {
                    session.UnbindRoom();
                }

                session.ClearRecoverableRoom();
                room = null;
                reason = "对局已结束";
                return false;
            }

            if (room.GetMember(session.SessionId) == null)
            {
                session.UnbindRoom();
                session.ClearRecoverableRoom();
                room = null;
                reason = "房间恢复上下文已失效";
                return false;
            }

            return true;
        }
    }
}
