using Microsoft.Extensions.DependencyInjection;

namespace OmniHub.Platform.Messaging;

public static class PlatformMessagingRegistration
{
    public static IServiceCollection AddPlatformMessaging(this IServiceCollection services)
    {
        // Messaging transport (Wolverine / NATS JetStream) will be wired in Phase 2.
        return services;
    }
}
