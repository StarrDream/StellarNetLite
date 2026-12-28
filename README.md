<div align="center">

# StellarNet Lite 2.0

**Unity 统一双端开发 · 纯 .NET 8 无头服务端与零断线 ALC 热更 · 多同步模式 · 原生 AI MCP 工作流**

[![Unity](https://img.shields.io/badge/Unity-2022.3%20LTS%20~%20Unity%206+-000000?logo=unity&logoColor=white)](https://unity.com/)
[![.NET](https://img.shields.io/badge/.NET-8.0%20Headless%20Server-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![UPM](https://img.shields.io/badge/UPM-Git%20URL%20Ready-2ea44f)](https://docs.unity3d.com/Manual/upm-ui-giturl.html)
[![MCP](https://img.shields.io/badge/AI-MCP%20Streamable%20HTTP-blue)](#5-ai--mcp-工作流与控制台)
[![License](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE.text)

**简体中文** | [English](README_EN.md) | [架构说明](Packages/com.starrdream.stellarnet/Docs/Architecture.md) | [更新日志](CHANGELOG.md) | [文档中心](Docs/)

</div>

---

## 为什么是 StellarNet Lite 2.0？

**StellarNet Lite 2.0** 是一套面向 Unity（2022.3 LTS 至 Unity 6+）的工程级 C# 联机网络框架。相比 v1.x，2.0 完成了从“单工程源码目录”到**现代化 UPM 插件 + 独立 .NET 8 可热更服务端生态**的全面演进：

- **Unity 统一开发 + 按需构建独立 .NET 8 服务端**：在 Unity 内一套 C# 代码同时写客户端与服务端；`Shared` / `Server` 严格开启 `noEngineReferences: true` 零引擎依赖，支持 `--services statesync|lockstep|http|core` 按需启动与一键 `dotnet publish` 构建独立 `.exe` 及 Docker/systemd 生产部署。
- **零断线服务端热更新（代码 + 配置）**：基于 `.NET 8` 可卸载 `AssemblyLoadContext(isCollectible: true)` + `HotfixScope` 托管机制，实现业务 `Hotfix.dll` 在线原子切换、玩家不断线、旧 ALC 被 GC 彻底回收；配置支持 `FileSystemWatcher` 原子快照热更与非法自动回滚。
- **三大同步模式开箱即用**：**HTTP 弱联网**（鉴权/幂等防重/重试）、**状态同步 2.0**（30Hz AOI 空间网格 + Smallest-Three 28B 量化 + 速度航位外推低延迟校正）、**帧同步 Lockstep**（纯整型 Q32.32 `Fix64` + 确定性碰撞 + 可插拔 `ILockstepPhysicsWorld` + **长对局快照截断重连** + **进度条拖动/倍速回放** + `StateHash` 诊断）。
- **商业化生产级加固**：内置 **AES-256-CBC + HMAC-SHA256 认证防重放加密**、25B/24B 零 JSON 二进制编解码、**令牌桶限流 & 移动反作弊**、**分段锁 + CAS 自动重试 Write-Behind 落库**、**滚动文件日志 + Prometheus `/metrics` & `/healthz`/`/readyz` + 优雅停服**，以及一键 `--benchmark` 压测基线（详见 [ProductionHardeningGuide.md](Packages/com.starrdream.stellarnet/Docs/ProductionHardeningGuide.md)）。
- **原生 AI MCP 工作台 + 现代 UI Toolkit 控制台**：Unity 菜单栏单入口 `StellarNetLite -> Control Center`，内置参考 UnitySkills 设计的 MCP 工作台（默认自动端口池 `9900–9909` 顺延防冲突，同时支持手动自定义端口；18 Tools + 4 Resources + 3 Prompts、编辑器内一键试跑、3 档安全策略、实时审计统计与 Antigravity / Claude Code / Cursor / Codex 一键安装 Skills）。

---

## 1. 核心架构总览

```mermaid
flowchart LR
    subgraph Unity["Unity 工程 (2022.3 LTS ~ 6+)"]
        Control["UI Toolkit 控制台 & MCP (:9900-9909)"]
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

> 锁定正式发行版本时可将 `#v2` 替换为具体 Tag（如 `#v2.1.1`）。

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
- `StateSyncDemo`（状态同步 3D 社交广场）：`Scenes/StateSyncDemo.unity` — 连接纯 C# 控制台服务端 (`:7785` + HTTP `:18080`) / Unity Host / 单机立即体验；30Hz 速度外推低延迟同步，玩家纯手动 WASD 控制 + `[1]` 摆手 + `[2]` 交谈（原生 `HumanF_Model` + `Idle / Walk / Wave / Talk` 动画），支持动态增删全端权威同步的环境漫步 Bot，并内置弱联网领奖（`/api/demo/mail/claim`）与多端共享排行榜抽屉。
- `LockstepDemo`（帧同步 3D 定点数闯关竞技场）：`Scenes/LockstepDemo.unity` — 连接纯 C# 控制台服务端 (`:7780`) / Unity Host / 单机闭环；大厅准备 -> 无限时长闯关收集目标金币（第 1 关 5 枚、第 2 关 8 枚……玩家纯手动控制，Bot 仅作确定性环境漫步不抢道具）-> 结算 & 挑战下一关 -> **支持进度条任意拖动跳转、快进/倒退、暂停与 0.5x~4x 倍速的确定性录像回放**。

> 📘 进阶文档：[服务端与数据库接入指南](Docs/ServerAndDatabaseGuide.md) · [商业化上线加固与压测指南](Packages/com.starrdream.stellarnet/Docs/ProductionHardeningGuide.md) · `ServerTemplate~/ServerHost/Deploy/`（Dockerfile / docker-compose / systemd）。

---

## 3. 快速上手（30 秒体验 2.0）

1. 打开菜单 **`StellarNetLite -> Control Center`**。
2. 在 **总览 Dashboard** 页点击 **重新生成协议 / 组件 / 预制体常量**（自动生成到 `Assets/StellarNetLiteGenerated/` 并通过 `[RuntimeInitializeOnLoadMethod]` 反向注入只读 UPM 包）。
3. 切到 **多端联调 & 监控** 页，点击 **启动同进程多端联调**，即可在当前 Editor 内同时运行 `1 Server + N Clients` 并实时拖动延迟/抖动/丢包滑条验证。
4. 切到 **纯 C# 服务端与热更** 页，勾选所需服务模块（`StateSync` / `Lockstep` / `HTTP+DB` / `Core`），点击 **按所选模块启动控制台** 或 **构建独立 .exe**，也可直接命令行运行或压测：
   ```bash
   # 按需仅启动帧同步 + 状态同步
   dotnet run --project ServerHost/StellarNet.ServerHost.csproj -- --services lockstep,statesync --transport kcp
   # 一键运行内置生产压测基线
   dotnet run --project ServerHost/StellarNet.ServerHost.csproj -- --benchmark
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
