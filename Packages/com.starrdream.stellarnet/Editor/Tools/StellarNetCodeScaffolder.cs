#if UNITY_EDITOR
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using StellarNet.Lite.Runtime;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;
using StellarNet.Lite.Transports.KCP;
using StellarNet.Lite.Transports.TCP;
using UnityEditor;
using UnityEngine;

namespace StellarNet.Lite.Editor
{
    /// <summary>
    /// StellarNet 2.0 统一脚手架与项目诊断引擎（供 UI Toolkit Control Center 与 AI MCP Server 共同调用）。
    /// 让开发者与 AI 均可零出错生成协议、Global 模块、Room 组件(StateSync/Lockstep)、HTTP 弱联网接口与 DB 实体。
    /// </summary>
    public static class StellarNetCodeScaffolder
    {
        public sealed class ScaffoldResult
        {
            public bool Success;
            public string Message;
            public List<string> CreatedFiles = new List<string>();
        }

        public static ScaffoldResult ScaffoldProtocol(
            string protocolName,
            string scope = "Room",
            string direction = "C2S",
            int msgId = 0,
            List<(string Type, string Name)> fields = null,
            string outputDir = "Assets/Scripts/StellarNet/Protocols")
        {
            var res = new ScaffoldResult();
            string cleanName = SanitizeIdentifier(protocolName);
            if (string.IsNullOrEmpty(cleanName))
            {
                res.Message = "协议类名无效";
                return res;
            }

            bool isRoom = !string.Equals(scope, "Global", StringComparison.OrdinalIgnoreCase);
            bool isS2C = string.Equals(direction, "S2C", StringComparison.OrdinalIgnoreCase);
            string dirEnum = isS2C ? "NetDir.S2C" : "NetDir.C2S";
            string scopeEnum = isRoom ? "NetScope.Room" : "NetScope.Global";
            if (msgId <= 0)
            {
                msgId = SuggestNextMsgId(isRoom ? 2000 : 1000);
            }

            if (fields == null || fields.Count == 0)
            {
                fields = new List<(string, string)> { ("int", "Value"), ("string", "Message") };
            }

            var sb = new StringBuilder();
            sb.AppendLine("using System;");
            sb.AppendLine("using System.IO;");
            sb.AppendLine("using StellarNet.Lite.Shared.Core;");
            sb.AppendLine("using StellarNet.Lite.Shared.Infrastructure;");
            sb.AppendLine();
            sb.AppendLine("namespace Game.Network.Protocols");
            sb.AppendLine("{");
            sb.AppendLine($"    [NetMsg({msgId}, {scopeEnum}, {dirEnum})]");
            sb.AppendLine("    [Serializable]");
            sb.AppendLine($"    public sealed class {cleanName} : ILiteNetSerializable");
            sb.AppendLine("    {");
            foreach (var f in fields)
            {
                sb.AppendLine($"        public {f.Type} {SanitizeIdentifier(f.Name)};");
            }
            sb.AppendLine();
            sb.AppendLine("        public void Serialize(BinaryWriter writer)");
            sb.AppendLine("        {");
            foreach (var f in fields)
            {
                string fn = SanitizeIdentifier(f.Name);
                sb.AppendLine(f.Type == "string"
                    ? $"            writer.Write({fn} ?? string.Empty);"
                    : $"            writer.Write({fn});");
            }
            sb.AppendLine("        }");
            sb.AppendLine();
            sb.AppendLine("        public void Deserialize(BinaryReader reader)");
            sb.AppendLine("        {");
            foreach (var f in fields)
            {
                string fn = SanitizeIdentifier(f.Name);
                sb.AppendLine($"            {fn} = {GetBinaryReaderCall(f.Type)};");
            }
            sb.AppendLine("        }");
            sb.AppendLine("    }");
            sb.AppendLine("}");

            string filePath = WriteScriptFile(outputDir, cleanName + ".cs", sb.ToString());
            res.Success = true;
            res.CreatedFiles.Add(filePath);
            res.Message = $"协议 {cleanName} (MsgId={msgId}) 生成完成";
            return res;
        }

