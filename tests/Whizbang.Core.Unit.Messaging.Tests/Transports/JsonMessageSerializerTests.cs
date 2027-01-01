// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.Transports;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Transports;

/// <summary>
/// Test command for JsonMessageSerializer serialization tests.
/// </summary>
public record SerializerTestCommand : ICommand {
  public required string Name { get; init; }
  public required int Amount { get; init; }
}

/// <summary>
/// Source-generated JSON context for serializer test types.
/// </summary>
[JsonSerializable(typeof(SerializerTestCommand))]
[JsonSerializable(typeof(MessageEnvelope<SerializerTestCommand>))]
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
internal sealed partial class SerializerTestJsonContext : JsonSerializerContext;

/// <summary>
/// Tests for JsonMessageSerializer constructor validation, converter integration,
/// serialization/deserialization paths, and error handling.
/// </summary>
[Category("Core")]
[Category("Transports")]
public class JsonMessageSerializerTests {
  [Test]
  public async Task Constructor_WithNullTypeInfoResolver_ShouldThrowArgumentExceptionAsync() {
    // Arrange - Create options without TypeInfoResolver (default is null)
    var options = new JsonSerializerOptions();

    // Act - Call constructor directly to ensure coverage is collected
    ArgumentException? caughtException = null;
    try {
      _ = new JsonMessageSerializer(options);
    } catch (ArgumentException ex) {
      caughtException = ex;
    }

    // Assert - Should have thrown ArgumentException with correct message
    await Assert.That(caughtException).IsNotNull();
    await Assert.That(caughtException!.Message).Contains("TypeInfoResolver");
  }

  [Test]
  public async Task Constructor_WithNullOptions_ShouldThrowArgumentNullExceptionAsync() {
    // Act - Call constructor directly to ensure coverage is collected
    ArgumentNullException? caughtException = null;
    try {
      _ = new JsonMessageSerializer((JsonSerializerOptions)null!);
    } catch (ArgumentNullException ex) {
      caughtException = ex;
    }

    // Assert - Should have thrown ArgumentNullException
    await Assert.That(caughtException).IsNotNull();
  }

