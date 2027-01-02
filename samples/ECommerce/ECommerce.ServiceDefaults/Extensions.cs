// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.ServiceDiscovery;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Whizbang.Core.Startup;
using Whizbang.Observability.DependencyInjection;

namespace Microsoft.Extensions.Hosting;

// Adds common .NET Aspire services: service discovery, resilience, health checks, and OpenTelemetry.
// This project should be referenced by each service project in your solution.
// To learn more about using this project, see https://aka.ms/dotnet/aspire/service-defaults
public static class Extensions {
  public static IHostApplicationBuilder AddServiceDefaults(this IHostApplicationBuilder builder) {
    builder.ConfigureOpenTelemetry();

    builder.AddDefaultHealthChecks();

    builder.AddTopologyManifestDump();

    builder.Services.AddServiceDiscovery();

    builder.Services.ConfigureHttpClientDefaults(http => {
      // Turn on resilience by default
      http.AddStandardResilienceHandler();

      // Turn on service discovery by default
      http.AddServiceDiscovery();
    });

    // Uncomment the following to restrict the allowed schemes for service discovery.
#pragma warning disable S125 // Commented code provides configuration example for users
    // builder.Services.Configure<ServiceDiscoveryOptions>(options =>
    // {
    //     options.AllowedSchemes = ["https"];
    // });
#pragma warning restore S125

    return builder;
  }

  public static IHostApplicationBuilder ConfigureOpenTelemetry(this IHostApplicationBuilder builder) {
    builder.Logging.AddOpenTelemetry(logging => {
      logging.IncludeFormattedMessage = true;
      logging.IncludeScopes = true;
    });

    builder.Services.AddOpenTelemetry()
        .WithMetrics(metrics => {
          metrics.AddAspNetCoreInstrumentation()
                  .AddHttpClientInstrumentation()
                  .AddRuntimeInstrumentation()
                  // Every Whizbang meter (dispatcher, transport, work coordinator, perspectives, dead letters, ...)
                  .AddWhizbangInstrumentation();
        })
        .WithTracing(tracing => {
          tracing.AddAspNetCoreInstrumentation()
                  // Uncomment the following line to enable gRPC instrumentation (requires the OpenTelemetry.Instrumentation.GrpcNetClient package)
#pragma warning disable S125 // Commented code provides configuration example for users
                  //.AddGrpcClientInstrumentation()
#pragma warning restore S125
                  .AddHttpClientInstrumentation()
                  // Every Whizbang ActivitySource. Which optional spans they emit is set by Whizbang:Tracing
                  // (the AppHost's full-tracing launch profile turns them all on).
                  .AddWhizbangInstrumentation();
        });

    builder._addOpenTelemetryExporters();

    return builder;
  }

  private static IHostApplicationBuilder _addOpenTelemetryExporters(this IHostApplicationBuilder builder) {
    var useOtlpExporter = !string.IsNullOrWhiteSpace(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);

    if (useOtlpExporter) {
      // One exporter for all three signals: metrics, traces and the logs added above.
      builder.Services.AddOpenTelemetry().UseOtlpExporter();
    }

    // Uncomment the following lines to enable the Azure Monitor exporter (requires the Azure.Monitor.OpenTelemetry.AspNetCore package)
#pragma warning disable S125 // Commented code provides configuration example for users
    //if (!string.IsNullOrEmpty(builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"]))
    //{
    //    builder.Services.AddOpenTelemetry()
    //       .UseAzureMonitor();
    //}
#pragma warning restore S125

    return builder;
  }

  /// <summary>
  /// Writes the service's topology manifest to a file at startup when Telemetry:TopologyDumpDirectory is set.
  /// Hosted with its start point, like every worker in a sample: it starts once the service accepts commands.
  /// </summary>
  public static IHostApplicationBuilder AddTopologyManifestDump(this IHostApplicationBuilder builder) {
    if (!string.IsNullOrWhiteSpace(builder.Configuration[TopologyManifestDump.DIRECTORY_KEY])) {
      builder.Services.AddWhizbangWorker<TopologyManifestDump>();
    }

    return builder;
  }

  public static IHostApplicationBuilder AddDefaultHealthChecks(this IHostApplicationBuilder builder) {
    builder.Services.AddHealthChecks()
        // Add a default liveness check to ensure app is responsive
        .AddCheck("self", () => HealthCheckResult.Healthy(), ["live"]);

    return builder;
  }

  public static WebApplication MapDefaultEndpoints(this WebApplication app) {
    // Adding health checks endpoints to applications in non-development environments has security implications.
    // See https://aka.ms/dotnet/aspire/healthchecks for details before enabling these endpoints in non-development environments.
    if (app.Environment.IsDevelopment()) {
      // All health checks must pass for app to be considered ready to accept traffic after starting
      app.MapHealthChecks("/health");

      // Only health checks tagged with the "live" tag must pass for app to be considered alive
      app.MapHealthChecks("/alive", new HealthCheckOptions {
        Predicate = r => r.Tags.Contains("live")
      });
    }

    return app;
  }
}
