# Changelog

All notable changes to **StellarNet Lite** are documented in this file.

## [2.0.5] - 2026-12-28

### Fixed
- **Auto-Discover All Pure-C# Business Scripts Under `Assets/` on Server Export**:
  - Changed default `BusinessSourceDirs` from hardcoded sample subpaths to `"Assets"`, automatically discovering real project `Shared`/`Server` scripts anywhere under `Assets/` (such as `Assets/Game/Scripts/Server` and `Assets/Game/Scripts/Shared`) while safely filtering out `Client/`, `Editor/`, `Samples/`, `Plugins/`, and Unity-dependent scripts.
  - Fixed `GameGenerated/` target placement so Host and Hotfix exports keep business code and generated binders in the same target project.
  - Added automatic `PrunedServerAutoBootstrap.cs` (`[ModuleInitializer]`) generation for pruned plugin exports so custom business shards (`Generated_*_MessageMeta`, `Generated_*_RoomBinder`, `Generated_*_ModuleBinder`) compile and auto-register cleanly even when built-in `ObjectSync`/`Replay` plugins are disabled.
- **Clean EditorWindow Header Logging**: Routed all verbose/multi-line operation and build logs strictly to Unity Console (`Debug.Log` / `Debug.LogError`) while keeping the Control Center top strip limited to a concise single-line status indicator.

## [2.0.4] - 2026-12-28

### Refactored & Fixed
- **Plugin-Based Modular Server Architecture & Strict Physical Pruning**:
  - Added unified `ServerProfileConfig` (`server_profile.json`) as the Single Source of Truth for plugin selection, transport, ports, security, and ops settings; removed duplicate configuration toggles from the Server Build page.
  - Replaced preset shortcut buttons with pure plugin checkboxes (`Lockstep`, `StateSync`, `HttpWeakNet`, `Persistence`, `Room & Lobby`, `ObjectSync`, `Replay`, `Core ALC Hotfix`) plus automatic project C# code scanning (`AutoDetectUsedPluginsFromProject`).
  - Unchecked plugins are completely hidden from Config UI, Scaffold UI, Server Export source tree, `.csproj` NuGet references (including zero DB NuGet dependencies when `Persistence` is unchecked), and `.NET 8` startup banners/commands.
- **Hotfix Publisher & Console `hotfix` Command**:
  - Upgraded `ServerExporter.BuildHotfixDll` to generate timestamped versioned DLL snapshots alongside `StellarNet.ServerHotfix.dll`, auto-sync into `Publish/*/Hotfix/`, and provide one-click copyable console commands.
  - Upgraded `.NET 8` `ServerHost` console with `hotfix` (auto-loads newest DLL in `Hotfix/`), `hotfix list`, and `hotfix <dllPath>`.
- **Modern Monochrome Control Center & UI Toolkit Fixes**:
  - Redesigned `StellarNetControlCenterWindow` and `StellarNetMcpPageView` into a restrained Unity-native monochrome dark aesthetic with 5 focused pages.
  - Fixed ScrollView mouse-wheel scrolling (`minHeight = 0`, `overflow = Hidden`, `contentContainer` padding, `mouseWheelScrollSize = 48`) and eliminated blurry CJK text via crisp integer font sizes (`>= 12px`) and high-contrast typography.

## [2.0.3] - 2026-12-28

### Fixed & Improved
- **Complete Standalone .NET 8 Server Export & Real Business Code Bundling**:
  - Fixed `ServerExporter` to also export `Extensions/` (`HttpWeakNet`, `StateSync`, `Lockstep`) and rewrite relative `.csproj` paths so exported servers build and Docker-publish cleanly in any standalone folder.
  - Added project business pure-C# source bundling (`BusinessSourceDirs` -> `ServerHost/GameBusiness` or `ServerHotfix/GameBusiness`, automatically filtering out Unity client/editor scripts) and one-click `BuildHotfixDll` right inside Control Center Tab 5.
  - Added `portable` / `win-x64` / `linux-x64` publish targets with both `StartServer.bat` and `start-server.sh` launch scripts, and aligned both root and `Deploy/` multi-stage `.NET 8 Alpine` Dockerfiles.
- **Dual-Mode CodeGen (`STELLARNET_SERVER_ONLY` + `[ModuleInitializer]`)**:
  - Updated `LiteProtocolScanner` to guard client-only binder code with `#if !STELLARNET_SERVER_ONLY` and emit `[ModuleInitializer]` hooks in `AutoRegistry` (`StellarNetServerContext.DefaultRegisterServerAction/DefaultBindComponentAction`), enabling Unity-generated `Assets/StellarNetLiteGenerated/` server registries to compile and auto-register directly inside pure `.NET 8` servers with zero boilerplate.
- **Read-Only UPM PackageCache Compatibility**:
  - Fixed `StellarNetSampleBuilder.LaunchPureCSharpConsoleServer` to use `ServerExporter.ResolvePackageRootPath()` instead of hardcoded `Packages/...`.
  - Fixed database config persistence (`Control Center` Tab 2 and MCP `stellarnet_get_config`/`stellarnet_update_config`) to save into project-writable `Assets/StreamingAssets/NetConfig/database_config.json` instead of read-only `Library/PackageCache/...`.

## [2.0.2] - 2026-12-28

### Added
- **Auto Version Check & Direct In-Unity GitHub Self-Update**: Added `StellarNetVersionUpdater` with a UnitySkills-inspired global update banner in `StellarNetControlCenterWindow`. Automatically checks GitHub tags / `v2` branch on window open (with 6-hour caching + manual「检查更新」button) and supports one-click direct updating from GitHub via Unity Package Manager (`Client.Add`) or fast-forward `git pull` for local cloned repos.

