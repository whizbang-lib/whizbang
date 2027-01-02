// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;

namespace ECommerce.AppHost;

/// <summary>
/// Telemetry switches read from the AppHost's configuration (the <c>Telemetry</c> section, or
/// <c>Telemetry__*</c> environment variables) and passed to every service it starts.
/// </summary>
/// <remarks>
/// <list type="bullet">
/// <item><c>Telemetry:TracingProfile</c>: <c>Default</c> (the library defaults: dispatch, inbox and receptor spans)
/// or <c>Full</c> (every optional span as well: lifecycle stages, perspectives, each applied event, worker
/// batches, and the receptor firing logs). The <c>http-full-tracing</c> launch profile sets <c>Full</c>.</item>
/// <item><c>Telemetry:OtlpEndpoint</c>: export to this OTLP endpoint (your own collector) rather than the Aspire
/// dashboard. <c>Telemetry:OtlpProtocol</c> (<c>grpc</c> or <c>http/protobuf</c>) goes with it.</item>
/// <item><c>Telemetry:MetricExportIntervalMilliseconds</c>: how often each service exports its metrics.</item>
/// <item><c>Telemetry:TopologyDumpDirectory</c>: each service writes its topology manifest there at startup.</item>
/// </list>
/// </remarks>
internal static class TelemetryProfile {
  private const string FULL = "Full";

  public static IResourceBuilder<T> WithTelemetryProfile<T>(this IResourceBuilder<T> resource, IConfiguration configuration)
      where T : IResourceWithEnvironment {
    var telemetry = configuration.GetSection("Telemetry");

    return resource.WithEnvironment(context => {
      var variables = context.EnvironmentVariables;

      if (string.Equals(telemetry["TracingProfile"], FULL, StringComparison.OrdinalIgnoreCase)) {
        variables["Whizbang__Tracing__Verbosity"] = "Verbose";
        variables["Whizbang__Tracing__Components"] = "All";
        variables["Whizbang__Tracing__EnableWorkerBatchSpans"] = "true";
        variables["Whizbang__Tracing__EnablePerspectiveEventSpans"] = "true";
        // Receptor firing and fired (events 16 and 17) are Debug logs: the only records naming the upstream service.
        variables["Logging__LogLevel__Whizbang.Core.Messaging.ReceptorInvoker"] = "Debug";
      }

      // Set after Aspire's own OTLP settings, so these replace the dashboard's endpoint and its API key header.
      if (telemetry["OtlpEndpoint"] is { Length: > 0 } endpoint) {
        variables["OTEL_EXPORTER_OTLP_ENDPOINT"] = endpoint;
        variables["OTEL_EXPORTER_OTLP_PROTOCOL"] = telemetry["OtlpProtocol"] is { Length: > 0 } protocol ? protocol : "grpc";
        variables.Remove("OTEL_EXPORTER_OTLP_HEADERS");
      }

      if (telemetry["MetricExportIntervalMilliseconds"] is { Length: > 0 } interval) {
        variables["OTEL_METRIC_EXPORT_INTERVAL"] = interval;
      }

      if (telemetry["TopologyDumpDirectory"] is { Length: > 0 } directory) {
        variables["Telemetry__TopologyDumpDirectory"] = directory;
      }
    });
  }
}
