# StellarNet Lite 2.1 架构说明（三层清晰模型 · 双端能力严格一致）

## 1. 一句话定位
**一份业务代码，在 Unity 内完成双端联调，导出后以纯 C# (.NET 8) 无头服务端独立部署；客户端启用的每项能力，服务端必定配备完全对应的处理模块。**

---

## 2. 三层架构总览

```text
+-----------------------------------------------------------------------------+
|  Layer 1 · Core 底座（双端永远常驻，不可关闭，唯一游戏主端口 netconfig.json）     |
|  - 物理传输层：KCP / TCP (kcp2k / Telepathy-style framed TCP)                |
|  - 会话与房间：ServerApp / ClientApp / Session / Room / RoomScheduler         |
|  - 核心业务流：登录鉴权 (C2S_Login) / 建房入房 (RoomModule) / 心跳 (Ping)      |
|  - 安全与运维：AES-256-CBC + HMAC 加密 / 限流 / /healthz / /metrics           |
+-----------------------------------------------------------------------------+
|  Layer 2 · 双端对称能力包（由 server_profile.json 统一控制 Client & Server）   |
|  - Lockstep    : Fix64 定点数 + 确定性碰撞 + 封帧器（复用游戏主端口 Room）       |
|  - StateSync   : 空间网格 AOI + 28B 量化 + 预测回滚（复用游戏主端口 Room）       |
|  - ObjectSync  : NetTransform / NetAnimator 房间实体自动同步组件               |
|  - Replay      : 房间确定性录像录制、分段下载与回放                             |
|  - HttpWeakNet : HTTP 弱网接口 + 幂等防重（独立 HTTP 端口，默认 18080）         |
+-----------------------------------------------------------------------------+
|  Layer 3 · 服务端基础设施（仅服务端生效，不影响客户端协议）                      |
|  - Persistence : InMemory / MySQL / MongoDB 仓储 + Write-Behind + CAS        |
|  - EnableHotfix: false = 业务直编进 ServerHost（推荐默认）                     |
|                  true  = 业务编入可零断线热切的 ServerHotfix.dll (ALC)        |
+-----------------------------------------------------------------------------+
```

---

## 3. 端口规划（彻底消除多端口混乱）

正式导出的 `.NET 8` 服务端最多只有 **3 个清晰端口**：

| 端口 | 来源配置 | 用途 | 是否必选 |
| :--- | :--- | :--- | :---: |
| **游戏主端口**（默认 `7777`） | `netconfig.json -> Port` | 全部 KCP/TCP 游戏连接：登录鉴权、大厅、帧同步房间、状态同步房间、实体同步、录像 | **必选（唯一游戏端口）** |
| **HTTP 端口**（默认 `18080`） | `server_profile.json -> HttpPort` | 弱联网 HTTP 接口（登录/商城/排行榜等） | 仅勾选 `HttpWeakNet` |
| **运维端口**（默认 `18090`） | `server_profile.json -> AdminPort` | `/healthz`、`/readyz`、`/metrics`、`/admin/status`、`/admin/hotfix` | 可选（设 `0` 关闭） |

---

## 4. 双端一致性保证机制

1. **同一份能力清单 (`Assets/StreamingAssets/NetConfig/server_profile.json`)**：
   - Unity 客户端启动时，`StellarNetAppManager` 读取该文件并过滤可选的 `IRuntimeFeatureBridge`（Core 桥永远常驻，`ObjectSync`/`Replay` 按清单开关）。
   - 导出 `.NET 8` 服务端时，`ServerExporter` 读取同一份文件，并执行 `InspectFeatureParity` 扫描客户端业务源码：若客户端引用了某个能力包而配置尚未勾选，导出时会自动补齐对应服务端模块，避免“客户端发包、服务端无处理”。
2. **唯一的 `.NET 8` 自动引导入口 (`GameGenerated/ServerAutoBootstrap.cs`)**：
   - 每次导出固定只生成 **1 个** `ServerAutoBootstrap.cs`，集中列出全部已启用协议分片、未鉴权白名单（如 `C2S_Login = 100`）、全局模块与房间组件工厂。
   - **Host 直编模式 (`EnableHotfix = false`)**：`ServerAutoBootstrap.cs` 位于 `ServerHost/GameGenerated/`，进程启动通过 `[ModuleInitializer]` 自动装配，不生成 `ServerHotfix` 工程。
   - **ALC 热更模式 (`EnableHotfix = true`)**：`ServerAutoBootstrap.cs` 位于 `ServerHotfix/GameGenerated/`，内含 `ServerAutoHotfixEntry (IServerHotfixEntry)`，加载和热切时自动调用 `NetMessageMapper.Reload()` 并保留未鉴权白名单。

---

## 5. 标准业务开发流程（3 步上线）

1. **在 Unity 中写业务代码**：
   - `Assets/.../Shared/`：定义 `[NetMsg(id, NetScope, NetDir)]` 协议与纯 C# 共享模拟逻辑。
   - `Assets/.../Server/`：编写纯 C# `ServerRoomComponent` / `[ServerModule]`（不引用 `UnityEngine`）。
   - `Assets/.../Client/`：编写 `ClientRoomComponent` 与 UI/表现层，场景挂载 `StellarNetAppManager`。
2. **在 Unity 中联调与检查**：
   - 打开 `Window -> StellarNet Lite -> Control Center`，在「能力与配置」点击 **「扫描项目代码并同步双端能力」** 并保存。
   - 直接在 Editor 中用 Host/Client 或 Multi-Play 完成多人联调验证。
3. **一键导出独立 `.NET 8` 服务端**：
   - 在「服务端与热更」页点击 **「导出并构建发布包 (dotnet publish)」**，运行 `Publish/<rid>/StartServer.bat`（或 `start-server.sh`）即可上线。