        public static ScaffoldResult ScaffoldGlobalModule(
            string moduleName,
            string outputDir = "Assets/Scripts/StellarNet/Modules")
        {
            var res = new ScaffoldResult();
            string clean = SanitizeIdentifier(moduleName);
            if (string.IsNullOrEmpty(clean)) { res.Message = "模块名无效"; return res; }

            int c2sId = SuggestNextMsgId(1200);
            int s2cId = c2sId + 1;
            string folder = Path.Combine(outputDir, clean).Replace('\\', '/');

            // 1. Shared Protocols
            string protoCode = $@"using System;
using System.IO;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;

namespace Game.Network.Modules.{clean}
{{
    [NetMsg({c2sId}, NetScope.Global, NetDir.C2S)]
    [Serializable]
    public sealed class C2S_{clean}Action : ILiteNetSerializable
    {{
        public string Payload;
        public void Serialize(BinaryWriter w) => w.Write(Payload ?? string.Empty);
        public void Deserialize(BinaryReader r) => Payload = r.ReadString();
    }}

    [NetMsg({s2cId}, NetScope.Global, NetDir.S2C)]
    [Serializable]
    public sealed class S2C_{clean}Result : ILiteNetSerializable
    {{
        public bool Success;
        public string Message;
        public void Serialize(BinaryWriter w) {{ w.Write(Success); w.Write(Message ?? string.Empty); }}
        public void Deserialize(BinaryReader r) {{ Success = r.ReadBoolean(); Message = r.ReadString(); }}
    }}
}}
";
            // 2. Server Global Module
            string serverCode = $@"using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;

namespace Game.Network.Modules.{clean}
{{
    [ServerModule(""Server{clean}Module"", ""{clean} 全局服务端业务模块"")]
    public sealed class Server{clean}Module
    {{
        private readonly ServerApp _app;

        public Server{clean}Module(ServerApp app)
        {{
            _app = app;
        }}

        [NetHandler]
        public void OnAction(Session session, C2S_{clean}Action msg)
        {{
            NetLogger.LogInfo(""Server{clean}Module"", $""收到客户端请求: Session={{session.SessionId}}, Payload={{msg.Payload}}"");
            _app.SendMessageToSession(session, new S2C_{clean}Result
            {{
                Success = true,
                Message = ""Server handled: "" + msg.Payload
            }});
        }}
    }}
}}
";
            // 3. Client Global Module
            string clientCode = $@"using StellarNet.Lite.Client.Core;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;

namespace Game.Network.Modules.{clean}
{{
    [ClientModule(""Client{clean}Module"", ""{clean} 全局客户端业务模块"")]
    public sealed class Client{clean}Module
    {{
        private readonly ClientApp _app;

        public Client{clean}Module(ClientApp app)
        {{
            _app = app;
        }}

        public void RequestAction(string payload)
        {{
            NetClient.Send(new C2S_{clean}Action {{ Payload = payload }});
        }}

        [NetHandler]
        public void OnResult(S2C_{clean}Result msg)
        {{
            NetLogger.LogInfo(""Client{clean}Module"", $""收到服务端响应: Success={{msg.Success}}, Message={{msg.Message}}"");
        }}
    }}
}}
";
            res.CreatedFiles.Add(WriteScriptFile(folder, $"{clean}Protocols.cs", protoCode));
            res.CreatedFiles.Add(WriteScriptFile(folder, $"Server{clean}Module.cs", serverCode));
            res.CreatedFiles.Add(WriteScriptFile(folder, $"Client{clean}Module.cs", clientCode));
            res.Success = true;
            res.Message = $"已生成完整 Global 模块 {clean} (含协议/服务端/客户端，共 3 个文件)";
            return res;
        }

