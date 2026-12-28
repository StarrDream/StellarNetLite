using System;
using StellarNet.Lite.Server.Persistence;

namespace StellarNet.ServerHost.Persistence
{
    /// <summary>
    /// 服务端数据库提供者工厂。
    /// 支持按导出配置物理裁剪 MySQL / MongoDB 驱动，未启用对应驱动时零 NuGet 依赖。
    /// </summary>
    public static class DatabaseProviderFactory
    {
        public static IDatabaseProvider Create(DatabaseConfig config)
        {
            DatabaseConfig effective = config ?? new DatabaseConfig();
            switch (effective.Provider)
            {
#if !STELLARNET_NO_MYSQL
                case DatabaseProviderType.MySql:
                    return new MySqlDatabaseProvider(effective);
#endif
#if !STELLARNET_NO_MONGODB
                case DatabaseProviderType.MongoDb:
                    return new MongoDbDatabaseProvider(effective);
#endif
                default:
                    return new InMemoryDatabaseProvider(effective.LocalJsonDirectory);
            }
        }
    }
}