  [Test]
  public async Task Constructor_WithValidTypeInfoResolver_ShouldSucceedAsync() {
    // Arrange - Create options with a valid TypeInfoResolver
    var options = new JsonSerializerOptions {
      TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    // Act - Should not throw
    var serializer = new JsonMessageSerializer(options);

    // Assert - Serializer was created successfully
    await Assert.That(serializer).IsNotNull();
  }

  [Test]
  public async Task Constructor_WithValidOptions_ShouldAddRequiredConvertersAsync() {
    // Arrange - Create options with TypeInfoResolver but no converters
    var options = new JsonSerializerOptions {
      TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    // Act
    _ = new JsonMessageSerializer(options);

    // Assert - Required converters should be added
    var hasMessageIdConverter = options.Converters.Any(c => c is MessageIdConverter);
    var hasCorrelationIdConverter = options.Converters.Any(c => c is CorrelationIdConverter);
    var hasEnumConverter = options.Converters.Any(c => c.CanConvert(typeof(DispatchModes))) && options.Converters.Any(c => c.CanConvert(typeof(MessageSource)));

    await Assert.That(hasMessageIdConverter).IsTrue();
    await Assert.That(hasCorrelationIdConverter).IsTrue();
    await Assert.That(hasEnumConverter).IsTrue();
  }

  [Test]
  public async Task Constructor_WithExistingConverters_ShouldNotDuplicateAsync() {
    // Arrange - Create options with converters already present
    var options = new JsonSerializerOptions {
      TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };
    options.Converters.Add(new MessageIdConverter());
    options.Converters.Add(new CorrelationIdConverter());

    // Act
    _ = new JsonMessageSerializer(options);

    // Assert - Should not add duplicate converters for MessageId and CorrelationId
    var messageIdConverterCount = options.Converters.Count(c => c is MessageIdConverter);
    var correlationIdConverterCount = options.Converters.Count(c => c is CorrelationIdConverter);

    await Assert.That(messageIdConverterCount).IsEqualTo(1);
    await Assert.That(correlationIdConverterCount).IsEqualTo(1);
  }

  [Test]
  public async Task Constructor_WithNullContext_ShouldThrowArgumentNullExceptionAsync() {
    // Act - Call constructor with null context
    ArgumentNullException? caughtException = null;
    try {
      _ = new JsonMessageSerializer((JsonSerializerContext)null!);
    } catch (ArgumentNullException ex) {
      caughtException = ex;
    }

    // Assert
    await Assert.That(caughtException).IsNotNull();
  }

  [Test]
  public async Task Constructor_WithValidTypeInfoResolverChain_ShouldSucceedAsync() {
    // Arrange - Create options with TypeInfoResolverChain
    var options = new JsonSerializerOptions();
    options.TypeInfoResolverChain.Add(new DefaultJsonTypeInfoResolver());

    // Act - Should not throw
    var serializer = new JsonMessageSerializer(options);

    // Assert
    await Assert.That(serializer).IsNotNull();
  }

  [Test]
  public async Task Constructor_WithOptionsWithExistingEnumConverter_ShouldNotDuplicateAsync() {
    // Arrange
    var options = new JsonSerializerOptions {
      TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };
    options.Converters.Add(new JsonStringEnumConverter());
    var initialConverterCount = options.Converters.Count(c => c is JsonStringEnumConverter);

    // Act
    _ = new JsonMessageSerializer(options);

    // Assert - Should not add another JsonStringEnumConverter
    var finalConverterCount = options.Converters.Count(c => c is JsonStringEnumConverter);
    await Assert.That(finalConverterCount).IsEqualTo(initialConverterCount);
  }

  [Test]
  public async Task Constructor_WithValidOptions_ShouldAddMetadataConverterAsync() {
    // Arrange
    var options = new JsonSerializerOptions {
      TypeInfoResolver = new DefaultJsonTypeInfoResolver()
    };

    // Act
    _ = new JsonMessageSerializer(options);

    // Assert - MetadataConverter should be added (it's internal so check by CanConvert)
    var hasMetadataConverter = options.Converters.Any(c =>
        c.CanConvert(typeof(IReadOnlyDictionary<string, JsonElement>)));

    await Assert.That(hasMetadataConverter).IsTrue();
  }

  [Test]
  public async Task Constructor_WithEmptyOptionsTypeInfoResolver_ShouldThrowArgumentExceptionAsync() {
    // Arrange - Create options with an empty TypeInfoResolverChain
    var options = new JsonSerializerOptions();
    // Don't add any resolver, but make sure it's not null by accessing the chain
    _ = options.TypeInfoResolverChain.Count; // Just accessing to ensure it exists but is empty

    // Act & Assert
    ArgumentException? caughtException = null;
    try {
      _ = new JsonMessageSerializer(options);
    } catch (ArgumentException ex) {
      caughtException = ex;
    }

    await Assert.That(caughtException).IsNotNull();
    await Assert.That(caughtException!.Message).Contains("TypeInfoResolver");
  }

  // ===========================
  // SerializeAsync Tests
  // ===========================

  [Test]
  public async Task SerializeAsync_WithValidEnvelope_ShouldReturnBytesAsync() {
    // Arrange - Use combined options that include our test context
    var options = _createOptionsWithTestContext();
    var serializer = new JsonMessageSerializer(options);
    var envelope = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "test-payload", Amount = 42 },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    var bytes = await serializer.SerializeAsync(envelope);

    // Assert
    await Assert.That(bytes).IsNotNull();
    var json = Encoding.UTF8.GetString(bytes);
    await Assert.That(json).Contains("test-payload");
    await Assert.That(json).Contains("42");
  }

  [Test]
  public async Task SerializeAsync_WithContextConstructor_ShouldReturnBytesAsync() {
    // Arrange - Use the context constructor path
    var serializer = new JsonMessageSerializer(SerializerTestJsonContext.Default);
    var envelope = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "context-test", Amount = 99 },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    var bytes = await serializer.SerializeAsync(envelope);

    // Assert
    await Assert.That(bytes).IsNotNull();
    var json = Encoding.UTF8.GetString(bytes);
    await Assert.That(json).Contains("context-test");
  }

