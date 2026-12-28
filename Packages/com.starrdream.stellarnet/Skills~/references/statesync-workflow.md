# StateSync 2.0 Implementation Guide (StellarNet Lite 2.0)

## When to Use StateSync 2.0
Best for social worlds, co-op PvE, party games, survival/MMO plazas, and action games where smooth visual responsiveness and late-join state snapshots matter more than bit-exact determinism.

## Core Building Blocks
1. **AOI Interest Management (`StellarNet.Lite.StateSync.Server.SpatialGridAoi`)**:
   - Call `aoi.UpdateEntity(netId, new NetVector3(x, y, z))` on move.
   - Call `aoi.QueryRadius(viewerPos, viewRadius, scratchList)` before broadcasting snapshots so players only receive nearby entities.
2. **Compact Bandwidth Quantization (`StellarNet.Lite.StateSync.Shared.StateQuantizer` & `QuantizedEntityDelta`)**:
   - Encodes Position (1mm integer precision) + Rotation (Smallest-Three 7-byte quaternion — 56% smaller than raw `Quaternion`) + `StateDirtyMask` in ~28 bytes per entity.
3. **Client Prediction & Reconciliation (`StellarNet.Lite.StateSync.Client.PredictionReconciliationBuffer<TInput, TState>`)**:
   - Record predicted inputs with sequence numbers; when authoritative server state arrives, reconcile smoothly if error exceeds threshold.
4. **3D Humanoid Animation Rules**:
   - Always set `animator.applyRootMotion = false` on networked characters so root motion never fights network position sync.
   - Drive discrete states (`Idle`, `Walk`, `Wave`, `Talk/Dance`) cleanly: movement immediately interrupts emotes into `Walk`; emotes return to `Idle` when finished.
5. **Server-Driven Bots**:
   - Keep bot AI wandering/greeting state authoritative on the server (or Host) and broadcast bots through the exact same `QuantizedEntityDelta` snapshot channel as human players.

## MCP Quick Start
1. `stellarnet_scaffold_room_component(featureName="WorldPlaza", syncMode="StateSync")`
2. `stellarnet_run_codegen()`
3. `stellarnet_multiplay_control(action="start", clientCount=2)`
