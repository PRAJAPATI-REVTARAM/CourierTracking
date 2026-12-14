using CourierTracking.Application.Common;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace CourierTracking.Infrastructure.Observability;

/// <summary>
/// OpenTelemetry traces and metrics, exported over OTLP to a collector (Aspire dashboard, Jaeger, Grafana, Azure Monitor
/// through a collector, and so on). Off unless an endpoint is configured, through the standard
/// <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> variable or <c>OpenTelemetry:OtlpEndpoint</c>; the other standard OTEL_* variables
/// (protocol, headers, resource attributes, sampler) are honoured by the SDK.
/// </summary>
public static class Telemetry
{
    public static bool IsEnabled(IConfiguration config) =>
        !string.IsNullOrWhiteSpace(config["OTEL_EXPORTER_OTLP_ENDPOINT"]) || !string.IsNullOrWhiteSpace(config["OpenTelemetry:OtlpEndpoint"]);

    /// <param name="serviceName">Reported as service.name, e.g. "CourierTracking.Api".</param>
    /// <param name="tracing">Host-specific trace sources, e.g. ASP.NET Core instrumentation.</param>
    /// <param name="metrics">Host-specific meters.</param>
    public static IServiceCollection AddCourierTelemetry(this IServiceCollection services, IConfiguration config, string serviceName,
        Action<TracerProviderBuilder>? tracing = null, Action<MeterProviderBuilder>? metrics = null)
    {
        if (!IsEnabled(config)) return services;
        var endpoint = config["OpenTelemetry:OtlpEndpoint"];

        var builder = services.AddOpenTelemetry();
        builder
            .ConfigureResource(r => r.AddService(serviceName, serviceVersion: typeof(Telemetry).Assembly.GetName().Version?.ToString()))
            .WithTracing(t =>
            {
                t.AddHttpClientInstrumentation(o =>
                    // Outgoing calls to the collector itself would trace themselves.
                    o.FilterHttpRequestMessage = m => m.RequestUri?.AbsolutePath.StartsWith("/v1/", StringComparison.Ordinal) != true)
                 // The SQL text is recorded, but EF Core sends every value as a parameter, and parameter values are not recorded
                 // unless OTEL_DOTNET_EXPERIMENTAL_SQLCLIENT_ENABLE_TRACE_DB_QUERY_PARAMETERS is set: leave it unset in production.
                 .AddSqlClientInstrumentation();
                tracing?.Invoke(t);
            })
            .WithMetrics(m =>
            {
                m.AddMeter(CourierMetrics.MeterName)
                 .AddHttpClientInstrumentation()
                 .AddSqlClientInstrumentation()
                 .AddRuntimeInstrumentation();
                metrics?.Invoke(m);
            })
            ;
        if (string.IsNullOrWhiteSpace(endpoint)) builder.UseOtlpExporter(); // OTEL_EXPORTER_OTLP_* variables
        else
        {
            var protocol = string.Equals(config["OpenTelemetry:Protocol"], "http/protobuf", StringComparison.OrdinalIgnoreCase)
                ? OpenTelemetry.Exporter.OtlpExportProtocol.HttpProtobuf : OpenTelemetry.Exporter.OtlpExportProtocol.Grpc;
            builder.UseOtlpExporter(protocol, new Uri(endpoint));
        }
        return services;
    }
}
