# HTTP Weak-Net & Server Database Guide (StellarNet Lite 2.0)

## Database Provider Selection (Zero Business Code Changes)
StellarNet 2.0 abstracts persistence behind `IDatabaseProvider` and `IRepository<TEntity>` (`TEntity : IEntityDocument`):
- **InMemory + JSON Disk (`DatabaseProviderType.InMemory`)**: Zero external dependencies; ideal for Unity Editor & single-node prototypes.
- **MySQL (`DatabaseProviderType.MySql`)**: Server-only (`MySqlConnector`), auto-creates tables with `version` optimistic-lock column.
- **MongoDB (`DatabaseProviderType.MongoDb`)**: Server-only (`MongoDB.Driver`), native BSON document collections.

Zero database driver DLLs ever enter Unity client builds — they live strictly inside `ServerTemplate~/PersistenceProviders/`.

## Concurrency & Performance Patterns
1. **Currency / Inventory Mutations**: Always use `repo.CompareAndSwapAsync(doc, expectedVersion)` (CAS optimistic lock) + client `idempotencyKey` header (`X-Idempotency-Key`) so weak-network retries never double-charge or duplicate rewards.
2. **High-Frequency State (XP, Position, Match Stats)**: Use `DirtyEntityFlusher<T>` (`MarkDirty(doc)`) to coalesce mutations in memory and flush asynchronously in batches without blocking room ticks.
3. **Read-Heavy Profiles**: Wrap reads with `MemoryCacheProvider` (Cache-Aside) and refresh on CAS success.

## Adding a Custom HTTP Endpoint via MCP
1. `stellarnet_scaffold_db_entity(entityName="PlayerMail", collectionName="player_mails")`
2. `stellarnet_scaffold_http_endpoint(endpointName="ClaimMail", route="/api/mail/claim", method="Post", allowAnonymous=false)`
3. Register the route on `HttpWeakNetRouter` in `ServerHost` and call `client.PostAsync<ClaimMailReq, ClaimMailResp>(...)` from Unity.
