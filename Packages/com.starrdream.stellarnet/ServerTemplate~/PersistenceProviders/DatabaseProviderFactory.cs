using System;
using StellarNet.Lite.Server.Persistence;

namespace StellarNet.ServerHost.Persistence
{
    /// <summary>
    /// 服务端数据库提供者工厂。
    /// 根据 DatabaseConfig 统一创建 InMemory / MySQL / MongoDB 实例。
    /// </summary>
    public static class DatabaseProviderFactory
    {
        public static IDatabaseProvider Create(DatabaseConfig config)
        {
            DatabaseConfig effective = config ?? new DatabaseConfig();
            return effective.Provider switch
            {
                DatabaseProviderType.MySql => new MySqlDatabaseProvider(effective),
                DatabaseProviderType.MongoDb => new MongoDbDatabaseProvider(effective),
                _ => new InMemoryDatabaseProvider(effective.LocalJsonDirectory)
            };
        }
    }
}
