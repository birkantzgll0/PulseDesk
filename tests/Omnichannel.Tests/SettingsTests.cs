using System.Runtime.Versioning;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Omnichannel.Application;
using Omnichannel.Domain;
using Omnichannel.Infrastructure;
using SQLitePCL;

namespace Omnichannel.Tests;

[Collection(SqlCipherCollection.Name)]
public sealed class SettingsTests
{
    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task ProtectedSettingsSurviveReopenAndRelayChangesRequireAnExplicitSecret()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("Omnichannel settings ");
        try
        {
            using var oldTelegram = SensitiveBuffer.TakeOwnership("111:fixture-legacy"u8.ToArray());
            var legacy = ProtectedData.Protect(oldTelegram.Bytes.ToArray(), null, DataProtectionScope.CurrentUser);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "telegram-token.dpapi"), legacy, ct);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOmnichannel(new OmnichannelOptions(folder.FullName, EnableStoredInstagram: true));
            var first = new InstagramSettings("42", "v25.0", new Uri("https://first.example/events"));
            var second = first with { RelayEndpoint = new Uri("https://second.example/events") };
            using var telegram = SensitiveBuffer.TakeOwnership("111:fixture-updated"u8.ToArray());
            using var relay = SensitiveBuffer.TakeOwnership("fixture-relay"u8.ToArray());

            using (var provider = services.BuildServiceProvider())
            {
                var vault = provider.GetRequiredService<ISecurityVaultService>();
                using var existing = await vault.ReadAsync(ChannelSecret.TelegramBotToken, ct);
                Assert.NotNull(existing);
                Assert.True(existing.Bytes.Span.SequenceEqual(oldTelegram.Bytes.Span));

                var settings = provider.GetRequiredService<ISettingsService>();
                Assert.Equal(ThemePreference.System, await settings.ReadThemeAsync(ct));
                await settings.SaveAsync(first, new Dictionary<ChannelSecret, ReadOnlyMemory<byte>>
                {
                    [ChannelSecret.TelegramBotToken] = telegram.Bytes,
                    [ChannelSecret.InstagramRelayToken] = relay.Bytes
                }, ThemePreference.Dark, ct);

                var missing = new Dictionary<ChannelSecret, ReadOnlyMemory<byte>>();
                var otherBot = new Dictionary<ChannelSecret, ReadOnlyMemory<byte>>
                {
                    [ChannelSecret.TelegramBotToken] = "222:fixture-other"u8.ToArray()
                };
                Assert.Equal("channelAccount", (await Assert.ThrowsAsync<ArgumentException>(
                    () => settings.SaveAsync(null, otherBot, ct))).ParamName);
                Assert.Equal("channelAccount", (await Assert.ThrowsAsync<ArgumentException>(
                    () => settings.SaveAsync(first with { ProfessionalAccountId = "99" }, missing, ct))).ParamName);
                await Assert.ThrowsAsync<ArgumentException>(() => settings.SaveAsync(second, missing, ThemePreference.Light, ct));
                Assert.Equal(first, await settings.ReadInstagramAsync(ct));
                Assert.Equal(ThemePreference.Dark, await settings.ReadThemeAsync(ct));
                await settings.SaveAsync(second, new Dictionary<ChannelSecret, ReadOnlyMemory<byte>>
                {
                    [ChannelSecret.InstagramRelayToken] = relay.Bytes
                }, ct);
                Assert.Equal(second, await settings.ReadInstagramAsync(ct));
                Assert.Equal(ThemePreference.Dark, await settings.ReadThemeAsync(ct));
            }

            using (var provider = services.BuildServiceProvider())
            {
                var settings = provider.GetRequiredService<ISettingsService>();
                var vault = provider.GetRequiredService<ISecurityVaultService>();
                Assert.Equal(second, await settings.ReadInstagramAsync(ct));
                Assert.Equal(ThemePreference.Dark, await settings.ReadThemeAsync(ct));
                using var savedTelegram = await vault.ReadAsync(ChannelSecret.TelegramBotToken, ct);
                using var savedRelay = await vault.ReadAsync(ChannelSecret.InstagramRelayToken, ct);
                Assert.True(savedTelegram!.Bytes.Span.SequenceEqual(telegram.Bytes.Span));
                Assert.True(savedRelay!.Bytes.Span.SequenceEqual(relay.Bytes.Span));
            }

            var keyFile = await File.ReadAllBytesAsync(Path.Combine(folder.FullName, "database-key.dpapi"), ct);
            using var key = SensitiveBuffer.TakeOwnership(
                ProtectedData.Unprotect(keyFile, null, DataProtectionScope.CurrentUser));
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(folder.FullName, "inbox.db"),
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false
            }.ConnectionString);
            connection.Open();
            Assert.Equal(raw.SQLITE_OK, raw.sqlite3_key(connection.Handle!, key.Bytes.Span));
            using var command = connection.CreateCommand();
            command.CommandText = "SELECT Value FROM ProtectedSettings WHERE Name = 'TelegramBotToken'";
            var stored = Assert.IsType<byte[]>(command.ExecuteScalar());
            Assert.True(stored.AsSpan().IndexOf(telegram.Bytes.Span) < 0);
            using var decrypted = SensitiveBuffer.TakeOwnership(
                ProtectedData.Unprotect(stored, null, DataProtectionScope.CurrentUser));
            Assert.True(decrypted.Bytes.Span.SequenceEqual(telegram.Bytes.Span));

            command.CommandText = "SELECT Value FROM ProtectedSettings WHERE Name = 'ThemePreference'";
            var protectedTheme = Assert.IsType<byte[]>(command.ExecuteScalar());
            using var theme = SensitiveBuffer.TakeOwnership(
                ProtectedData.Unprotect(protectedTheme, null, DataProtectionScope.CurrentUser));
            Assert.Equal((byte)ThemePreference.Dark, Assert.Single(theme.Bytes.ToArray()));
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task LegacyInstagramTokenDoesNotAuthorizeAnEndpointFromStartupConfiguration()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var folder = Directory.CreateTempSubdirectory("Omnichannel relay binding ");
        try
        {
            var secret = ProtectedData.Protect("fixture-relay"u8.ToArray(), null, DataProtectionScope.CurrentUser);
            await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "instagram-relay-token.dpapi"), secret, ct);
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOmnichannel(new OmnichannelOptions(folder.FullName, EnableTelegram: false,
                Instagram: new InstagramChannelOptions("42", "v25.0", new Uri("https://relay.invalid/events"))));
            using var provider = services.BuildServiceProvider();
            var client = Assert.Single(provider.GetServices<IChannelClient>());

            using var batch = await client.ReceiveAsync(null, ct);

            Assert.False(batch.IsConfigured);
            Assert.Empty(batch.Messages);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }
}
