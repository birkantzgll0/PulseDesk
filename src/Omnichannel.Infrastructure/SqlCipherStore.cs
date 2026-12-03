using System.Data;
using System.Runtime.Versioning;
using Dapper;
using Microsoft.Data.Sqlite;
using Omnichannel.Application;
using Omnichannel.Domain;
using SQLitePCL;

namespace Omnichannel.Infrastructure;

[SupportedOSPlatform("windows")]
internal sealed class SqlCipherStore(
    string directory, SecurityVaultService vault) : IDisposable
{
    private static readonly Lazy<bool> CipherAvailable = new(VerifyProvider);
    private readonly SemaphoreSlim _gate = new(1);
    private SqliteConnection? _connection;
    private FileStream? _ownership;

    public async Task<T> RunAsync<T>(Func<SqliteConnection, T> operation, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_connection is null)
                await OpenAsync(ct).ConfigureAwait(false);
            return await Task.Run(() => operation(_connection!), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException or DataException)
        {
            throw new LocalStorageException();
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task OpenAsync(CancellationToken ct)
    {
        var path = Path.Combine(directory, "inbox.db");
        var ownership = await Task.Run(() =>
        {
            _ = CipherAvailable.Value;
            Directory.CreateDirectory(directory);
            return new FileStream(Path.Combine(directory, "instance.lock"), FileMode.OpenOrCreate,
                FileAccess.ReadWrite, FileShare.None);
        }, ct).ConfigureAwait(false);

        try
        {
            using var key = await vault.ReadDatabaseKeyAsync(path, ct).ConfigureAwait(false);
            _connection = await Task.Run(() => OpenDatabase(path, key.Bytes.Span), ct).ConfigureAwait(false);
            _ownership = ownership;
        }
        catch
        {
            await ownership.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static bool VerifyProvider()
    {
        try
        {
#if !EXTERNAL_SQLCIPHER
            Batteries_V2.Init();
#endif
            using var probe = new SqliteConnection("Data Source=:memory:;Pooling=False");
            probe.Open();
            var version = probe.ExecuteScalar<string>("PRAGMA cipher_version;");
            if (string.IsNullOrWhiteSpace(version))
                throw new LocalStorageException();
#if EXTERNAL_SQLCIPHER
            if (!Version.TryParse(version.Split(' ', 2)[0], out var cipherVersion)
                || cipherVersion.Major != 4 || cipherVersion < new Version(4, 21, 0))
                throw new LocalStorageException();
#endif
            return true;
        }
        catch (Exception ex) when (ex is InvalidOperationException or TypeInitializationException
            or DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            throw new LocalStorageException();
        }
    }

    private static SqliteConnection OpenDatabase(string path, ReadOnlySpan<byte> key)
    {
        if (key.Length != 32)
            throw new LocalStorageException();

        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            DefaultTimeout = 5
        }.ConnectionString);

        try
        {
            connection.Open();
            if (raw.sqlite3_key(connection.Handle!, key) != raw.SQLITE_OK)
                throw new LocalStorageException();

            connection.Execute("PRAGMA cipher_memory_security = ON;");
            connection.Execute("PRAGMA temp_store = MEMORY; PRAGMA trusted_schema = OFF;");
            if (connection.ExecuteScalar<long>("PRAGMA temp_store;") != 2
                || connection.ExecuteScalar<long>("PRAGMA trusted_schema;") != 0)
                throw new LocalStorageException();
            _ = connection.ExecuteScalar<long>("SELECT count(*) FROM sqlite_master;");
            connection.Execute("PRAGMA foreign_keys = ON; PRAGMA secure_delete = ON;");
            Initialize(connection);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }

    private static void Initialize(SqliteConnection connection)
    {
        var version = connection.ExecuteScalar<long>("PRAGMA user_version;");
        if (version is < 0 or > 5)
            throw new LocalStorageException();

        using var transaction = connection.BeginTransaction();
        if (version == 0)
        {
            connection.Execute(Schema, transaction: transaction);
        }
        if (version < 2)
        {
            connection.Execute("""
                CREATE TABLE CustomerNotes (
                    ConversationId TEXT PRIMARY KEY REFERENCES Conversations(Id) ON DELETE CASCADE,
                    Content BLOB NOT NULL
                );
                PRAGMA user_version = 2;
                """, transaction: transaction);
        }
        if (version < 3)
        {
            connection.Execute("""
                CREATE TABLE ProtectedSettings (
                    Name TEXT PRIMARY KEY,
                    Value BLOB NOT NULL
                );
                PRAGMA user_version = 3;
                """, transaction: transaction);
        }
        if (version < 4)
        {
            connection.Execute("""
                CREATE TABLE Products (
                    Id TEXT PRIMARY KEY,
                    SKU TEXT NOT NULL UNIQUE,
                    Name TEXT NOT NULL,
                    UnitPriceMinor INTEGER NOT NULL CHECK (UnitPriceMinor >= 0),
                    StockQuantity INTEGER NOT NULL CHECK (StockQuantity >= 0),
                    LowStockThreshold INTEGER NOT NULL CHECK (LowStockThreshold >= 0)
                );
                CREATE TABLE SaleOrders (
                    Id TEXT PRIMARY KEY,
                    ExternalOrderId TEXT,
                    ChannelType INTEGER NOT NULL CHECK (ChannelType IN (1, 2)),
                    CustomerName BLOB NOT NULL,
                    TotalAmountMinor INTEGER NOT NULL CHECK (TotalAmountMinor >= 0),
                    CreatedAt INTEGER NOT NULL,
                    UNIQUE (ChannelType, ExternalOrderId)
                );
                CREATE TABLE OrderItems (
                    Id TEXT PRIMARY KEY,
                    SaleOrderId TEXT NOT NULL REFERENCES SaleOrders(Id),
                    ProductId TEXT NOT NULL REFERENCES Products(Id),
                    Quantity INTEGER NOT NULL CHECK (Quantity > 0),
                    UnitPriceMinor INTEGER NOT NULL CHECK (UnitPriceMinor >= 0),
                    UNIQUE (SaleOrderId, ProductId)
                );
                CREATE INDEX IX_OrderItems_Product ON OrderItems(ProductId);
                PRAGMA user_version = 4;
                """, transaction: transaction);
        }
        if (version < 5)
        {
            connection.Execute("""
                ALTER TABLE SaleOrders ADD COLUMN ConversationId TEXT REFERENCES Conversations(Id) ON DELETE SET NULL;
                CREATE INDEX IX_SaleOrders_CreatedAt ON SaleOrders(CreatedAt);
                PRAGMA user_version = 5;
                """, transaction: transaction);
        }

        // A previous process may have sent a message before it could save the receipt.
        connection.Execute("""
            UPDATE Messages
            SET Status = @Failed, SyncState = @Synced, DispatchStarted = 0
            WHERE DispatchStarted = 1 AND SenderId = 'local' AND Status = @Pending AND SyncState = @Upload;
            """, new { Failed = MessageStatus.Failed, Synced = SyncState.Synced,
                Pending = MessageStatus.Pending, Upload = SyncState.PendingUpload }, transaction);
        transaction.Commit();
    }

    public void Dispose()
    {
        _connection?.Dispose();
        _ownership?.Dispose();
        _gate.Dispose();
    }

    private const string Schema = """
        CREATE TABLE Conversations (
            Id TEXT PRIMARY KEY,
            ExternalUserId TEXT NOT NULL,
            Username BLOB NOT NULL,
            Channel INTEGER NOT NULL,
            LastMessageTimestamp INTEGER NOT NULL,
            IsFlagged INTEGER NOT NULL DEFAULT 0,
            IsUnread INTEGER NOT NULL DEFAULT 0,
            UNIQUE(Channel, ExternalUserId)
        );
        CREATE TABLE Messages (
            Sequence INTEGER PRIMARY KEY AUTOINCREMENT,
            Id TEXT NOT NULL UNIQUE,
            ConversationId TEXT NOT NULL REFERENCES Conversations(Id) ON DELETE CASCADE,
            SenderId TEXT NOT NULL,
            Content BLOB NOT NULL,
            Status INTEGER NOT NULL,
            ChannelMessageType INTEGER NOT NULL,
            Timestamp INTEGER NOT NULL,
            SyncState INTEGER NOT NULL,
            ExternalMessageId TEXT,
            Attempts INTEGER NOT NULL DEFAULT 0,
            NextAttempt INTEGER NOT NULL DEFAULT 0,
            DispatchStarted INTEGER NOT NULL DEFAULT 0,
            UNIQUE(ConversationId, ExternalMessageId)
        );
        CREATE INDEX IX_Messages_ConversationTime ON Messages(ConversationId, Timestamp DESC, Sequence DESC);
        CREATE INDEX IX_Messages_Queue ON Messages(SyncState, Status, Sequence);
        CREATE INDEX IX_Conversations_Time ON Conversations(LastMessageTimestamp DESC, Id);
        CREATE TABLE QuickTemplates (
            Id TEXT PRIMARY KEY,
            Title TEXT NOT NULL,
            Content BLOB NOT NULL,
            Category TEXT NOT NULL
        );
        CREATE TABLE Checkpoints (
            Channel INTEGER PRIMARY KEY,
            Value TEXT NOT NULL
        );
        """;
}
