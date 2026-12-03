using System.Runtime.InteropServices;
using CommunityToolkit.WinUI.Notifications;
using Microsoft.Extensions.Logging;
using Omnichannel.Application;
using Omnichannel.Domain;

namespace Omnichannel.Infrastructure.Windows;

public sealed record ToastActivation(Guid ConversationId, string? Reply, bool IsReply);

public sealed class ToastNotificationService(ILogger<ToastNotificationService> logger) : IIncomingMessageSink, IDisposable
{
    private const string ReplyInput = "replyText";
    private bool _registered;

    public event Action<ToastActivation>? Activated;

    public bool Start()
    {
        if (_registered)
            return true;

        try
        {
            ToastNotificationManagerCompat.OnActivated += OnActivated;
            _registered = true;
            return true;
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            logger.LogWarning("Windows notification activation is unavailable.");
            return false;
        }
    }

    public void Notify(Guid conversationId, ChannelType channel)
    {
        if (!_registered)
            return;

        var target = conversationId.ToString("N");
        var channelName = channel == ChannelType.Instagram ? "Instagram" : "Telegram";
        try
        {
            new ToastContentBuilder()
                .AddArgument("conversation", target)
                .AddText(channelName + " · Yeni mesaj")
                .AddText("Sohbeti açın veya hızlı yanıt gönderin.")
                .AddInputTextBox(ReplyInput, placeHolderContent: "Yanıt yazın")
                .AddButton(new ToastButton()
                    .SetContent("Gönder")
                    .SetTextBoxId(ReplyInput)
                    .AddArgument("conversation", target)
                    .AddArgument("action", "reply")
                    .SetBackgroundActivation())
                .Show(toast => toast.ExpirationTime = DateTimeOffset.Now.AddHours(1));
        }
        catch (Exception exception) when (IsPlatformFailure(exception))
        {
            logger.LogWarning("A Windows notification could not be displayed.");
        }
    }

    private static bool IsPlatformFailure(Exception exception) =>
        exception is COMException or UnauthorizedAccessException or InvalidOperationException
            or PlatformNotSupportedException or TypeInitializationException;

    private void OnActivated(ToastNotificationActivatedEventArgsCompat args)
    {
        var activation = ToastArguments.Parse(args.Argument);
        if (!activation.TryGetValue("conversation", out var value) || !Guid.TryParseExact(value, "N", out var id))
            return;

        var isReply = activation.TryGetValue("action", out var action) && action == "reply";
        var reply = isReply && args.UserInput.ContainsKey(ReplyInput) ? args.UserInput[ReplyInput]?.ToString() : null;
        Activated?.Invoke(new ToastActivation(id, reply, isReply));
    }

    public void Dispose()
    {
        if (_registered)
        {
            ToastNotificationManagerCompat.OnActivated -= OnActivated;
            _registered = false;
        }
    }
}
