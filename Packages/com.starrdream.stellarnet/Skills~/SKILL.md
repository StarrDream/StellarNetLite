---
name: stellarnet-v2
description: Guide and MCP tool workflow for developing multiplayer games with StellarNet Lite 2.0 (Unity 2022.3 LTS - Unity 6+ unified client/server development, .NET 8 headless server with ALC hotfix, HTTP weak-net, StateSync 2.0, Lockstep, and MySQL/MongoDB persistence).
---

# StellarNet Lite 2.0 Development Skill

When working in a Unity project that uses **StellarNet Lite 2.0** (`com.starrdream.stellarnet`), follow these architecture rules and prefer calling the built-in **StellarNet MCP Server** (`http://127.0.0.1:8095/mcp`) for inspection, scaffolding, codegen, multi-play testing, and server export.

## Core Architecture Rules

1. **Pure C# Server & Shared Boundary (`noEngineReferences: true`)**
   - Code inside `Shared` and `Server` MUST NOT reference `UnityEngine`.
   - Use `NetVector3` / `NetQuaternion` for state sync math, `Fix64` / `FixVec3` for Lockstep math, `NetLogger` for logging, and `StellarNetEnvironment` for paths.
2. **Static Code Generation (Zero Runtime Reflection on Hot Paths)**
   - After adding/modifying `[NetMsg]`, `[ServerModule]`, `[ClientModule]`, `[RoomComponent]`, or `[NetHandler]`, ALWAYS run `stellarnet_run_codegen` (or menu `StellarNetLite/强制重新生成协议与组件常量表`).
   - Generated files live in the user project's `Assets/StellarNetLiteGenerated/` and self-register into the read-only UPM package via `GeneratedRegistryHub` / `GeneratedRuntimeAccess`.
3. **Hotfix Separation (Model vs Logic)**
   - In exported `.NET 8` standalone servers, persistent state (`Model`) lives in the host domain while handlers & business logic live in collectible `Hotfix.dll` implementing `IServerHotfixEntry`.
   - Always register any timers/callbacks created during hotfix into `HotfixScope` so the previous `AssemblyLoadContext` can be cleanly garbage-collected on swap.
4. **Choose the Right Sync Mode**
   - **HTTP Weak-Net** (`StellarNet.Lite.HttpWeakNet`): Login, shop, inventory, mail, leaderboards. Always attach `IdempotencyKey` for write operations.
   - **StateSync 2.0** (`StellarNet.Lite.StateSync`): Social/party/action games. Use `QuantizedEntityDelta`, `SpatialGridAoi`, and `PredictionReconciliationBuffer`.
   - **Lockstep** (`StellarNet.Lite.Lockstep`): Deterministic RTS/MOBA/fighting. NEVER use `float`, `double`, `System.Random`, or `Dictionary` iteration inside `ILockstepSimulation.StepFrame` — use `Fix64`, `FixVec3`, `DeterministicRandom`, and sorted entity lists.
5. **Server-Only Persistence**
   - Use `IRepository<TEntity>` + `DirtyEntityFlusher<TEntity>` for server persistence (`InMemory` in Editor, `MySQL`/`MongoDB` in exported `.NET 8` ServerHost). Never add DB driver DLLs to Unity client assemblies.

## Recommended MCP Tool Workflow

1. Inspect workspace state: `stellarnet_inspect_project`
2. Query existing protocols & modules before writing new code: `stellarnet_list_protocols`, `stellarnet_list_modules_components`
3. Scaffold new protocols cleanly: `stellarnet_scaffold_protocol`
4. Regenerate static bindings: `stellarnet_run_codegen`
5. Validate multi-client behavior in Editor without launching extra processes: `stellarnet_multiplay_control`
6. Export standalone `.NET 8` headless server: `stellarnet_export_server`