        public static ScaffoldResult ScaffoldRoomComponent(
            string featureName,
            string syncMode = "StateSync",
            string outputDir = "Assets/Scripts/StellarNet/Rooms")
        {
            var res = new ScaffoldResult();
            string clean = SanitizeIdentifier(featureName);
            if (string.IsNullOrEmpty(clean)) { res.Message = "房间玩法名无效"; return res; }

            bool isLockstep = string.Equals(syncMode, "Lockstep", StringComparison.OrdinalIgnoreCase);
            int c2sId = SuggestNextMsgId(2200);
            int s2cId = c2sId + 1;
            string folder = Path.Combine(outputDir, clean).Replace('\\', '/');

            string protoCode = isLockstep
                ? $@"using System;
using System.IO;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;

namespace Game.Network.Rooms.{clean}
{{
    [NetMsg({c2sId}, NetScope.Room, NetDir.C2S)]
    [Serializable]
    public sealed class C2S_{clean}Input : ILiteNetSerializable
    {{
        public long MoveXRaw;
        public long MoveZRaw;
        public uint ActionMask;
        public void Serialize(BinaryWriter w) {{ w.Write(MoveXRaw); w.Write(MoveZRaw); w.Write(ActionMask); }}
        public void Deserialize(BinaryReader r) {{ MoveXRaw = r.ReadInt64(); MoveZRaw = r.ReadInt64(); ActionMask = r.ReadUInt32(); }}
    }}

    [NetMsg({s2cId}, NetScope.Room, NetDir.S2C)]
    [Serializable]
    public sealed class S2C_{clean}Frame : ILiteNetSerializable
    {{
        public int FrameId;
        public byte[] FrameBytes;
        public void Serialize(BinaryWriter w)
        {{
            w.Write(FrameId);
            int len = FrameBytes != null ? FrameBytes.Length : 0;
            w.Write(len);
            if (len > 0) w.Write(FrameBytes);
        }}
        public void Deserialize(BinaryReader r)
        {{
            FrameId = r.ReadInt32();
            int len = r.ReadInt32();
            FrameBytes = len > 0 ? r.ReadBytes(len) : Array.Empty<byte>();
        }}
    }}
}}
"
                : $@"using System;
using System.IO;
using StellarNet.Lite.Shared.Core;
using StellarNet.Lite.Shared.Infrastructure;

namespace Game.Network.Rooms.{clean}
{{
    [NetMsg({c2sId}, NetScope.Room, NetDir.C2S)]
    [Serializable]
    public sealed class C2S_{clean}Move : ILiteNetSerializable
    {{
        public float X;
        public float Z;
        public float Yaw;
        public byte AnimState;
        public void Serialize(BinaryWriter w) {{ w.Write(X); w.Write(Z); w.Write(Yaw); w.Write(AnimState); }}
        public void Deserialize(BinaryReader r) {{ X = r.ReadSingle(); Z = r.ReadSingle(); Yaw = r.ReadSingle(); AnimState = r.ReadByte(); }}
    }}

    [NetMsg({s2cId}, NetScope.Room, NetDir.S2C)]
    [Serializable]
    public sealed class S2C_{clean}State : ILiteNetSerializable
    {{
        public string SessionId;
        public float X;
        public float Z;
        public float Yaw;
        public byte AnimState;
        public void Serialize(BinaryWriter w) {{ w.Write(SessionId ?? string.Empty); w.Write(X); w.Write(Z); w.Write(Yaw); w.Write(AnimState); }}
        public void Deserialize(BinaryReader r) {{ SessionId = r.ReadString(); X = r.ReadSingle(); Z = r.ReadSingle(); Yaw = r.ReadSingle(); AnimState = r.ReadByte(); }}
    }}
}}
";

            string serverCode = isLockstep
                ? $@"using System.IO;
using StellarNet.Lite.Lockstep.Server;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Shared.Core;

namespace Game.Network.Rooms.{clean}
{{
    [RoomComponent(0, ""{clean}Lockstep"", ""{clean} 帧同步房间服务端组件"")]
    public sealed class Server{clean}RoomComponent : ServerRoomComponent
    {{
        private LockstepFrameServer _lockstep;

        public override void OnInit()
        {{
            _lockstep = new LockstepFrameServer(randomSeed: 2026UL, logicTickRate: 20);
        }}

        public override void OnMemberJoined(Session session)
        {{
            _lockstep.RegisterPlayer(session.ConnectionId);
        }}

        [NetHandler]
        public void OnInput(Session session, C2S_{clean}Input msg)
        {{
            _lockstep.SubmitInput(new LockstepPlayerInput
            {{
                PlayerId = session.ConnectionId,
                MoveXRaw = msg.MoveXRaw,
                MoveZRaw = msg.MoveZRaw,
                ActionMask = msg.ActionMask
            }});
        }}

        public override void OnTick()
        {{
            LockstepFrameData frame = _lockstep.SealNextFrame();
            using (var ms = new MemoryStream(64))
            using (var bw = new BinaryWriter(ms))
            {{
                frame.Serialize(bw);
                Room.BroadcastMessage(new S2C_{clean}Frame {{ FrameId = frame.FrameId, FrameBytes = ms.ToArray() }});
            }}
        }}
    }}
}}
"
                : $@"using StellarNet.Lite.Server.Core;
using StellarNet.Lite.Shared.Core;

namespace Game.Network.Rooms.{clean}
{{
    [RoomComponent(0, ""{clean}StateSync"", ""{clean} 状态同步房间服务端组件"")]
    public sealed class Server{clean}RoomComponent : ServerRoomComponent
    {{
        [NetHandler]
        public void OnMove(Session session, C2S_{clean}Move msg)
        {{
            Room.BroadcastMessage(new S2C_{clean}State
            {{
                SessionId = session.SessionId,
                X = msg.X,
                Z = msg.Z,
                Yaw = msg.Yaw,
                AnimState = msg.AnimState
            }});
        }}
    }}
}}
";

            string clientCode = isLockstep
                ? $@"using System;
using System.IO;
using StellarNet.Lite.Client.Core;
using StellarNet.Lite.Lockstep.Shared;
using StellarNet.Lite.Shared.Core;

namespace Game.Network.Rooms.{clean}
{{
    [RoomComponent(0, ""{clean}Lockstep"", ""{clean} 帧同步房间客户端组件"")]
    public sealed class Client{clean}RoomComponent : ClientRoomComponent
    {{
        public event Action<LockstepFrameData> OnFrameReceived;

        public void SendInput(long moveXRaw, long moveZRaw, uint actionMask)
        {{
            Room.SendMessage(new C2S_{clean}Input {{ MoveXRaw = moveXRaw, MoveZRaw = moveZRaw, ActionMask = actionMask }});
        }}

        [NetHandler]
        public void OnFrame(S2C_{clean}Frame msg)
        {{
            if (msg.FrameBytes == null || msg.FrameBytes.Length == 0) return;
            var frame = new LockstepFrameData();
            using (var ms = new MemoryStream(msg.FrameBytes))
            using (var br = new BinaryReader(ms))
            {{
                frame.Deserialize(br);
            }}
            OnFrameReceived?.Invoke(frame);
        }}
    }}
}}
"
                : $@"using System;
using StellarNet.Lite.Client.Core;
using StellarNet.Lite.Shared.Core;

namespace Game.Network.Rooms.{clean}
{{
    [RoomComponent(0, ""{clean}StateSync"", ""{clean} 状态同步房间客户端组件"")]
    public sealed class Client{clean}RoomComponent : ClientRoomComponent
    {{
        public event Action<S2C_{clean}State> OnPlayerStateReceived;

        public void SendMove(float x, float z, float yaw, byte animState)
        {{
            Room.SendMessage(new C2S_{clean}Move {{ X = x, Z = z, Yaw = yaw, AnimState = animState }});
        }}

        [NetHandler]
        public void OnState(S2C_{clean}State msg)
        {{
            OnPlayerStateReceived?.Invoke(msg);
        }}
    }}
}}
";

            res.CreatedFiles.Add(WriteScriptFile(folder, $"{clean}RoomProtocols.cs", protoCode));
            res.CreatedFiles.Add(WriteScriptFile(folder, $"Server{clean}RoomComponent.cs", serverCode));
            res.CreatedFiles.Add(WriteScriptFile(folder, $"Client{clean}RoomComponent.cs", clientCode));
            res.Success = true;
            res.Message = $"已生成 {syncMode} 房间玩法组件 {clean} (共 3 个文件)";
            return res;
        }

