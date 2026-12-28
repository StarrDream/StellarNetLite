# StellarNet 2.0 纯 C# 控制台服务端、数据库接入与自定义接口开发指南

## 1. 一键启动纯 C# (.NET 8) 控制台服务端

直接双击 `Packages/com.starrdream.stellarnet/ServerTemplate~/RunServer.bat`，或在终端执行：

```bash
# 默认使用 KCP + 本地 JSON 持久化数据库启动（无需安装任何外部数据库）
dotnet run --project Packages/com.starrdream.stellarnet/ServerTemplate~/ServerHost/StellarNet.ServerHost.csproj

# 切换为 TCP 协议
dotnet run --project Packages/com.starrdream.stellarnet/ServerTemplate~/ServerHost/StellarNet.ServerHost.csproj -- --transport tcp

# 切换为真实 MySQL 8 或 MongoDB 7（先执行 docker compose -f .../Config/docker-compose.db.yml up -d）
dotnet run --project Packages/com.starrdream.stellarnet/ServerTemplate~/ServerHost/StellarNet.ServerHost.csproj -- --db mysql
dotnet run --project Packages/com.starrdream.stellarnet/ServerTemplate~/ServerHost/StellarNet.ServerHost.csproj -- --db mongodb
```

启动后同时托管全部 4 组服务：
- `127.0.0.1:7777`：Core 状态同步 + ALC 热更主服
- `127.0.0.1:7780`：Lockstep 3D 帧同步闭环竞技场服（大厅 -> 准备 -> 20Hz 对局 -> 结算入库）
- `127.0.0.1:7785`：HybridSync StateSync 2.0 世界广场服（`SpatialGridAoi` + 28 字节量化压缩 + 聊天）
- `http://127.0.0.1:18080`：HTTP 弱联网业务服（鉴权、幂等、CAS、自定义接口范例、排行榜）
- `http://127.0.0.1:18090`：Admin 本地热更管理接口

控制台支持交互命令：`help` | `status` | `db-demo` | `leaderboard` | `reload-config` | `hotfix <dll>` | `quit`。

---

## 2. 服务端如何连接数据库（InMemory / MySQL / MongoDB 无侵入切换）

完整可运行示例见 `ServerTemplate~/ServerHost/Samples/Database/DatabaseDemoService.cs`：

```csharp
// 1. 通过配置对象切换任意驱动，业务代码 0 改动
var config = new DatabaseConfig
{
    Provider = DatabaseProviderType.MySql, // 或 InMemory / MongoDb
    ConnectionString = "Server=127.0.0.1;Port=3306;Database=stellarnet;Uid=root;Pwd=stellarnet123;",
    DatabaseName = "stellarnet"
};

IDatabaseProvider provider = DatabaseProviderFactory.Create(config);
await provider.InitializeAsync();

// 2. 获取强类型仓储（MySQL 自动建表，MongoDB 自动建集合）
IRepository<PlayerAccountDoc> repo = provider.GetRepository<PlayerAccountDoc>("player_accounts");

// 3. 乐观锁 CAS 更新，杜绝并发刷钱/重复扣款
PlayerAccountDoc doc = await repo.GetAsync("hero_01");
long expectedVer = doc.Version;
doc.Gold -= 200;
CasWriteResult cas = await repo.CompareAndSwapAsync(doc, expectedVer);

// 4. 高频写入使用 DirtyEntityFlusher 写后异步批量落盘，避免阻塞房间 Tick
var flusher = new DirtyEntityFlusher<PlayerAccountDoc>(repo, TimeSpan.FromSeconds(10));
flusher.MarkDirty(doc);
await flusher.FlushAllAsync();
```

---

## 3. 弱联网服务端如何新增一个自定义 HTTP 接口 + 客户端如何调用

完整可运行示例见：
- **服务端**：`ServerTemplate~/ServerHost/Samples/Http/HttpWeakNetDemoServer.cs`（搜索 `/api/demo/mail/claim`）
- **客户端**：`Samples~/HttpWeakNetDemo/HttpWeakNetSampleBehaviour.cs`（`DoClaimWelcomeMailAsync`）

### 服务端新增接口（仅需 2 步）
```csharp
// 步骤 1：定义强类型请求与响应 DTO
[HttpRoute("/api/demo/mail/claim", HttpMethodType.Post, allowAnonymous: false)]
public sealed class DemoClaimMailReq { public string MailId; }
public sealed class DemoClaimMailResp { public int RewardGold; public int TotalGold; public int RemainingMails; }

// 步骤 2：注册到 HttpWeakNetRouter（自动享受 Bearer 鉴权与 IdempotencyKey 防重放）
_router.Register<DemoClaimMailReq, DemoClaimMailResp>("/api/demo/mail/claim", HttpMethodType.Post, async (ctx, req) =>
{
    var res = await _db.UpdateWithCasAsync(ctx.UserId, doc =>
    {
        if (doc.UnreadMailCount <= 0) return "没有可领取的邮件";
        doc.UnreadMailCount -= 1;
        doc.Gold += 300;
        return null;
    });
    if (!res.Success) throw new HttpBusinessException(1010, res.Error, 400);
    return new DemoClaimMailResp { RewardGold = 300, TotalGold = res.Doc.Gold, RemainingMails = res.Doc.UnreadMailCount };
});
```

### Unity 客户端发起请求（仅需 1 行）
```csharp
var client = new StellarNetHttpClient(new UnityWebRequestHttpTransportClient("http://127.0.0.1:18080"));
client.BearerToken = loginResult.Data.Token;

HttpResult<DemoClaimMailResp> mailRes = await client.PostAsync<DemoClaimMailReq, DemoClaimMailResp>(
    "/api/demo/mail/claim",
    new DemoClaimMailReq { MailId = "welcome_01" },
    idempotencyKey: "mail-claim-001");
```
