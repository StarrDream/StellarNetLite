# StellarNet Lite 2.0 — 商业化上线加固指南

本文档汇总 StellarNet Lite 2.0 针对中小型商业项目的 5 项生产级加固能力、运维接口、压测基线与第三方物理引擎接入方式。

---

## 1. 安全、防外挂与高频二进制协议

| 模块 | 路径 | 能力说明 |
|---|---|---|
| 认证加密器 `PacketCipher` | `Runtime/Shared/Security/PacketSecurityGuard.cs` | **AES-256-CBC + HMAC-SHA256 (Encrypt-then-MAC) + 64位单调防重放滑动窗口**，严格兼容 Unity 2022.3 LTS (IL2CPP) 与 .NET 8 |
| 零 JSON 二进制编解码 `BinarySyncCodec` | `Runtime/Shared/Security/PacketSecurityGuard.cs` | 状态同步移动包定长 **25 字节**，帧同步输入包定长 **24 字节**，比等效 JSON 节省约 78% 带宽 |
| 连接令牌桶限流 `ConnectionRateLimiter` | `Runtime/Server/Security/ServerSecurityMiddleware.cs` | 限制单连接 PPS / 突发容量 / 单包最大字节数，累计违规自动 `Kick`（已接入 `HybridSyncConsoleServer` 与 `LockstepArenaConsoleServer`） |
| 移动反作弊校验 `MovementAntiCheatValidator` | `Runtime/Server/Security/ServerSecurityMiddleware.cs` | 拦截 NaN/越界注入、加速挂软拉回、瞬移挂强制回滚与累计踢出（已接入状态同步主服） |

---

## 2. 弱网断线重连与长对局快照截断

- **`ILockstepSnapshotable` & `LockstepSnapshotRingBuffer`**（`Extensions/Lockstep/Shared/Snapshot/LockstepSnapshotStore.cs`）：
  - 每隔 N 帧（默认 200 帧 = 10 秒）自动保存一份权威逻辑快照，并截断早于保留窗口的历史帧，**彻底解决长对局内存膨胀**；
  - 客户端断线重连调用 `BuildReconnectPlan(clientLastFrame)`，直接下发「最近快照 + 增量帧」，数万帧长对局也能毫秒级恢复，且 `StateHash` 100% 比特一致。
- **`WeakNetworkSimulator`**（`Runtime/Shared/Network/WeakNetworkSimulator.cs`）：
  - 内置 `Mobile4G`（3% 丢包 / 45ms ± 20ms）与 `HarshSubway`（15% 丢包 / 140ms ± 90ms）预设，上线前可直接注入测试弱网体验与重连。

---

## 3. 运维可观测性、优雅停服与容器部署

- **滚动文件日志 (`RollingFileLogSink`)**：自动写入 `Logs/stellarnet-YYYY-MM-DD.log`，单文件超 20MB 自动切分，自动清理 14 天前过期日志。
- **Prometheus & K8s 探针**（默认 `:18090`，支持 `--admin-host 0.0.0.0`）：
  - `GET /metrics`：标准 Prometheus 指标（在线人数 `stellarnet_online_players`、Tick 耗时 `stellarnet_tick_duration_avg_ms/max_ms`、限流丢包、反作弊拦截、Write-Behind 待落库数、GC Gen0/1/2、堆内存 MB）；
  - `GET /healthz`：存活探针（200）；
  - `GET /readyz`：就绪探针（正常返回 200；收到 `SIGINT`/`SIGTERM` 进入停服排空时立即返回 **503**）。
- **优雅停服**：捕获 `SIGINT` 与 `SIGTERM` → 切换 `/readyz` 为 503 拒绝新流量 → 同步强刷 `dbService.FlushAllPendingAsync()` 落库 → 释放网络与文件句柄。
- **生产部署模板**（`ServerTemplate~/ServerHost/Deploy/`）：
  - `Dockerfile`（多阶段 `.NET 8 Alpine` 非 root 镜像 + `HEALTHCHECK`）
  - `docker-compose.prod.yml`（服务端 + MySQL 8 + Prometheus）
  - `stellarnet-server.service`（Linux `systemd` 自动拉起 + 30s 优雅停服窗口）

---

## 4. 数据库高并发防刷与 Write-Behind 缓存

- **`WriteBehindEntityStore<T>`**（`Runtime/Server/Persistence/WriteBehindEntityStore.cs`）：
  - **防并发刷道具 (`ExecuteCasWithRetryAsync`)**：64 分段实体主键异步锁 + 数据库 `CompareAndSwapAsync` 乐观锁自动有限次重试，32 线程并发扣款绝不超卖/负余额；
  - **高频写合并 (`EnqueueDirty` + `FlushAllAsync`)**：非金融属性（战绩、经验、坐标存档）先在内存合并标脏，定时批量落库，玩家离线与优雅停服时同步强刷。

---

## 5. 压测基线与第三方物理引擎替换

### 一键运行内置生产压测基线
```bash
dotnet StellarNet.ServerHost.dll --benchmark
```
自动实测：
1. **500 并发实体 × 500 Tick** `SpatialGridAoi` 视野裁剪耗时；
2. **100 刚体 × 500 帧** `Fix64` 确定性物理步进耗时与 `StateHash`；
3. **10,000 次** `AES-256 + HMAC-SHA256` 认证加解密 + 25B 二进制编码吞吐与 GC 基线。

### 复杂 3D/2D 玩法接入第三方定点数物理引擎范例
内置 `DeterministicCollisionWorld` 适合俯视角/2.5D 球体与 AABB 碰撞。若需接入开源 **`bepuphysics1int`** 或定点数 **Box2D**，只需实现 `ILockstepPhysicsWorld` 并在仿真初始化时替换，业务层零改动：

```csharp
public sealed class BepuFix64PhysicsAdapter : ILockstepPhysicsWorld
{
    // 内部封装 BEPUphysics.Space（全定点数版本）
    public void AddBody(LockstepBody body) { /* 注册对应 BEPU Entity 并按 EntityId 排序维护 */ }
    public bool RemoveBody(int entityId) { /* 移除 Entity */ return true; }
    public LockstepBody GetBody(int entityId) { /* 读取定点数坐标回写 FixVec3 */ return null; }
    public void Step(Fix64 deltaTime) { /* _space.Update(Fix64RawToBepu(deltaTime)); */ }
    public ulong ComputeStateHash() { /* 按 EntityId 升序 FNV-1a 哈希所有刚体坐标与速度 */ return 0UL; }
    // ...
}
```