        public static ScaffoldResult ScaffoldHttpEndpoint(
            string route,
            string endpointName,
            string method = "Post",
            bool allowAnonymous = false,
            string outputDir = "Assets/Scripts/StellarNet/HttpEndpoints")
        {
            var res = new ScaffoldResult();
            string clean = SanitizeIdentifier(endpointName);
            if (string.IsNullOrEmpty(clean)) { res.Message = "接口名无效"; return res; }
            if (string.IsNullOrWhiteSpace(route)) route = "/api/" + clean.ToLowerInvariant();
            if (!route.StartsWith("/")) route = "/" + route;

            string httpMethod = string.Equals(method, "Get", StringComparison.OrdinalIgnoreCase) ? "HttpMethodType.Get" : "HttpMethodType.Post";
            string anonLiteral = allowAnonymous ? "true" : "false";

            string code = $@"using System.Threading.Tasks;
using StellarNet.Lite.HttpWeakNet.Client;
using StellarNet.Lite.HttpWeakNet.Server;
using StellarNet.Lite.HttpWeakNet.Shared;

namespace Game.Network.Http
{{
    [HttpRoute(""{route}"", {httpMethod}, allowAnonymous: {anonLiteral})]
    public sealed class {clean}Req
    {{
        public string Param;
    }}

    public sealed class {clean}Resp
    {{
        public bool Ok;
        public string Result;
    }}

    /// <summary>
    /// 服务端路由注册与客户端调用示例（零反射强类型弱联网接口）。
    /// </summary>
    public static class {clean}Endpoint
    {{
        public static void RegisterOnServer(HttpWeakNetRouter router)
        {{
            router.Register<{clean}Req, {clean}Resp>(""{route}"", {httpMethod}, (ctx, req) =>
            {{
                return Task.FromResult(new {clean}Resp
                {{
                    Ok = true,
                    Result = $""User={{ctx.UserId}}, Param={{req.Param}}""
                }});
            }}, allowAnonymous: {anonLiteral});
        }}

        public static Task<HttpResult<{clean}Resp>> CallFromClientAsync(StellarNetHttpClient client, string param, string idempotencyKey = null)
        {{
            return client.PostAsync<{clean}Req, {clean}Resp>(""{route}"", new {clean}Req {{ Param = param }}, idempotencyKey: idempotencyKey);
        }}
    }}
}}
";
            string filePath = WriteScriptFile(outputDir, $"{clean}Endpoint.cs", code);
            res.CreatedFiles.Add(filePath);
            res.Success = true;
            res.Message = $"已生成 HTTP 弱联网接口 {clean} ({route})";
            return res;
        }

