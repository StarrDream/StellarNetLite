# Changelog

All notable changes to **StellarNet Lite** are documented in this file.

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
