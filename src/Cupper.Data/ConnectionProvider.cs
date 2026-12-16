using System;
using System.Data.Common;
using Microsoft.Data.Sqlite;

namespace Cupper.Data
{
    public class ConnectionProvider
    {
        private readonly string _connectionString;

        public ConnectionProvider(string connectionString)
        {
            _connectionString = connectionString;
        }

        public DbConnection GetConnection()
        {
            return new SqliteConnection(_connectionString);
        }
    }
}