  [Test]
  public async Task SerializeAsync_WithNoTypeInfo_ShouldThrowInvalidOperationExceptionAsync() {
    // Arrange - Use a context that does NOT include our test type
    var serializer = new JsonMessageSerializer(InfrastructureJsonContext.Default);
    var envelope = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "missing", Amount = 1 },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act & Assert
    InvalidOperationException? caughtException = null;
    try {
      await serializer.SerializeAsync(envelope);
    } catch (InvalidOperationException ex) {
      caughtException = ex;
    }

    await Assert.That(caughtException).IsNotNull();
    await Assert.That(caughtException!.Message).Contains("No JsonTypeInfo found");
  }

  // ===========================
  // DeserializeAsync Tests
  // ===========================

  [Test]
  public async Task DeserializeAsync_WithValidBytes_ShouldReturnEnvelopeAsync() {
    // Arrange
    var options = _createOptionsWithTestContext();
    var serializer = new JsonMessageSerializer(options);
    var original = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "roundtrip", Amount = 7 },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    var bytes = await serializer.SerializeAsync(original);

    // Act
    var deserialized = await serializer.DeserializeAsync<SerializerTestCommand>(bytes);

    // Assert
    await Assert.That(deserialized).IsNotNull();
    await Assert.That(deserialized.MessageId).IsEqualTo(original.MessageId);
    var payload = ((MessageEnvelope<SerializerTestCommand>)deserialized).Payload;
    await Assert.That(payload.Name).IsEqualTo("roundtrip");
    await Assert.That(payload.Amount).IsEqualTo(7);
  }

  [Test]
  public async Task DeserializeAsync_WithContextConstructor_ShouldReturnEnvelopeAsync() {
    // Arrange - Use the context constructor path
    var serializer = new JsonMessageSerializer(SerializerTestJsonContext.Default);
    var original = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "context-roundtrip", Amount = 3 },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    var bytes = await serializer.SerializeAsync(original);

    // Act
    var deserialized = await serializer.DeserializeAsync<SerializerTestCommand>(bytes);

    // Assert
    await Assert.That(deserialized).IsNotNull();
    var payload = ((MessageEnvelope<SerializerTestCommand>)deserialized).Payload;
    await Assert.That(payload.Name).IsEqualTo("context-roundtrip");
  }

  [Test]
  public async Task DeserializeAsync_WithNoTypeInfo_ShouldThrowInvalidOperationExceptionAsync() {
    // Arrange - Serialize with a valid context, then try to deserialize with one that doesn't know the type
    var options = _createOptionsWithTestContext();
    var serializer = new JsonMessageSerializer(options);
    var original = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "missing", Amount = 1 },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    var bytes = await serializer.SerializeAsync(original);

    // Now create a serializer that does NOT have the test type
    var limitedSerializer = new JsonMessageSerializer(InfrastructureJsonContext.Default);

    // Act & Assert
    InvalidOperationException? caughtException = null;
    try {
      await limitedSerializer.DeserializeAsync<SerializerTestCommand>(bytes);
    } catch (InvalidOperationException ex) {
      caughtException = ex;
    }

    await Assert.That(caughtException).IsNotNull();
    await Assert.That(caughtException!.Message).Contains("No JsonTypeInfo found");
  }

  [Test]
  public async Task DeserializeAsync_WithInvalidJson_ShouldThrowJsonExceptionAsync() {
    // Arrange
    var options = _createOptionsWithTestContext();
    var serializer = new JsonMessageSerializer(options);
    var invalidJson = Encoding.UTF8.GetBytes("{ invalid json }");

    // Act & Assert
    JsonException? caughtException = null;
    try {
      await serializer.DeserializeAsync<SerializerTestCommand>(invalidJson);
    } catch (JsonException ex) {
      caughtException = ex;
    }

    await Assert.That(caughtException).IsNotNull();
  }

  [Test]
  public async Task RoundTrip_WithHopsAndMetadata_ShouldPreserveAllDataAsync() {
    // Arrange
    var options = _createOptionsWithTestContext();
    var serializer = new JsonMessageSerializer(options);
    var messageId = MessageId.New();
    var correlationId = CorrelationId.New();
    var metadata = new Dictionary<string, JsonElement> {
      ["key1"] = JsonSerializer.SerializeToElement("value1"),
      ["key2"] = JsonSerializer.SerializeToElement(123)
    };

    var original = new MessageEnvelope<SerializerTestCommand> {
      MessageId = messageId,
      Payload = new SerializerTestCommand { Name = "full-roundtrip", Amount = 55 },
      Hops = [
        new MessageHop {
          ServiceInstance = new ServiceInstanceInfo {
            ServiceName = "TestService",
            InstanceId = Guid.NewGuid(),
            HostName = "test-host",
            ProcessId = 12345
          },
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          CorrelationId = correlationId,
          Metadata = metadata
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    var bytes = await serializer.SerializeAsync(original);
    var deserialized = await serializer.DeserializeAsync<SerializerTestCommand>(bytes);

    // Assert
    await Assert.That(deserialized.MessageId).IsEqualTo(messageId);
    await Assert.That(deserialized.Hops).Count().IsEqualTo(1);
    await Assert.That(deserialized.Hops[0].CorrelationId).IsEqualTo(correlationId);
    await Assert.That(deserialized.Hops[0].ServiceInstance.ServiceName).IsEqualTo("TestService");

    var hopMetadata = deserialized.Hops[0].Metadata ?? throw new InvalidOperationException("Test failed: Expected metadata to be non-null");
    await Assert.That(hopMetadata["key1"].GetString()).IsEqualTo("value1");
    await Assert.That(hopMetadata["key2"].GetInt32()).IsEqualTo(123);
  }

  [Test]
  public async Task RoundTrip_WithNullMetadata_ShouldPreserveNullAsync() {
    // Arrange
    var options = _createOptionsWithTestContext();
    var serializer = new JsonMessageSerializer(options);
    var original = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "null-metadata", Amount = 0 },
      Hops = [
        new MessageHop {
          ServiceInstance = new ServiceInstanceInfo {
            ServiceName = "Test",
            InstanceId = Guid.NewGuid(),
            HostName = "test-host",
            ProcessId = 1
          },
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          Metadata = null
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    var bytes = await serializer.SerializeAsync(original);
    var deserialized = await serializer.DeserializeAsync<SerializerTestCommand>(bytes);

    // Assert - Metadata should remain null after round-trip
    await Assert.That(deserialized.Hops[0].Metadata).IsNull();
  }

  // ===========================
  // Context Constructor Missing-Type Tests
  // ===========================

  [Test]
  public async Task SerializeAsync_WithContextConstructorAndMissingType_ShouldThrowInvalidOperationExceptionAsync() {
    // Arrange - Use a context constructor where the context does NOT know the test type
    // This covers the _context branch path in SerializeAsync (line 99 condition 2)
    var serializer = new JsonMessageSerializer(InfrastructureJsonContext.Default);
    var envelope = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "missing-context", Amount = 1 },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act & Assert
    InvalidOperationException? caughtException = null;
    try {
      await serializer.SerializeAsync(envelope);
    } catch (InvalidOperationException ex) {
      caughtException = ex;
    }

    await Assert.That(caughtException).IsNotNull();
    await Assert.That(caughtException!.Message).Contains("No JsonTypeInfo found");
  }

  [Test]
  public async Task DeserializeAsync_WithContextConstructorAndMissingType_ShouldThrowInvalidOperationExceptionAsync() {
    // Arrange - Serialize with known context, then deserialize with context that lacks the type
    // This covers the _context branch path in DeserializeAsync (line 110 condition 2)
    var validSerializer = new JsonMessageSerializer(SerializerTestJsonContext.Default);
    var envelope = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "missing-context", Amount = 1 },
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };
    var bytes = await validSerializer.SerializeAsync(envelope);

    // Use context constructor where context does NOT know SerializerTestCommand
    var limitedSerializer = new JsonMessageSerializer(InfrastructureJsonContext.Default);

    // Act & Assert
    InvalidOperationException? caughtException = null;
    try {
      await limitedSerializer.DeserializeAsync<SerializerTestCommand>(bytes);
    } catch (InvalidOperationException ex) {
      caughtException = ex;
    }

    await Assert.That(caughtException).IsNotNull();
    await Assert.That(caughtException!.Message).Contains("No JsonTypeInfo found");
  }

  [Test]
  public async Task DeserializeAsync_WithNullJsonContent_ShouldThrowInvalidOperationExceptionAsync() {
    // Arrange - Provide JSON that deserializes to null (covers the as IMessageEnvelope ?? throw on line 111)
    var options = _createOptionsWithTestContext();
    var serializer = new JsonMessageSerializer(options);
    // "null" JSON literal causes JsonSerializer.Deserialize to return null
    var nullJson = Encoding.UTF8.GetBytes("null");

    // Act & Assert
    InvalidOperationException? caughtException = null;
    try {
      await serializer.DeserializeAsync<SerializerTestCommand>(nullJson);
    } catch (InvalidOperationException ex) {
      caughtException = ex;
    }

    await Assert.That(caughtException).IsNotNull();
    await Assert.That(caughtException!.Message).Contains("Failed to deserialize envelope");
  }

  // ===========================
  // Converter Coverage via Reflection-Based Options
  // ===========================

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Reflection-based serialization for testing only")]
  [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Reflection-based serialization for testing only")]
  public async Task SerializeAsync_WithReflectionOptions_ShouldExerciseConvertersAsync() {
    // Arrange - Use DefaultJsonTypeInfoResolver (reflection) with custom converters
    // This forces CorrelationIdConverter.Write and MetadataConverter.Write to be called
    var options = _createReflectionOptionsWithConverters();
    var serializer = new JsonMessageSerializer(options);
    var correlationId = CorrelationId.New();
    var metadata = new Dictionary<string, JsonElement> {
      ["key"] = JsonSerializer.SerializeToElement("value")
    };
    var envelope = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "reflection-test", Amount = 10 },
      Hops = [
        new MessageHop {
          ServiceInstance = new ServiceInstanceInfo {
            ServiceName = "Test",
            InstanceId = Guid.NewGuid(),
            HostName = "test-host",
            ProcessId = 1
          },
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          CorrelationId = correlationId,
          Metadata = metadata
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    var bytes = await serializer.SerializeAsync(envelope);

    // Assert
    await Assert.That(bytes).IsNotNull();
    var json = Encoding.UTF8.GetString(bytes);
    await Assert.That(json).Contains("reflection-test");
    await Assert.That(json).Contains(correlationId.Value.ToString());
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Reflection-based serialization for testing only")]
  [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Reflection-based serialization for testing only")]
  public async Task RoundTrip_WithReflectionOptions_ShouldExerciseAllConvertersAsync() {
    // Arrange - Use reflection-based resolver to force custom converter paths for
    // CorrelationIdConverter.Read/Write and MetadataConverter.Read/Write
    var options = _createReflectionOptionsWithConverters();
    var serializer = new JsonMessageSerializer(options);
    var correlationId = CorrelationId.New();
    var messageId = MessageId.New();
    var metadata = new Dictionary<string, JsonElement> {
      ["strVal"] = JsonSerializer.SerializeToElement("hello"),
      ["intVal"] = JsonSerializer.SerializeToElement(42),
      ["boolVal"] = JsonSerializer.SerializeToElement(true)
    };
    var original = new MessageEnvelope<SerializerTestCommand> {
      MessageId = messageId,
      Payload = new SerializerTestCommand { Name = "round-trip-reflection", Amount = 99 },
      Hops = [
        new MessageHop {
          ServiceInstance = new ServiceInstanceInfo {
            ServiceName = "ReflectionTest",
            InstanceId = Guid.NewGuid(),
            HostName = "test-host",
            ProcessId = 42
          },
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          CorrelationId = correlationId,
          Metadata = metadata
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    var bytes = await serializer.SerializeAsync(original);
    var deserialized = await serializer.DeserializeAsync<SerializerTestCommand>(bytes);

    // Assert
    await Assert.That(deserialized.MessageId).IsEqualTo(messageId);
    await Assert.That(deserialized.Hops).Count().IsEqualTo(1);
    await Assert.That(deserialized.Hops[0].CorrelationId).IsEqualTo(correlationId);
    var hopMetadata = deserialized.Hops[0].Metadata;
    await Assert.That(hopMetadata).IsNotNull();
    await Assert.That(hopMetadata!["strVal"].GetString()).IsEqualTo("hello");
    await Assert.That(hopMetadata["intVal"].GetInt32()).IsEqualTo(42);
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Reflection-based serialization for testing only")]
  [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Reflection-based serialization for testing only")]
  public async Task RoundTrip_WithReflectionOptions_NullMetadata_ShouldPreserveNullAsync() {
    // Arrange - Covers MetadataConverter.Write(null) and MetadataConverter.Read(null token)
    var options = _createReflectionOptionsWithConverters();
    var serializer = new JsonMessageSerializer(options);
    var original = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "null-meta-reflection", Amount = 0 },
      Hops = [
        new MessageHop {
          ServiceInstance = new ServiceInstanceInfo {
            ServiceName = "Test",
            InstanceId = Guid.NewGuid(),
            HostName = "test-host",
            ProcessId = 1
          },
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          Metadata = null
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    var bytes = await serializer.SerializeAsync(original);
    var deserialized = await serializer.DeserializeAsync<SerializerTestCommand>(bytes);

    // Assert - null metadata should round-trip correctly via MetadataConverter null paths
    await Assert.That(deserialized.Hops[0].Metadata).IsNull();
  }

  [Test]
  [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Reflection-based serialization for testing only")]
  [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Reflection-based serialization for testing only")]
  public async Task RoundTrip_WithReflectionOptions_NullCorrelationId_ShouldPreserveNullAsync() {
    // Arrange - Covers CorrelationIdConverter paths with null correlation id
    var options = _createReflectionOptionsWithConverters();
    var serializer = new JsonMessageSerializer(options);
    var original = new MessageEnvelope<SerializerTestCommand> {
      MessageId = MessageId.New(),
      Payload = new SerializerTestCommand { Name = "null-correlation-reflection", Amount = 0 },
      Hops = [
        new MessageHop {
          ServiceInstance = new ServiceInstanceInfo {
            ServiceName = "Test",
            InstanceId = Guid.NewGuid(),
            HostName = "test-host",
            ProcessId = 1
          },
          Type = HopType.Current,
          Timestamp = DateTimeOffset.UtcNow,
          CorrelationId = null
        }
      ],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local }
    };

    // Act
    var bytes = await serializer.SerializeAsync(original);
    var deserialized = await serializer.DeserializeAsync<SerializerTestCommand>(bytes);

    // Assert
    await Assert.That(deserialized.Hops[0].CorrelationId).IsNull();
  }

  // ===========================
  // Helper Methods
  // ===========================

  /// <summary>
  /// Creates JsonSerializerOptions that include both the test context and infrastructure context.
  /// </summary>
  private static JsonSerializerOptions _createOptionsWithTestContext() {
    var options = new JsonSerializerOptions {
      TypeInfoResolver = JsonTypeInfoResolver.Combine(
        SerializerTestJsonContext.Default,
        InfrastructureJsonContext.Default
      ),
      DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    options.Converters.Add(new MessageIdConverter());
    options.Converters.Add(new CorrelationIdConverter());
    options.Converters.Add(new MetadataConverter());
    options.Converters.Add(new JsonStringEnumConverter());
    return options;
  }

  /// <summary>
  /// Creates JsonSerializerOptions using DefaultJsonTypeInfoResolver (reflection-based).
  /// This forces the custom converters (MessageIdConverter, CorrelationIdConverter, MetadataConverter)
  /// to be called instead of source-generated type info, enabling coverage of converter code paths.
  /// </summary>
  [System.Diagnostics.CodeAnalysis.RequiresUnreferencedCode("Reflection-based serialization for testing only")]
  [System.Diagnostics.CodeAnalysis.RequiresDynamicCode("Reflection-based serialization for testing only")]
  private static JsonSerializerOptions _createReflectionOptionsWithConverters() {
    var options = new JsonSerializerOptions {
      TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
      DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    options.Converters.Add(new MessageIdConverter());
    options.Converters.Add(new CorrelationIdConverter());
    options.Converters.Add(new MetadataConverter());
    options.Converters.Add(new JsonStringEnumConverter());
    return options;
  }

  // ===========================
  // CorrelationIdConverter Direct Tests
  // ===========================

  [Test]
  public async Task CorrelationIdConverter_Read_WithValidGuid_ShouldReturnCorrelationIdAsync() {
    // Arrange
    var converter = new CorrelationIdConverter();
    var correlationId = CorrelationId.New();
    var json = $"\"{correlationId.Value}\"";
    var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
    reader.Read();

    // Act
    var result = converter.Read(ref reader, typeof(CorrelationId), JsonSerializerOptions.Default);

    // Assert
    await Assert.That(result.Value).IsEqualTo(correlationId.Value);
  }

  [Test]
  public async Task CorrelationIdConverter_Read_WithNullValue_ShouldThrowJsonExceptionAsync() {
    // Arrange
    var converter = new CorrelationIdConverter();
    const string json = "null";
    var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
    reader.Read();

    // Act & Assert
    JsonException? caughtException = null;
    try {
      converter.Read(ref reader, typeof(CorrelationId), JsonSerializerOptions.Default);
    } catch (JsonException ex) {
      caughtException = ex;
    }

    await Assert.That(caughtException).IsNotNull();
    await Assert.That(caughtException!.Message).Contains("Invalid CorrelationId format");
  }

  [Test]
  public async Task CorrelationIdConverter_Read_WithInvalidGuid_ShouldThrowJsonExceptionAsync() {
    // Arrange
    var converter = new CorrelationIdConverter();
    var json = "\"not-a-guid\"";
    var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(json));
    reader.Read();

    // Act & Assert
    JsonException? caughtException = null;
    try {
      converter.Read(ref reader, typeof(CorrelationId), JsonSerializerOptions.Default);
    } catch (JsonException ex) {
      caughtException = ex;
    }

    await Assert.That(caughtException).IsNotNull();
    await Assert.That(caughtException!.Message).Contains("Invalid CorrelationId format");
  }

  [Test]
  public async Task CorrelationIdConverter_Write_WithValidCorrelationId_ShouldWriteGuidStringAsync() {
    // Arrange
    var converter = new CorrelationIdConverter();
    var correlationId = CorrelationId.New();
    await using var stream = new MemoryStream();
    await using var writer = new Utf8JsonWriter(stream);

    // Act
    converter.Write(writer, correlationId, JsonSerializerOptions.Default);
    await writer.FlushAsync();

    // Assert
    var json = Encoding.UTF8.GetString(stream.ToArray());
    await Assert.That(json).IsEqualTo($"\"{correlationId.Value}\"");
  }

  // ===========================
  // MetadataConverter Direct Tests
  // ===========================

  [Test]
  public async Task MetadataConverter_Read_WithNullToken_ShouldReturnNullAsync() {
    // Arrange
    var converter = new MetadataConverter();
    var json = "null"u8.ToArray();
    var reader = new Utf8JsonReader(json);
    reader.Read();

    // Act
    var result = converter.Read(ref reader, typeof(IReadOnlyDictionary<string, JsonElement>), JsonSerializerOptions.Default);

    // Assert
    await Assert.That(result).IsNull();
  }

  [Test]
  public async Task MetadataConverter_Read_WithEmptyObject_ShouldReturnEmptyDictionaryAsync() {
    // Arrange
    var converter = new MetadataConverter();
    var json = "{}"u8.ToArray();
    var reader = new Utf8JsonReader(json);
    reader.Read();

    // Act
    var result = converter.Read(ref reader, typeof(IReadOnlyDictionary<string, JsonElement>), JsonSerializerOptions.Default);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result!.Count).IsEqualTo(0);
  }

  [Test]
  public async Task MetadataConverter_Read_WithStringValue_ShouldDeserializeAsync() {
    // Arrange
    var converter = new MetadataConverter();
    var json = Encoding.UTF8.GetBytes("""{"key":"value"}""");
    var reader = new Utf8JsonReader(json);
    reader.Read();

    // Act
    var result = converter.Read(ref reader, typeof(IReadOnlyDictionary<string, JsonElement>), JsonSerializerOptions.Default);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result!["key"].GetString()).IsEqualTo("value");
  }

  [Test]
  public async Task MetadataConverter_Read_WithInvalidStartToken_ShouldThrowJsonExceptionAsync() {
    // Arrange - Array instead of object triggers the StartObject validation error path
    var converter = new MetadataConverter();
    var json = "[1,2,3]"u8.ToArray();
    var reader = new Utf8JsonReader(json);
    reader.Read();

    // Act & Assert
    JsonException? caughtException = null;
    try {
      converter.Read(ref reader, typeof(IReadOnlyDictionary<string, JsonElement>), JsonSerializerOptions.Default);
    } catch (JsonException ex) {
      caughtException = ex;
    }

    await Assert.That(caughtException).IsNotNull();
    await Assert.That(caughtException!.Message).Contains("Expected StartObject token");
  }

  [Test]
  public async Task MetadataConverter_Write_WithNullValue_ShouldWriteNullLiteralAsync() {
    // Arrange
    var converter = new MetadataConverter();
    await using var stream = new MemoryStream();
    await using var writer = new Utf8JsonWriter(stream);

    // Act
    converter.Write(writer, null, JsonSerializerOptions.Default);
    await writer.FlushAsync();

    // Assert
    var json = Encoding.UTF8.GetString(stream.ToArray());
    await Assert.That(json).IsEqualTo("null");
  }

  [Test]
  public async Task MetadataConverter_Write_WithDictionary_ShouldWriteObjectAsync() {
    // Arrange
    var converter = new MetadataConverter();
    await using var stream = new MemoryStream();
    await using var writer = new Utf8JsonWriter(stream);
    var dictionary = new Dictionary<string, JsonElement> {
      ["name"] = JsonSerializer.SerializeToElement("test"),
      ["count"] = JsonSerializer.SerializeToElement(42)
    };

    // Act
    converter.Write(writer, dictionary, JsonSerializerOptions.Default);
    await writer.FlushAsync();

    // Assert
    var json = Encoding.UTF8.GetString(stream.ToArray());
    var doc = JsonDocument.Parse(json);
    await Assert.That(doc.RootElement.GetProperty("name").GetString()).IsEqualTo("test");
    await Assert.That(doc.RootElement.GetProperty("count").GetInt32()).IsEqualTo(42);
  }

  [Test]
  public async Task MetadataConverter_RoundTrip_WithMultipleTypes_ShouldPreserveAllAsync() {
    // Arrange
    var converter = new MetadataConverter();
    var arrayValue = JsonSerializer.SerializeToElement(new List<int> { 1, 2, 3 });
    var original = new Dictionary<string, JsonElement> {
      ["str"] = JsonSerializer.SerializeToElement("hello"),
      ["num"] = JsonSerializer.SerializeToElement(123),
      ["flag"] = JsonSerializer.SerializeToElement(true),
      ["arr"] = arrayValue
    };

    // Act - Write
    await using var stream = new MemoryStream();
    await using var writer = new Utf8JsonWriter(stream);
    converter.Write(writer, original, JsonSerializerOptions.Default);
    await writer.FlushAsync();

    // Act - Read
    var reader = new Utf8JsonReader(stream.ToArray());
    reader.Read();
    var result = converter.Read(ref reader, typeof(IReadOnlyDictionary<string, JsonElement>), JsonSerializerOptions.Default);

    // Assert
    await Assert.That(result).IsNotNull();
    await Assert.That(result!["str"].GetString()).IsEqualTo("hello");
    await Assert.That(result["num"].GetInt32()).IsEqualTo(123);
    await Assert.That(result["flag"].GetBoolean()).IsTrue();
    await Assert.That(result["arr"].ValueKind).IsEqualTo(JsonValueKind.Array);
  }
}