        public static ScaffoldResult ScaffoldDbEntity(
            string entityName,
            string collectionName = "",
            string outputDir = "Assets/Scripts/StellarNet/Persistence")
        {
            var res = new ScaffoldResult();
            string clean = SanitizeIdentifier(entityName);
            if (string.IsNullOrEmpty(clean)) { res.Message = "实体名无效"; return res; }
            if (string.IsNullOrWhiteSpace(collectionName)) collectionName = clean.ToLowerInvariant() + "s";

            string code = $@"using System;
using System.Threading;
using System.Threading.Tasks;
using StellarNet.Lite.Server.Persistence;

namespace Game.Server.Persistence
{{
    [Serializable]
    public sealed class {clean}Doc : IEntityDocument
    {{
        public string Id {{ get; set; }}
        public long Version {{ get; set; }}
        public DateTime UpdatedAtUtc {{ get; set; }}

        public string DisplayName {{ get; set; }}
        public int Score {{ get; set; }}
    }}

    /// <summary>
    /// {clean} 仓储封装（兼容 InMemory JSON / MySQL / MongoDB，内置 CAS 乐观锁与 DirtyEntityFlusher 批量落盘）。
    /// </summary>
    public sealed class {clean}RepositoryService : IDisposable
    {{
        private readonly IRepository<{clean}Doc> _repo;
        private readonly DirtyEntityFlusher<{clean}Doc> _flusher;

        public {clean}RepositoryService(IDatabaseProvider provider)
        {{
            _repo = provider.GetRepository<{clean}Doc>(""{collectionName}"");
            _flusher = new DirtyEntityFlusher<{clean}Doc>(_repo, TimeSpan.FromSeconds(10));
        }}

        public async Task<{clean}Doc> GetOrCreateAsync(string id, CancellationToken ct = default)
        {{
            {clean}Doc doc = await _repo.GetAsync(id, ct).ConfigureAwait(false);
            if (doc == null)
            {{
                doc = new {clean}Doc {{ Id = id, DisplayName = id }};
                await _repo.UpsertAsync(doc, ct).ConfigureAwait(false);
            }}
            return doc;
        }}

        public async Task<CasWriteResult> AddScoreSafeAsync(string id, int delta, CancellationToken ct = default)
        {{
            {clean}Doc doc = await GetOrCreateAsync(id, ct).ConfigureAwait(false);
            long expectedVersion = doc.Version;
            doc.Score += delta;
            return await _repo.CompareAndSwapAsync(doc, expectedVersion, ct).ConfigureAwait(false);
        }}

        public void MarkDirty({clean}Doc doc) => _flusher.MarkDirty(doc);
        public Task<int> FlushAsync(CancellationToken ct = default) => _flusher.FlushAllAsync(ct);
        public void Dispose() => _flusher.Dispose();
    }}
}}
";
            string filePath = WriteScriptFile(outputDir, $"{clean}RepositoryService.cs", code);
            res.CreatedFiles.Add(filePath);
            res.Success = true;
            res.Message = $"已生成数据库持久化实体与仓储服务 {clean}Doc ({collectionName})";
            return res;
        }

