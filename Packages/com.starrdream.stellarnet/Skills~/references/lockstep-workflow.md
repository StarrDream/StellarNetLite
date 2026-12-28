# Fix64 Lockstep Implementation Guide (StellarNet Lite 2.0)

## When to Use Lockstep
Best for RTS, MOBA, fighting games, bullet-hell, competitive arenas, and ultra-compact deterministic replays.

## Strict Determinism Rules
1. **Math**: Use `Fix64` (Q32.32 integer fixed-point) and `FixVec3`. Never touch `float` or `Mathf` inside `ILockstepSimulation.StepFrame`.
2. **Randomness**: Always use `DeterministicRandom(seed)` initialized from the server's `RandomSeed`.
3. **Physics**: Use built-in `DeterministicCollisionWorld` (or plug in `bepuphysics1int` / fixed-point Box2D via `ILockstepPhysicsWorld`). Bodies are strictly sorted by `EntityId`.
4. **Deterministic Bots**: Generate bot inputs (`LockstepPlayerInput`) deterministically from `DeterministicRandom` or authoritative server frame sealing so every client simulates identical bot paths and produces the exact same `ComputeStateHash()`.
5. **Late-Join Catch-Up & Replay**:
   - Server stores sealed `LockstepFrameData` history.
   - Late-joining clients receive `HistoryFrames` and execute `runner.PumpAvailableFrames(maxFramesOverride: count)` to reach the exact current frame.
   - Replays simply instantiate a fresh `ILockstepSimulation(matchSeed)` and pump recorded frames locally with zero network traffic.
6. **Desync Detection**:
   - Clients report `runner.LastStateHash` every N frames via `server.ReportClientStateHash(frameId, playerId, hash, out report)`.
   - Subscribe to `server.OnDesyncDetected` to flag cheaters or non-deterministic bugs immediately.

## MCP Quick Start
1. `stellarnet_scaffold_room_component(featureName="CoinArena", syncMode="Lockstep")`
2. `stellarnet_run_codegen()`
3. `stellarnet_console_server_control(action="launch")`
