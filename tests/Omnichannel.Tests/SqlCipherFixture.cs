using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Omnichannel.Tests;

[CollectionDefinition(Name)]
public sealed class SqlCipherCollection : ICollectionFixture<SqlCipherFixture>
{
    public const string Name = "SQLCipher";
}

public sealed class SqlCipherFixture
{
    public SqlCipherFixture()
    {
        if (!OperatingSystem.IsWindows())
            return;

        Batteries.Init();
        using var connection = new SqliteConnection("Data Source=:memory:;Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA cipher_version;";
        if (command.ExecuteScalar() is not string version || string.IsNullOrWhiteSpace(version))
            throw new InvalidOperationException("The test host did not load SQLCipher.");
    }
}
