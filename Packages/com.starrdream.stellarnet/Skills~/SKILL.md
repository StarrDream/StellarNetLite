---
name: stellarnet-v2
description: Complete engineering guide and MCP autonomous workflow for building Unity multiplayer games with StellarNet Lite 2.0 (StateSync 2.0, Fix64 Lockstep, HTTP Weak-Net, MySQL/MongoDB/InMemory DB, Standalone .NET 8 Server with ALC Hotfix, and Editor Multi-Play).
---

# StellarNet Lite 2.0 — AI Autonomous Multiplayer Development Skill

You are operating a Unity project powered by **StellarNet Lite 2.0** with a live built-in MCP Server (`http://127.0.0.1:8095/mcp`).
Use the MCP tools below to **inspect, scaffold, configure, generate code, test in-process Multi-Play, operate the Pure C# .NET 8 Console Server, hotfix, and build** autonomously.

---

## 1. Golden Workflow for Building Any Multiplayer Feature

1. **Inspect & Diagnose First**:
   - Call `stellarnet_inspect_project` and `stellarnet_diagnose_setup`.
   - Call `stellarnet_list_protocols` and `stellarnet_list_modules_components` to avoid MsgId or name collisions.
2. **Choose Sync Architecture & Scaffold**:
   - **StateSync 2.0 (Social / Party / Action / MMO)**: Call `stellarnet_scaffold_room_component(featureName, syncMode="StateSync")`. Read `references/statesync-workflow.md`.
   - **Fix64 Lockstep (RTS / MOBA / Fighting / Deterministic Arena)**: Call `stellarnet_scaffold_room_component(featureName, syncMode="Lockstep")`. Read `references/lockstep-workflow.md`.
   - **Global System (Lobby / Chat / Friend / Mail)**: Call `stellarnet_scaffold_module(moduleName)`.
   - **HTTP Weak-Net + Database (Login / Shop / Inventory / Leaderboard)**: Call `stellarnet_scaffold_db_entity(entityName)` and `stellarnet_scaffold_http_endpoint(endpointName, route)`. Read `references/http-and-database-workflow.md`.
   - **Custom Individual Protocol**: Call `stellarnet_scaffold_protocol(protocolName, scope, direction, msgId, fields)`.
3. **Mandatory Static Codegen**:
   - After adding/editing any `[NetMsg]`, `[ServerModule]`, `[ClientModule]`, `[RoomComponent]`, or `NetPrefabs`, ALWAYS call `stellarnet_run_codegen` (writes to `Assets/StellarNetLiteGenerated/` and reverse-registers via `GeneratedRegistryHub`).
4. **Configure & Assemble Scene**:
   - Call `stellarnet_update_config` to set IP/Port/TickRate or switch DB (`InMemory` / `MySql` / `MongoDb`).
   - Call `stellarnet_setup_scene_launcher` to add `StellarNetAppManager` + `KcpTransportProvider` / `TcpTransportProvider`.
5. **Test & Verify**:
   - Call `stellarnet_multiplay_control(action="start", clientCount=2)` and `set_network(latencyMs=80, jitterMs=20, packetLossPercent=2)` for zero-port in-process testing.
   - Call `stellarnet_console_server_control(action="launch")` or `stellarnet_export_server` for Pure C# `.NET 8` headless server testing & zero-disconnect ALC hotfix (`references/server-hotfix-deploy.md`).

---

## 2. Full MCP Tool Reference (18 Tools)

| Category | Tool Name | Purpose |
| :--- | :--- | :--- |
| **Inspect** | `stellarnet_inspect_project` | Active scene, Unity version, config, diagnostics, Multi-Play state |
| | `stellarnet_diagnose_setup` | Check codegen, config, and `.NET 8` server template health |
| | `stellarnet_list_protocols` | List all `[NetMsg]` & `[HttpRoute]` protocols |
| | `stellarnet_list_modules_components` | List all Server/Client modules & Room components |
| | `stellarnet_list_net_prefabs` | List all registered `NetPrefabs` |
| **Config** | `stellarnet_get_config` | Read `netconfig.json` & `database_config.json` |
| | `stellarnet_update_config` | Update IP/Port/TickRate/MaxConnections & DB Provider/ConnStr |
| **Scaffold** | `stellarnet_scaffold_protocol` | Generate zero-reflection `ILiteNetSerializable` `[NetMsg]` |
| | `stellarnet_scaffold_module` | Generate Global Protocols + `ServerModule` + `ClientModule` |
| | `stellarnet_scaffold_room_component` | Generate StateSync or Lockstep Room Protocols + Server/Client components |
| | `stellarnet_scaffold_http_endpoint` | Generate `[HttpRoute]` Req/Resp + Router registration + Client call |
| | `stellarnet_scaffold_db_entity` | Generate `IEntityDocument` + CAS/DirtyFlusher repository service |
| **Build/Gen** | `stellarnet_run_codegen` | Regenerate static protocol/component/prefab registries |
| | `stellarnet_setup_scene_launcher` | Add `StellarNetAppManager` + KCP/TCP or open sample scene |
| **Runtime** | `stellarnet_multiplay_control` | Start/stop/add clients/inject weak-net latency & loss in Editor |
| | `stellarnet_console_server_control` | Launch Pure C# Console Server, query `:18090`, reload config, push Hotfix DLL |
| | `stellarnet_export_server` | Export standalone `.NET 8` server OR build multi-client sample `.exe` |
| | `stellarnet_get_audit_log` | View MCP execution audit history |

---

## 3. Hard Architecture Rules (Never Violate)
1. **Pure C# Server Isolation**: Never reference `UnityEngine` inside `StellarNet.Shared` or `StellarNet.Server` code. Use `NetVector3`, `NetQuaternion`, `NetLogger`, and `StellarNetEnvironment`.
2. **Zero TMP in UI Samples**: Prefer Unity built-in `UnityEngine.UI.Text` / `InputField` with dynamic OS CJK font fallback so projects run without TMP Essential Resources.
3. **Lockstep Determinism**: Never use `float`, `double`, `UnityEngine.Random`, or `Dictionary` iteration order inside `ILockstepSimulation.StepFrame`. Always use `Fix64`, `FixVec3`, `DeterministicRandom`, and `DeterministicCollisionWorld`.
4. **Hotfix Unload Hygiene**: Any timer, event subscription, or handler registered inside `IServerHotfixEntry.RegisterServer` MUST be registered into `HotfixScope.OnDispose(...)` so old `AssemblyLoadContext` instances GC-collect cleanly.

---

## 4. Deep-Dive Reference Guides
- `references/statesync-workflow.md` — StateSync 2.0 (`SpatialGridAoi`, `StateQuantizer`, `PredictionReconciliationBuffer`, 3D humanoid animations & bots)
- `references/lockstep-workflow.md` — Lockstep (`Fix64`, `DeterministicCollisionWorld`, catch-up, `StateHash` desync detection & deterministic bots)
- `references/http-and-database-workflow.md` — HTTP Weak-Net custom endpoints, Bearer auth, idempotency, MySQL/MongoDB/InMemory CAS & `DirtyEntityFlusher`
- `references/server-hotfix-deploy.md` — Pure C# `.NET 8` console server, Docker deployment, zero-disconnect ALC hotfix & atomic config hot-reload
