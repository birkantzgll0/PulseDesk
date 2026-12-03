using System.Runtime.Versioning;
using Microsoft.Extensions.DependencyInjection;
using Omnichannel.Application;
using Omnichannel.Domain;
using Omnichannel.Infrastructure;

namespace Omnichannel.Tests;

[Collection(SqlCipherCollection.Name)]
public sealed class DesktopFeaturesTests
{
    [Fact]
    public void TemplateUsesCustomerDateAndIbanAndLeavesMissingFieldsForEditing()
    {
        var content = "{Müşteri_Adı} · {Tarih} · {IBAN}";
        var date = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.Equal("Ada · 01.12.2026 · TEST", TemplateEngine.Expand(content, "Ada", date, "TEST"));
        Assert.True(TemplateEngine.HasUnresolvedVariables(TemplateEngine.Expand(content, null, date, null)));
    }

    [WindowsFact]
    [SupportedOSPlatform("windows")]
    public async Task InboundNotificationsDeduplicateAndNotesSurviveReopen()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = timeout.Token;
        var directory = Directory.CreateTempSubdirectory("Omnichannel notes ");
        try
        {
            var sink = new Sink();
            var services = new ServiceCollection();
            services.AddLogging();
            services.AddOmnichannel(new OmnichannelOptions(directory.FullName, EnableTelegram: false));
            services.AddSingleton<IIncomingMessageSink>(sink);
            Guid conversationId;
            using (var provider = services.BuildServiceProvider())
            {
                var repository = provider.GetRequiredService<IChatRepository>();
                using var batch = new InboundBatch("fixture", [
                    new InboundMessage("1", SensitiveBuffer.CopyFrom("test"u8), "1", "a",
                        SensitiveBuffer.CopyFrom("test"u8), ChannelMessageType.Text, DateTimeOffset.UnixEpoch),
                    new InboundMessage("2", SensitiveBuffer.CopyFrom("test"u8), "2", "b",
                        SensitiveBuffer.CopyFrom("test"u8), ChannelMessageType.Text, DateTimeOffset.UnixEpoch, true)
                ]);
                await repository.ImportAsync(ChannelType.Telegram, batch, ct);
                await repository.ImportAsync(ChannelType.Telegram, batch, ct);
                (conversationId, var channel) = Assert.Single(sink.Notifications);
                Assert.Equal(ChannelType.Telegram, channel);
                await provider.GetRequiredService<ICustomerNotesRepository>()
                    .SaveAsync(conversationId, "synthetic note"u8.ToArray(), ct);
            }

            using (var reopened = services.BuildServiceProvider())
            {
                using var note = await reopened.GetRequiredService<ICustomerNotesRepository>().ReadAsync(conversationId, ct);
                Assert.NotNull(note);
                Assert.True(note.Bytes.Span.SequenceEqual("synthetic note"u8));
            }
            var raw = await File.ReadAllBytesAsync(Path.Combine(directory.FullName, "inbox.db"), ct);
            Assert.True(raw.AsSpan().IndexOf("synthetic note"u8) < 0);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private sealed class Sink : IIncomingMessageSink
    {
        public List<(Guid, ChannelType)> Notifications { get; } = [];

        public void Notify(Guid conversationId, ChannelType channel) =>
            Notifications.Add((conversationId, channel));
    }
}
