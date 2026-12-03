using System.Net.NetworkInformation;
using System.Runtime.Versioning;
using MediatR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure;

public sealed record InstagramChannelOptions(string ProfessionalAccountId, string GraphApiVersion, Uri RelayEndpoint);

public sealed record OmnichannelOptions(
    string DataDirectory, bool EnableTelegram = true, InstagramChannelOptions? Instagram = null,
    bool EnableStoredInstagram = false);

[SupportedOSPlatform("windows")]
public static class OmnichannelRegistration
{
    public static IServiceCollection AddOmnichannel(this IServiceCollection services, OmnichannelOptions options)
    {
        if (services.Any(service => service.ServiceType == typeof(OmnichannelOptions)))
            throw new InvalidOperationException("Omnichannel is already registered.");

        var directory = Path.GetFullPath(options.DataDirectory);
        if (options.Instagram is { } instagram)
            SettingsService.ValidateInstagram(new InstagramSettings(instagram.ProfessionalAccountId,
                instagram.GraphApiVersion, instagram.RelayEndpoint));

        services.AddSingleton(options);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton<IConnectivityService, NetworkConnectivityService>();
        services.AddSingleton<ConnectionStatusService>();
        services.AddSingleton<IConnectionStatusService>(provider => provider.GetRequiredService<ConnectionStatusService>());
        services.AddSingleton<IInboxChanges, InboxChanges>();
        services.AddSingleton<IUnifiedInboxService, UnifiedInboxService>();
        services.AddSingleton(_ => new SecurityVaultService(directory));
        services.AddSingleton(provider => new SqlCipherStore(directory,
            provider.GetRequiredService<SecurityVaultService>()));
        services.AddSingleton<SettingsService>();
        services.AddSingleton<ISettingsService>(provider => provider.GetRequiredService<SettingsService>());
        services.AddSingleton<ISecurityVaultService>(provider => provider.GetRequiredService<SettingsService>());
        services.AddSingleton<IChatRepository, ChatRepository>();
        services.AddSingleton<ITemplateRepository, TemplateRepository>();
        services.AddSingleton<ICustomerNotesRepository, CustomerNotesRepository>();
        services.AddSingleton<ISalesRepository, SalesRepository>();
        services.AddSingleton<IAnalyticsService, AnalyticsService>();
        services.AddSingleton<IExportService, ExportService>();
        services.AddSingleton<ChannelHttp>();

        if (options.EnableTelegram)
            services.AddSingleton<IChannelClient, TelegramService>();
        if (options.Instagram is not null || options.EnableStoredInstagram)
            services.AddSingleton<IChannelClient, InstagramService>();

        services.AddSingleton<SyncEngine>();
        services.AddSingleton<ChannelQueueService>();
        services.AddSingleton<IChannelQueueService>(provider => provider.GetRequiredService<ChannelQueueService>());
        services.AddHostedService(provider => provider.GetRequiredService<ChannelQueueService>());
        services.AddHostedService<ChannelInboxWorker>();
        services.AddMediatR(config => config.RegisterServicesFromAssemblyContaining<QueueMessage>());
        services.AddTransient<IRequestHandler<GetSalesAnalyticsQuery, SalesAnalytics>, AnalyticsQueryHandler>();
        services.AddTransient<IRequestHandler<GetSalesCatalogQuery, IReadOnlyList<Product>>, AnalyticsQueryHandler>();
        return services;
    }
}

internal sealed class NetworkConnectivityService : IConnectivityService, IDisposable
{
    public NetworkConnectivityService() => NetworkChange.NetworkAvailabilityChanged += OnAvailabilityChanged;

    public bool IsAvailable => NetworkInterface.GetIsNetworkAvailable();

    public event EventHandler? Changed;

    private void OnAvailabilityChanged(object? sender, NetworkAvailabilityEventArgs args) =>
        Changed?.Invoke(this, EventArgs.Empty);

    public void Dispose() => NetworkChange.NetworkAvailabilityChanged -= OnAvailabilityChanged;
}