## [2.0.1] - 2026-12-28

### Added & Improved
- **MCP Smart Port Pool (`9900–9909`) & Manual Override**: `StellarNetMcpServer` now automatically scans ports `9900` through `9909` by default (automatically falling back to `9901` if `9900` is occupied for multi-Editor setups) while also supporting direct manual port entry and one-click switching right in the MCP Studio Topbar and Permissions tab.
- **UnitySkills-Style MCP & AI Skills Studio**: Redesigned the Control Center MCP tab with a persistent live status topbar, 25-item searchable Tools/Resources/Prompts catalog with in-editor live test runner, live AI client skill install detection (Antigravity / Claude Code / Cursor / Codex), 3-tier security presets, and 4-KPI analytics + audit log table.
- **Commercial Production Hardening**: Added AES-256-CBC + HMAC-SHA256 authenticated anti-replay `PacketCipher`, fixed-size 25B/24B `BinarySyncCodec`, `ConnectionRateLimiter`, `MovementAntiCheatValidator`, `LockstepSnapshotRingBuffer` + `WeakNetworkSimulator`, `WriteBehindEntityStore<T>` with striped locks & CAS retry, daily `RollingFileLogSink`, Prometheus `/metrics` + `/healthz` + `/readyz`, graceful SIGINT/SIGTERM shutdown, Docker/systemd deployment templates, and `--benchmark` soak test CLI.
- **On-Demand Pure C# Console Server & Demo Polish**: Added `--services statesync|lockstep|http|core` selective startup and one-click `dotnet publish`, stage-clear Lockstep loop with ambient-only Bots, interactive Replay scrubber/speed bar, and 30Hz velocity dead-reckoning StateSync.

## [2.0.0] - 2026-12-28

### Added
- **UPM Distribution & Layered Assemblies**: Migrated repository to `Packages/com.starrdream.stellarnet` with `package.json`, 7 layered `.asmdef` assemblies, zero-TMP `Samples~` (`StellarNet2Showcase` / `HttpWeakNetDemo` / `LockstepDemo` / `SocialDemo`, all using built-in `UnityEngine.UI.Text` with one-click CN/EN language toggle and runnable `.unity` scenes), `ServerTemplate~`, and `Skills~`.
- **Reverse Registration Hub**: Added `GeneratedRegistryHub` and upgraded `GeneratedRuntimeAccess`, `LiteProtocolScanner`, and `NetPrefabScanner` with `[RuntimeInitializeOnLoadMethod]` and `[ModuleInitializer]` hooks so read-only UPM packages work seamlessly with `Assets/StellarNetLiteGenerated`.
- **Pure C# Core (`noEngineReferences: true`)**: Decoupled `StellarNet.Shared` and `StellarNet.Server` completely from `UnityEngine` via `StellarNetEnvironment`, `INetLogSink`, `MainThreadDispatcher`, and `NetVector3`/`NetQuaternion`. Dual-compiled `KcpTransportProvider`, `TcpTransportProvider`, and `UdpTransportProvider` for both Unity and `.NET 8`.
- **In-Process Multi-Instance & Multi-Play**: Added `InMemoryNetworkSwitch`, `StellarNetServerContext`, `StellarNetClientContext`, `ClientEventBus`, `NetClient.UseScope`, and `EditorMultiPlayRunner` (`1 Server + N Clients` with simulated latency, jitter, and packet loss).
- **Standalone .NET 8 Headless Server & ALC Hotfix**: Added `ServerTemplate~/ServerHost` (`HotfixAssemblyLoadContext`, `HotfixManager`, `AdminHttpServer`, `Dockerfile`), `IServerHotfixEntry`/`HotfixScope`, `HotReloadableConfigStore<T>`, and Unity `ServerExporter` with live Hotfix DLL push.
- **Server Persistence Layer**: Added `IRepository<T>` with CAS optimistic locking, `InMemoryDatabaseProvider`, `MemoryCacheProvider`, `DirtyEntityFlusher<T>`, plus `.NET 8` server-only `MySqlDatabaseProvider` (`MySqlConnector`) and `MongoDbDatabaseProvider` (`MongoDB.Driver`).
- **Three Sync Modes**:
  - `Extensions/HttpWeakNet`: `[HttpRoute]`, `HttpWeakNetRouter`, `HttpWeakNetListenerHost`, `StellarNetHttpClient` (auth, idempotency, retries).
  - `Extensions/StateSync`: `StateQuantizer` (Smallest-Three quaternion + dirty mask), `SpatialGridAoi`, `PredictionReconciliationBuffer`.
  - `Extensions/Lockstep`: Deterministic Q32.32 `Fix64`/`FixVec3`/`DeterministicRandom`, `ILockstepPhysicsWorld`, `DeterministicCollisionWorld`, `LockstepFrameServer`, `LockstepSimulationRunner` (catch-up + `StateHash` desync detection).
- **UI Toolkit Control Center & Native MCP Server**: Added 7-tab `StellarNetControlCenterWindow`, `StellarNetMcpServer` (`http://127.0.0.1:8095/mcp` JSON-RPC 2.0 + REST), `StellarNetMcpSettings` (ReadOnly mode, granular permissions, audit logs), and `Skills~/SKILL.md`.
- **Automated .NET 8 Test Suite & CI**: Added xUnit integration tests covering multi-client messaging, collectible ALC hot-swap + GC unload proof, config hot-reload rollback, persistence CAS/flusher, HTTP auth/idempotency, StateSync 2.0, and 1,000-frame bit-exact Lockstep determinism.

## [1.x]
- Initial Unity Assets-based release with KCP/TCP/UDP transports, DefaultGameFlow, ObjectSync, Replay, NetworkMonitoring, and SocialDemo.
