// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Routing;

namespace Microsoft.Extensions.Hosting;

/// <summary>
/// Writes the service's <see cref="TopologyManifest"/> (what it publishes where, and what it subscribes to) to
/// <c>{Telemetry:TopologyDumpDirectory}/{application name}.topology.json</c> at startup. Off unless that setting is
/// present, so a normal run writes nothing. The manifest is the same one the transport provisions from.
/// </summary>
internal sealed class TopologyManifestDump(
  IServiceProvider services,
  IConfiguration configuration,
  IHostEnvironment environment) : IHostedService {

  internal const string DIRECTORY_KEY = "Telemetry:TopologyDumpDirectory";

  public async Task StartAsync(CancellationToken cancellationToken) {
    var directory = configuration[DIRECTORY_KEY];
    // A service that registers no transport consumer has no manifest to write.
    if (string.IsNullOrWhiteSpace(directory) || services.GetService<TopologyManifest>() is not { } manifest) {
      return;
    }

    Directory.CreateDirectory(directory);
    var path = Path.Combine(directory, $"{environment.ApplicationName}.topology.json");
    await using var stream = File.Create(path);
    // Written by hand: no reflection-based serialization, so it also runs under native AOT.
    await using var json = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });

    json.WriteStartObject();
    json.WriteString("serviceName", manifest.ServiceName);

    json.WriteStartArray("publishDestinations");
    foreach (var destination in manifest.PublishDestinations) {
      json.WriteStartObject();
      json.WriteString("messageTypeName", destination.MessageTypeName);
      json.WriteString("kind", destination.Kind.ToString());
      json.WriteString("address", destination.Address);
      json.WriteString("routingKey", destination.RoutingKey);
      json.WriteString("compositeGroupKey", destination.CompositeGroupKey);
      json.WriteEndObject();
    }
    json.WriteEndArray();

    json.WriteStartArray("subscriptions");
    foreach (var subscription in manifest.Subscriptions) {
      json.WriteStartObject();
      json.WriteString("topic", subscription.Topic);
      json.WriteString("filterExpression", subscription.FilterExpression);
      json.WriteStartObject("metadata");
      foreach (var (key, value) in subscription.Metadata ?? new Dictionary<string, object>()) {
        json.WriteString(key, _describe(value));
      }
      json.WriteEndObject();
      json.WriteEndObject();
    }
    json.WriteEndArray();

    json.WriteEndObject();
    await json.FlushAsync(cancellationToken);
  }

  public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  // Metadata values are strings, or sets of strings (routing patterns and the like).
  private static string? _describe(object? value) => value switch {
    null => null,
    string text => text,
    System.Collections.IEnumerable items => string.Join(",", items.Cast<object?>()),
    _ => value.ToString()
  };
}