        public static ScaffoldResult SetupCurrentSceneLauncher(string transport = "kcp")
        {
            var res = new ScaffoldResult();
            bool useKcp = !string.Equals(transport, "tcp", StringComparison.OrdinalIgnoreCase);

#if UNITY_2023_1_OR_NEWER
            StellarNetAppManager existing = UnityEngine.Object.FindFirstObjectByType<StellarNetAppManager>();
#else
            StellarNetAppManager existing = UnityEngine.Object.FindObjectOfType<StellarNetAppManager>();
#endif
            if (existing != null)
            {
                res.Success = true;
                res.Message = $"当前场景已存在 StellarNetAppManager ({existing.gameObject.name})";
                return res;
            }

            var root = new GameObject(useKcp ? "StellarNet_KcpRoot" : "StellarNet_TcpRoot");
            if (useKcp) root.AddComponent<KcpTransportProvider>();
            else root.AddComponent<TcpTransportProvider>();
            root.AddComponent<StellarNetAppManager>();
            Undo.RegisterCreatedObjectUndo(root, "Create StellarNetAppManager");

            res.Success = true;
            res.Message = $"已在当前场景装配 {root.name} (StellarNetAppManager + {(useKcp ? "KcpTransportProvider" : "TcpTransportProvider")})";
            return res;
        }

        public static Dictionary<string, object> DiagnoseProject()
        {
            var issues = new List<string>();
            var ok = new List<string>();

            string genDir = Path.GetFullPath("Assets/StellarNetLiteGenerated");
            if (Directory.Exists(genDir) && Directory.GetFiles(genDir, "*.cs", SearchOption.AllDirectories).Length > 0)
            {
                ok.Add("已生成静态协议/组件注册表 (Assets/StellarNetLiteGenerated)");
            }
            else
            {
                issues.Add("缺少静态代码生成产物，请执行 stellarnet_run_codegen");
            }

            NetConfig cfg = NetConfigLoader.LoadRuntimeConfigSync();
            if (cfg != null && cfg.Port > 0)
            {
                ok.Add($"网络配置有效: {cfg.Ip}:{cfg.Port} ({cfg.TickRate}Hz)");
            }
            else
            {
                issues.Add("未检测到有效 netconfig.json，请保存网络配置");
            }

            string serverHostCsproj = Path.GetFullPath("Packages/com.starrdream.stellarnet/ServerTemplate~/ServerHost/StellarNet.ServerHost.csproj");
            if (File.Exists(serverHostCsproj))
            {
                ok.Add("纯 C# .NET 8 控制台服务端模板就绪");
            }
            else
            {
                issues.Add("未找到 ServerTemplate~/ServerHost");
            }

            return new Dictionary<string, object>
            {
                { "healthy", issues.Count == 0 },
                { "passedChecks", ok },
                { "issues", issues }
            };
        }

        private static int SuggestNextMsgId(int baseId)
        {
            int maxId = baseId;
            foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type[] types;
                try { types = asm.GetTypes(); } catch { continue; }
                foreach (Type t in types)
                {
                    var attr = (NetMsgAttribute)Attribute.GetCustomAttribute(t, typeof(NetMsgAttribute));
                    if (attr != null && attr.Id >= baseId && attr.Id < baseId + 1000 && attr.Id >= maxId)
                    {
                        maxId = attr.Id + 1;
                    }
                }
            }
            return maxId;
        }

        private static string GetBinaryReaderCall(string typeName)
        {
            switch (typeName)
            {
                case "int": return "reader.ReadInt32()";
                case "long": return "reader.ReadInt64()";
                case "float": return "reader.ReadSingle()";
                case "double": return "reader.ReadDouble()";
                case "bool": return "reader.ReadBoolean()";
                case "byte": return "reader.ReadByte()";
                case "uint": return "reader.ReadUInt32()";
                case "ulong": return "reader.ReadUInt64()";
                default: return "reader.ReadString()";
            }
        }

        private static string WriteScriptFile(string assetDir, string fileName, string content)
        {
            string normalizedDir = string.IsNullOrWhiteSpace(assetDir) ? "Assets/Scripts/StellarNet" : assetDir.Replace('\\', '/').TrimEnd('/');
            string fullDir = Path.GetFullPath(normalizedDir);
            Directory.CreateDirectory(fullDir);
            string fullPath = Path.Combine(fullDir, fileName);
            File.WriteAllText(fullPath, content, new UTF8Encoding(false));
            AssetDatabase.Refresh();
            return normalizedDir + "/" + fileName;
        }

        private static string SanitizeIdentifier(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            var sb = new StringBuilder();
            foreach (char c in raw.Trim())
            {
                if (char.IsLetterOrDigit(c) || c == '_') sb.Append(c);
            }
            if (sb.Length > 0 && char.IsDigit(sb[0])) sb.Insert(0, '_');
            return sb.ToString();
        }
    }
}
#endif
