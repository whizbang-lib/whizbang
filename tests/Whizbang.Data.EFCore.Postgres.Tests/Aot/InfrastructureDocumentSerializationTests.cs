// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Data.EFCore.Postgres.Configuration;

namespace Whizbang.Data.EFCore.Postgres.Tests.Aot;

/// <summary>
/// The framework's own jsonb documents are converted by the source-generated serializer in the wire's form, which is
/// what the data source's dynamic JSON wrote before it was removed (#3105), so a stored row reads the same either way.
/// </summary>
/// <docs>operations/deployment/native-aot</docs>
[Category("Shard1")]
public class InfrastructureDocumentSerializationTests {
  private static ServiceInstanceMetadata _sample() => new() {
    Version = "1.2.3",
    Environment = "test",
    Region = "region-a",
    Custom = new Dictionary<string, string> { ["k"] = "v" },
  };

  /// <summary>The stored text is exactly what the registry's default-profile options write.</summary>
  [Test]
  public async Task Serialize_WritesTheWireFormAsync() {
    var document = _sample();

    var stored = InfrastructureDocumentSerialization.Serialize(document);
    var wire = JsonSerializer.Serialize(
      document, JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(ServiceInstanceMetadata)));

    await Assert.That(stored).IsEqualTo(wire);
  }

  /// <summary>A document reads back as it was written.</summary>
  [Test]
  public async Task ConverterFor_RoundTripsADocumentAsync() {
    var converter = InfrastructureDocumentSerialization.ConverterFor<ServiceInstanceMetadata>();

    var stored = (string)converter.ConvertToProvider(_sample())!;
    var read = (ServiceInstanceMetadata)converter.ConvertFromProvider(stored)!;

    await Assert.That(read.Version).IsEqualTo("1.2.3");
    await Assert.That(read.Region).IsEqualTo("region-a");
    await Assert.That(read.Custom!["k"]).IsEqualTo("v");
  }

  /// <summary>A stored JSON null is not a document, and says which type it was read as.</summary>
  [Test]
  public async Task Deserialize_JsonNull_ThrowsAsync() {
    await Assert.That(() => InfrastructureDocumentSerialization.Deserialize<ServiceInstanceMetadata>("null"))
      .Throws<JsonException>()
      .WithMessageContaining("ServiceInstanceMetadata");
  }

  /// <summary>
  /// An optional document a row stores as the JSON value <c>null</c> (an inbox or outbox scope written without one)
  /// reads back as no document, as Npgsql's dynamic JSON read it, rather than failing the whole row.
  /// </summary>
  [Test]
  public async Task OptionalConverter_JsonNull_ReadsAsNoDocumentAsync() {
    var converter = InfrastructureDocumentSerialization.OptionalConverterFor<PerspectiveScope>();

    await Assert.That(converter.ConvertFromProvider("null")).IsNull();
  }

  /// <summary>An optional document that is present reads and writes like a required one.</summary>
  [Test]
  public async Task OptionalConverter_RoundTripsAPresentDocumentAsync() {
    var converter = InfrastructureDocumentSerialization.OptionalConverterFor<PerspectiveScope>();

    var stored = (string)converter.ConvertToProvider(new PerspectiveScope { TenantId = "tenant-1" })!;
    var read = (PerspectiveScope?)converter.ConvertFromProvider(stored);

    await Assert.That(read!.TenantId).IsEqualTo("tenant-1");
  }

  /// <summary>
  /// One set of options is reused until the registry changes, so the serializer's metadata cache is kept, and rebuilt
  /// when it does, so a context registered late is resolved.
  /// </summary>
  [Test]
  [NotInParallel(nameof(JsonContextRegistry))] // Advances the process-wide registry generation.
  public async Task Options_AreReusedUntilTheRegistryChangesAsync() {
    var first = InfrastructureDocumentSerialization.Options;
    var again = InfrastructureDocumentSerialization.Options;
    await Assert.That(ReferenceEquals(first, again)).IsTrue();

    JsonContextRegistry.RegisterContext(new NothingResolver());

    await Assert.That(ReferenceEquals(first, InfrastructureDocumentSerialization.Options)).IsFalse();
  }

  private sealed class NothingResolver : IJsonTypeInfoResolver {
    public JsonTypeInfo? GetTypeInfo(Type type, JsonSerializerOptions options) => null;
  }
}
