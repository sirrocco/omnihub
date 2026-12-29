using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace OmniHub.Platform.Observability;

public static class ObservabilityRegistration
{
    /// <summary>
    /// Configures standardized OpenTelemetry traces, metrics, and structured logs for an OmniHub host
    /// whenever <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is configured.
    /// </summary>
    public static IHostApplicationBuilder AddOmniHubObservability(
        this IHostApplicationBuilder builder,
        string serviceName,
        string[]? extraActivitySources = null,
        string[]? extraMeters = null)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentException.ThrowIfNullOrWhiteSpace(serviceName);

        var otlpEndpoint = builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"];
        if (string.IsNullOrWhiteSpace(otlpEndpoint))
        {
            return builder;
        }

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
            logging.AddOtlpExporter();
        });

        builder.Services.AddOpenTelemetry()
            .ConfigureResource(resource => resource.AddService(serviceName))
            .WithTracing(tracing =>
            {
                tracing
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation();

                if (extraActivitySources is not null)
                {
                    foreach (var source in extraActivitySources)
                    {
                        tracing.AddSource(source);
                    }
                }

                tracing.AddOtlpExporter();
            })
            .WithMetrics(metrics =>
            {
                metrics
                    .AddAspNetCoreInstrumentation()
                    .AddHttpClientInstrumentation();

                if (extraMeters is not null)
                {
                    foreach (var meter in extraMeters)
                    {
                        metrics.AddMeter(meter);
                    }
                }

                metrics.AddOtlpExporter();
            });

        return builder;
    }
}
