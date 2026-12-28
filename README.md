<div align="center">

# StellarNet Lite 2.0

**Unity 统一双端开发 · 纯 .NET 8 无头服务端与零断线 ALC 热更 · 多同步模式 · 原生 AI MCP 工作流**

[![Unity](https://img.shields.io/badge/Unity-2022.3%20LTS%20~%20Unity%206+-000000?logo=unity&logoColor=white)](https://unity.com/)
[![.NET](https://img.shields.io/badge/.NET-8.0%20Headless%20Server-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![UPM](https://img.shields.io/badge/UPM-Git%20URL%20Ready-2ea44f)](https://docs.unity3d.com/Manual/upm-ui-giturl.html)
[![MCP](https://img.shields.io/badge/AI-MCP%20Streamable%20HTTP-blue)](#5-ai--mcp-工作流与控制台)
[![License](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE.text)

**简体中文** | [English](README_EN.md) | [更新日志](CHANGELOG.md) | [文档中心](Docs/)

</div>

---

## 为什么是 StellarNet Lite 2.0？

**StellarNet Lite 2.0** 是一套面向 Unity（2022.3 LTS 至 Unity 6+）的工程级 C# 联机网络框架。相比 v1.x，2.0 完成了从“单工程源码目录”到**现代化 UPM 插件 + 独立 .NET 8 可热更服务端生态**的全面演进：

- **Unity 统一开发 + 独立 .NET 8 服务端部署**：在 Unity 内一套 C# 代码同时写客户端与服务端；`Shared` / `Server` 严格开启 `noEngineReferences: true` 零引擎依赖，开发期在 Unity Editor 内同进程跑 `1 Server + N Clients` 秒级验证，发布时一键导出纯 `.NET 8` 无头服务端与 `Dockerfile`。
- **零断线服务端热更新（代码 + 配置）**：基于 `.NET 8` 可卸载 `AssemblyLoadContext(isCollectible: true)` + `HotfixScope` 托管机制，实现业务 `Hotfix.dll` 在线原子切换、玩家不断线、旧 ALC 被 GC 彻底回收；配置支持 `FileSystemWatcher` 原子快照热更与非法自动回滚。
- **三大同步模式开箱即用**：**HTTP 弱联网**（鉴权/幂等防重/重试）、**状态同步 2.0**（AOI 空间网格 + Smallest-Three 量化压缩 + 预测回滚校正）、**帧同步 Lockstep**（Q32.32 确定性定点数 `Fix64` + 内置确定性碰撞 + 可插拔 `ILockstepPhysicsWorld` + 断线追帧 + `StateHash` 不同步诊断）。
- **服务端数据库与缓存适配层**：内置 `InMemory`（Editor 零配置直跑 + 本地 JSON 落盘）、`MySQL`（`MySqlConnector`）、`MongoDB`（官方驱动）与 `DirtyEntityFlusher` 异步批落盘，严格隔离在服务端侧，**Unity 客户端零数据库 DLL 污染**。
- **原生 AI MCP + 现代化 UI Toolkit 控制台**：内置标准 MCP Server（`http://127.0.0.1:8095/mcp`）、7 标签页 UI Toolkit 控制台、权限白名单、审计日志与一键安装 AI Skills（Antigravity / Claude Code / Cursor / Codex）。

---

## 1. 核心架构总览

```mermaid
flowchart LR
    subgraph Unity["Unity 工程 (2022.3 LTS ~ 6+)"]
        Control["UI Toolkit 控制台 & MCP (:8095)"]
        MultiPlay["Editor Multi-Play (1 Server + N Clients)"]
        Client["Client Runtime & Extensions"]
        Gen["Assets/StellarNetLiteGenerated (自注册)"]
    end

    subgraph PureCore["纯 C# 核心 (noEngineReferences: true)"]
        Shared["StellarNet.Shared (协议 / 配置热更 / NetMath)"]
        Server["StellarNet.Server (ServerApp / Room / Hotfix契约 / DB契约)"]
        Transports["KCP / TCP / UDP / InMemorySwitch"]
        Sync["HttpWeakNet / StateSync 2.0 / Lockstep"]
    end

    subgraph DotNet8["导出独立无头服务端 (.NET 8 + Docker)"]
        Host["ServerHost (常驻主域 + Admin HTTP :18090)"]
        ALC["Hotfix.dll (可卸载 ALC 零断线热切)"]
        DB["MySQL / MongoDB / InMemory + Write-Behind"]
    end

    Unity --> PureCore
    Gen -. "反向注入" .-> PureCore
    Control -. "一键导出 / 热推 DLL" .-> Host
    Host --> Server
    Host --> ALC
    Host --> DB
```

---

## 2. 通过 Unity Package Manager (UPM) 安装与更新

### 安装（推荐 Git URL）
1. 打开 Unity -> `Window -> Package Manager`
2. 点击左上角 **`+`** -> **`Add package from git URL...`**
3. 输入以下地址：

```text
https://github.com/StarrDream/StellarNetLite.git?path=/Packages/com.starrdream.stellarnet#v2
```

> 锁定正式发行版本时可将 `#v2` 替换为具体 Tag（如 `#v2.0.0`）。

### 或手动写入 `Packages/manifest.json`

```json
{
  "dependencies": {
    "com.starrdream.stellarnet": "https://github.com/StarrDream/StellarNetLite.git?path=/Packages/com.starrdream.stellarnet#v2"
  }
}
```

### 导入官方双精品示例（全零 TMP 依赖 · 圆角现代 HUD · 自由行动 Bot · 一键中英文切换）
安装完成后，在 Package Manager 中选中 **StellarNet Lite** -> 展开 **Samples** 即可按需一键 Import。**无需导入 TextMeshPro 字体包即可直接运行**，所有界面采用 Unity 内置 `Text` + 程序圆角玻璃拟态 UI，支持右上角一键切换 **中文 / EN**，并可在 **`StellarNetLite -> Control Center`** 内一键启动纯 C# 控制台服务端或构建多开 Windows `.exe`：
- `StateSyncDemo`（状态同步 3D 社交广场）：`Scenes/StateSyncDemo.unity` — 连接纯 C# 控制台服务端 (`:7785` + HTTP `:18080`) / Unity Host / 单机立即体验；玩家纯手动 WASD 控制 + `[1]` 摆手打招呼 + `[2]` 交谈互动（完整 `Idle / Walk / Wave / Talk` 人形动画），支持动态增删**自由行动并主动打招呼的 Bot**，并内置弱联网领奖（`/api/demo/mail/claim`）与多端共享排行榜抽屉。
- `LockstepDemo`（帧同步 3D 定点数竞技场）：`Scenes/LockstepDemo.unity` — 连接纯 C# 控制台服务端 (`:7780`) / Unity Host / 单机闭环；大厅准备 -> 30 秒 `Fix64` 定点数 3D 抢金币碰撞（玩家纯手动控制 + 动态增删**确定性自由行动 Bot** + 晚加入追帧 + 实时 `StateHash` 校验）-> 结算 -> 零流量确定性录像回放 -> 再来一局。

> 📘 纯 C# 控制台服务端启动、**MySQL / MongoDB / InMemory 数据库连接代码示例**与**弱联网新增接口教程**详见：[Docs/ServerAndDatabaseGuide.md](Docs/ServerAndDatabaseGuide.md) 及 `ServerTemplate~/ServerHost/Samples/`。

---

## 3. 快速上手（30 秒体验 2.0）

1. 打开菜单 **`StellarNetLite -> Control Center 控制台 (2.0)`**。
2. 在 **Dashboard** 页点击 **强制重新生成协议与组件表**（自动生成到 `Assets/StellarNetLiteGenerated/` 并通过 `[RuntimeInitializeOnLoadMethod]` 反向注入只读 UPM 包）。
3. 切到 **Multi-Play 多端联调** 页，点击 **启动同进程多端联调**，即可在当前 Editor 内同时运行 `1 Server + N Clients` 并实时拖动延迟/抖动/丢包滑条验证。
4. 切到 **Server Export & Hotfix** 页，点击 **一键导出 .NET 8 无头服务端**，导出目录直接执行：
   ```bash
   dotnet run --project ServerHost/StellarNet.ServerHost.csproj -- --transport kcp --config-dir Config --admin-port 18090
   ```
5. 线上推送业务热更 DLL（零断线热切）：
   - 在控制台直接选择编译后的 `StellarNet.ServerHotfix.dll` 点击 **零断线推送 Hotfix DLL**；
   - 或调用本地运维接口 `POST http://127.0.0.1:18090/admin/hotfix`。

---

## 4. 三大同步模式与数据库选型对比

| 能力模块 | 核心类 / 命名空间 | 适用场景 | 关键特性 |
| :--- | :--- | :--- | :--- |
| **HTTP 弱联网** | `StellarNet.Lite.HttpWeakNet` | 登录、商城、背包、排行榜、异步 PVP | `[HttpRoute]`、`IHttpAuthValidator`、`IdempotencyKey` 幂等防重、指数退避重试 |
| **状态同步 2.0** | `StellarNet.Lite.StateSync` / `ObjectSync` | 社交、派对、中轻度合作/竞技 | 脏位掩码、Smallest-Three 四元数压缩（省 56%）、2D 网格 AOI、预测回滚校正 |
| **帧同步 Lockstep** | `StellarNet.Lite.Lockstep` | RTS、MOBA、格斗、弹幕、极小体积录像 | 纯整数 `Fix64`/`FixVec3`、`DeterministicCollisionWorld`、可插拔 `ILockstepPhysicsWorld`（支持接 `bepuphysics1int`/定点 Box2D）、断线追帧、`StateHash` 诊断 |
| **服务端持久化** | `StellarNet.Lite.Server.Persistence` | 玩家档案、背包、公会、战绩 | `IRepository<T>` 乐观锁 CAS、`InMemory` / `MySQL` / `MongoDB`、`DirtyEntityFlusher` 异步批落盘 |

---

## 5. AI & MCP 工作流与控制台

打开 **`Control Center -> AI & MCP Settings`**，即可配置内置 MCP Server（默认仅监听 `http://127.0.0.1:8095/mcp`），支持只读保护、细粒度工具权限开关、调用审计日志，并可一键安装 `Skills~/SKILL.md` 到 **Antigravity / Claude Code / Cursor / Codex**：

```json
{
  "mcpServers": {
    "stellarnet": {
      "url": "http://127.0.0.1:8095/mcp",
      "transport": "streamable-http"
    }
  }
}
```

内置 **18 个 MCP Tools + Resources + Prompts**（`stellarnet_inspect_project`、`stellarnet_diagnose_setup`、`stellarnet_list_protocols`、`stellarnet_list_modules_components`、`stellarnet_list_net_prefabs`、`stellarnet_get_config`、`stellarnet_update_config`、`stellarnet_scaffold_protocol`、`stellarnet_scaffold_module`、`stellarnet_scaffold_room_component`、`stellarnet_scaffold_http_endpoint`、`stellarnet_scaffold_db_entity`、`stellarnet_run_codegen`、`stellarnet_setup_scene_launcher`、`stellarnet_multiplay_control`、`stellarnet_console_server_control`、`stellarnet_export_server`、`stellarnet_get_audit_log`），配合 `Skills~/`（`SKILL.md` + 4 份专项实战指南），支持 AI 全流程自主实现多人项目。

---

## 6. 本地运行 .NET 8 自动化测试套件

仓库自带纯 `.NET 8` xUnit 自动化测试（覆盖多端 `InMemorySwitch` 通信、真实 `HotfixV1 -> HotfixV2` 零断线热切 + ALC GC 卸载断言、配置热更回滚、乐观锁持久化、HTTP 鉴权幂等、StateSync 2.0 量化/AOI/校正、以及 **1000 帧帧同步双端与追帧 `StateHash` 100% 比特一致校验**）：

```bash
dotnet build Tests/HotfixFixtures/HotfixV1/HotfixV1.csproj
dotnet build Tests/HotfixFixtures/HotfixV2/HotfixV2.csproj
dotnet test Tests/StellarNet.Core.Tests/StellarNet.Core.Tests.csproj
```

---

## License

本项目采用 **MIT License**，详见 [LICENSE.text](LICENSE.text)。
