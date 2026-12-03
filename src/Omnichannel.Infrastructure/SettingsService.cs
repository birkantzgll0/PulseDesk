using System.Data;
using System.Runtime.Versioning;
using static Omnichannel.Infrastructure.SecurityVaultService;
using System.Text.Json;
using System.Text.RegularExpressions;
using Dapper;
using Microsoft.Data.Sqlite;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

[SupportedOSPlatform("windows")]
internal sealed class SettingsService(
    SqlCipherStore store, SecurityVaultService legacyVault, OmnichannelOptions options)
    : ISettingsService, ISecurityVaultService
{
    private const string InstagramKey = "InstagramConnection";
    private const string ThemeKey = "ThemePreference";

    private InstagramSettings? StartupInstagram => options.Instagram is { } configured
        ? new InstagramSettings(configured.ProfessionalAccountId, configured.GraphApiVersion, configured.RelayEndpoint)
        : null;

    public Task<InstagramSettings?> ReadInstagramAsync(CancellationToken ct = default) =>
        store.RunAsync(connection => ReadInstagram(connection).Settings, ct);

    public Task<ThemePreference> ReadThemeAsync(CancellationToken ct = default) =>
        store.RunAsync(connection =>
        {
            var encrypted = ReadProtected(connection, ThemeKey);
            if (encrypted is null)
                return ThemePreference.System;

            using var payload = Unprotect(encrypted);
            return payload.Bytes.Length == 1 && Enum.IsDefined((ThemePreference)payload.Bytes.Span[0])
                ? (ThemePreference)payload.Bytes.Span[0] : ThemePreference.System;
        }, ct);

    public Task StoreAsync(ChannelSecret secret, ReadOnlyMemory<byte> value, CancellationToken ct = default) =>
        SaveAsync(null, new Dictionary<ChannelSecret, ReadOnlyMemory<byte>> { [secret] = value }, ct);

    public async Task<SensitiveBuffer?> ReadAsync(ChannelSecret secret, CancellationToken ct = default)
    {
        var protectedValue = await store.RunAsync(connection => ReadProtected(connection, SecretKey(secret)), ct)
            .ConfigureAwait(false);
        return protectedValue is null
            ? await legacyVault.ReadAsync(secret, ct).ConfigureAwait(false)
            : await Task.Run(() => Unprotect(protectedValue), ct).ConfigureAwait(false);
    }

    internal async Task<InstagramConnection?> OpenInstagramAsync(ChannelSecret secret, CancellationToken ct)
    {
        var data = await store.RunAsync(connection =>
        {
            var (settings, fromDatabase) = ReadInstagram(connection);
            return (Settings: fromDatabase ? settings : null, ProtectedToken: ReadProtected(connection, SecretKey(secret)));
        }, ct).ConfigureAwait(false);
        if (data.Settings is null || data.ProtectedToken is null)
            return null;

        var token = await Task.Run(() => Unprotect(data.ProtectedToken), ct).ConfigureAwait(false);
        return new InstagramConnection(data.Settings, token);
    }

    public Task SaveAsync(InstagramSettings? instagram,
        IReadOnlyDictionary<ChannelSecret, ReadOnlyMemory<byte>> secrets, CancellationToken ct = default) =>
        SaveCoreAsync(instagram, secrets, null, ct);

    public Task SaveAsync(InstagramSettings? instagram,
        IReadOnlyDictionary<ChannelSecret, ReadOnlyMemory<byte>> secrets, ThemePreference theme,
        CancellationToken ct = default) => SaveCoreAsync(instagram, secrets, theme, ct);

    private async Task SaveCoreAsync(InstagramSettings? instagram,
        IReadOnlyDictionary<ChannelSecret, ReadOnlyMemory<byte>> secrets, ThemePreference? theme, CancellationToken ct)
    {
        if (theme.HasValue && !Enum.IsDefined(theme.Value))
            throw new ArgumentOutOfRangeException(nameof(theme));
        if (instagram is not null)
            ValidateInstagram(instagram);
        foreach (var (secret, value) in secrets)
        {
            _ = SecretKey(secret);
            if (value.IsEmpty || value.Length > 8192)
                throw new ArgumentException("The secret length is invalid.", nameof(secrets));
            if (secret == ChannelSecret.TelegramBotToken && !TelegramService.IsValidToken(value.Span)
                || (secret is ChannelSecret.InstagramAccessToken or ChannelSecret.InstagramRelayToken)
                    && !InstagramService.IsValidToken(value.Span))
                throw new ArgumentException("The token format is invalid.", nameof(secrets));
        }

        if (instagram is null && secrets.Count == 0 && !theme.HasValue)
            return;

        var updatesTelegram = secrets.TryGetValue(ChannelSecret.TelegramBotToken, out var newTelegramToken);
        using var legacyTelegram = updatesTelegram
            ? await legacyVault.ReadAsync(ChannelSecret.TelegramBotToken, ct).ConfigureAwait(false) : null;

        await store.RunAsync(connection =>
        {
            using var transaction = connection.BeginTransaction();
            if (updatesTelegram)
            {
                var saved = ReadProtected(connection, SecretKey(ChannelSecret.TelegramBotToken), transaction);
                using var currentToken = saved is null ? null : Unprotect(saved);
                var previousToken = currentToken ?? legacyTelegram;
                var differentAccount = previousToken is null || !TelegramService.IsValidToken(previousToken.Bytes.Span)
                    || !TelegramBotId(previousToken.Bytes.Span).SequenceEqual(TelegramBotId(newTelegramToken.Span));
                if (differentAccount && (previousToken is not null || HasConversations(connection, transaction, ChannelType.Telegram)))
                    throw new ArgumentException("Use a separate data directory for a different channel account.", "channelAccount");
            }

            var (current, fromDatabase) = ReadInstagram(connection, transaction);
            var hasInstagramSecret = secrets.ContainsKey(ChannelSecret.InstagramRelayToken)
                || secrets.ContainsKey(ChannelSecret.InstagramAccessToken);
            if (hasInstagramSecret && instagram is null && !fromDatabase)
                instagram = current ?? throw new ArgumentException("Save the Instagram connection first.", "instagramConnection");

            if (instagram is not null)
            {
                if (fromDatabase && current!.ProfessionalAccountId != instagram.ProfessionalAccountId
                    || !fromDatabase && HasConversations(connection, transaction, ChannelType.Instagram))
                    throw new ArgumentException("Use a separate data directory for a different channel account.", "channelAccount");

                if (fromDatabase && current!.RelayEndpoint != instagram.RelayEndpoint
                    && !secrets.ContainsKey(ChannelSecret.InstagramRelayToken))
                    throw new ArgumentException("Enter the relay secret when changing the endpoint.", nameof(instagram));

                if (!fromDatabase || current != instagram)
                {
                    using var payload = SensitiveBuffer.TakeOwnership(JsonSerializer.SerializeToUtf8Bytes(instagram));
                    WriteProtected(connection, InstagramKey, Protect(payload.Bytes), transaction);
                    if (!fromDatabase || current!.RelayEndpoint != instagram.RelayEndpoint)
                        connection.Execute("DELETE FROM Checkpoints WHERE Channel = @Channel;",
                            new { Channel = ChannelType.Instagram }, transaction);
                }
            }

            foreach (var (secret, value) in secrets)
                WriteProtected(connection, SecretKey(secret), Protect(value), transaction);
            if (theme.HasValue)
            {
                using var value = SensitiveBuffer.TakeOwnership([(byte)theme.Value]);
                WriteProtected(connection, ThemeKey, Protect(value.Bytes), transaction);
            }
            transaction.Commit();
            return true;
        }, ct).ConfigureAwait(false);
    }

    private static ReadOnlySpan<byte> TelegramBotId(ReadOnlySpan<byte> token) => token[..token.IndexOf((byte)':')];

    private static bool HasConversations(SqliteConnection connection, IDbTransaction transaction, ChannelType channel) =>
        connection.ExecuteScalar<long>("SELECT EXISTS(SELECT 1 FROM Conversations WHERE Channel = @Channel);",
            new { Channel = channel }, transaction) != 0;

    private (InstagramSettings? Settings, bool FromDatabase) ReadInstagram(SqliteConnection connection,
        IDbTransaction? transaction = null)
    {
        var data = ReadProtected(connection, InstagramKey, transaction);
        if (data is null)
            return (StartupInstagram, false);

        using var payload = Unprotect(data);
        try
        {
            return (JsonSerializer.Deserialize<InstagramSettings>(payload.Bytes.Span)
                ?? throw new LocalStorageException(), true);
        }
        catch (JsonException)
        {
            throw new LocalStorageException();
        }
    }

    private static byte[]? ReadProtected(SqliteConnection connection, string key, IDbTransaction? transaction = null) =>
        connection.QuerySingleOrDefault<byte[]>("SELECT Value FROM ProtectedSettings WHERE Name = @Name;",
            new { Name = key }, transaction);

    private static void WriteProtected(SqliteConnection connection, string key, byte[] value, IDbTransaction transaction) =>
        connection.Execute("""
            INSERT INTO ProtectedSettings (Name, Value) VALUES (@Name, @Value)
            ON CONFLICT(Name) DO UPDATE SET Value = excluded.Value;
            """, new { Name = key, Value = value }, transaction);

    internal static void ValidateInstagram(InstagramSettings options)
    {
        if (options.ProfessionalAccountId is null || options.GraphApiVersion is null
            || !Regex.IsMatch(options.ProfessionalAccountId, @"\A[0-9]{1,32}\z")
            || !Regex.IsMatch(options.GraphApiVersion, @"\Av[0-9]{1,3}\.[0-9]{1,3}\z")
            || options.RelayEndpoint is null || options.RelayEndpoint.OriginalString.Length > 2048)
            throw new ArgumentException("The Instagram settings are invalid.");
        ChannelHttp.RequireHttps(options.RelayEndpoint, nameof(options));
    }

    private static string SecretKey(ChannelSecret secret) => secret switch
    {
        ChannelSecret.TelegramBotToken => "TelegramBotToken",
        ChannelSecret.InstagramAccessToken => "InstagramAccessToken",
        ChannelSecret.InstagramRelayToken => "InstagramRelayToken",
        ChannelSecret.BusinessIban => "BusinessIban",
        _ => throw new ArgumentOutOfRangeException(nameof(secret))
    };

    internal sealed record InstagramConnection(InstagramSettings Settings, SensitiveBuffer Token)
        : IDisposable
    {
        public void Dispose() => Token.Dispose();
    }
}
