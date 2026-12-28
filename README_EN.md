<div align="center">

# StellarNet Lite 2.0

**Unified Unity Client/Server Development · Standalone .NET 8 Headless Server with Collectible ALC Hotfix · HTTP / StateSync 2.0 / Lockstep · Native AI MCP**

[![Unity](https://img.shields.io/badge/Unity-2022.3%20LTS%20~%20Unity%206+-000000?logo=unity&logoColor=white)](https://unity.com/)
[![.NET](https://img.shields.io/badge/.NET-8.0%20Headless%20Server-512BD4?logo=dotnet&logoColor=white)](https://dotnet.microsoft.com/)
[![UPM](https://img.shields.io/badge/UPM-Git%20URL%20Ready-2ea44f)](https://docs.unity3d.com/Manual/upm-ui-giturl.html)
[![License](https://img.shields.io/badge/License-MIT-yellow.svg)](LICENSE.text)

[简体中文](README.md) | **English** | [Changelog](CHANGELOG.md)

</div>

---

## Highlights in 2.0

- **UPM Package First**: Layered `.asmdef` architecture (`StellarNet.Shared`, `StellarNet.Server`, `StellarNet.Client`, `StellarNet.Transports`, `StellarNet.UnityBridge`, `StellarNet.Extensions`, `StellarNet.Editor`) with compiler-enforced `noEngineReferences: true` on `Shared` & `Server` and reverse-registration (`GeneratedRegistryHub`) for read-only UPM packages.
- **Unified Dev + Standalone .NET 8 Server + Zero-Disconnect ALC Hotfix**:
  - Develop client & server together in Unity 2022.3 LTS – Unity 6+.
  - Test `1 Server + N Clients` in-process inside Unity Editor via `InMemoryNetworkSwitch` with live latency/jitter/packet-loss simulation.
  - Export a standalone `.NET 8` headless server (`ServerHost` + `ServerHotfix` + `Dockerfile`) with collectible `AssemblyLoadContext` hot-swapping (verified GC unload, zero disconnect) and atomic `HotReloadableConfigStore<T>` config reload.
- **Three Sync Modes Out of the Box**:
  - **HTTP Weak-Net**: `[HttpRoute]`, token auth, `Idempotency-Key` deduplication, exponential backoff retry, `UnityWebRequest` / `HttpClient` / `InMemory` transports.
  - **StateSync 2.0**: Dirty-mask delta encoding, Smallest-Three quaternion compression (56% smaller), 2D spatial grid AOI (`SpatialGridAoi`), client prediction & reconciliation buffer.
  - **Lockstep**: Deterministic Q32.32 `Fix64` / `FixVec3` / `DeterministicRandom`, pluggable `ILockstepPhysicsWorld` (built-in `DeterministicCollisionWorld`, ready for `bepuphysics1int` / fixed-point Box2D), catch-up frame replay, and real-time `StateHash` desync detection.
- **Server-Only Persistence**: `IRepository<T>` with optimistic-lock CAS, `InMemory` (with optional JSON disk snapshots), `MySQL` (`MySqlConnector`), `MongoDB` (`MongoDB.Driver`), `MemoryCacheProvider`, and write-behind `DirtyEntityFlusher<T>`. Zero DB DLLs ever enter Unity client builds.
- **UI Toolkit Control Center & Built-in MCP Server**: 7-tab modern Editor dashboard + Streamable HTTP MCP server (`http://127.0.0.1:8095/mcp`) with ReadOnly mode, granular tool permissions, audit logs, and one-click AI Skill installation (`Skills~/SKILL.md`).

## Installation via Unity Package Manager (Git URL)

Add in **Window -> Package Manager -> `+` -> Add package from git URL**:

```text
https://github.com/StarrDream/StellarNetLite.git?path=/Packages/com.starrdream.stellarnet#v2
```

Then open **`StellarNetLite -> Control Center 控制台 (2.0)`** or **`StellarNetLite -> Launch Pure C# Console Server (.NET 8)`** inside Unity, or import any of the **4 Zero-TMP Closed-Loop Multi-Client Samples** (with one-click **CN / EN** toggle & one-click Windows `.exe` builder):
- `SocialDemo` (`Client/Scenes/SocialDemoBoot.unity`): Full StateSync loop (`Host/Client/Server` -> Login -> Lobby -> 3D Social Room -> Settlement -> Replay).
- `LockstepDemo` (`Scenes/LockstepDemo.unity`): Full Fix64 Lockstep loop (Connect Pure C# Console Server `:7780` / Host / Solo -> Room Ready -> 20s Coin Rush + Catch-Up + `StateHash` -> Settlement -> Deterministic Replay).
- `HybridSyncDemo` (`Scenes/HybridSyncDemo.unity`): Full 3-in-1 Hybrid Sync loop (HTTP Login `:18080` -> StateSync 2.0 AOI/28B World Plaza `:7785` -> Portal into Fix64 Lockstep Dungeon -> HTTP Settlement to DB -> Return to Plaza).
- `HttpWeakNetDemo` (`Scenes/HttpWeakNetDemo.unity`): Full HTTP Weak-Net loop (Connect Pure C# Console Server `:18080`, custom API tutorial `/api/demo/mail/claim`, 401 guard, idempotency, CAS lock, `DirtyEntityFlusher`, 3D skin swap & shared leaderboard).

See [Docs/ServerAndDatabaseGuide.md](Docs/ServerAndDatabaseGuide.md) and `ServerTemplate~/ServerHost/Samples/` for full Pure C# Console Server, MySQL/MongoDB/InMemory DB connection samples, and custom HTTP endpoint walkthroughs.

## Running the .NET 8 Verification Suite

```bash
dotnet build Packages/com.starrdream.stellarnet/ServerTemplate~/ServerHost/StellarNet.ServerHost.csproj
dotnet build Tests/HotfixFixtures/HotfixV1/HotfixV1.csproj
dotnet build Tests/HotfixFixtures/HotfixV2/HotfixV2.csproj
dotnet test Tests/StellarNet.Core.Tests/StellarNet.Core.Tests.csproj
```

## License

MIT License — see [LICENSE.text](LICENSE.text).
