// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Tests for AutoPopulateDiscoveryGenerator.
/// Validates discovery and registration of auto-populate attributes on message properties.
/// </summary>
/// <tests>Whizbang.Generators/AutoPopulateDiscoveryGenerator.cs</tests>
[Category("Generators")]
[Category("AutoPopulate")]
public class AutoPopulateDiscoveryGeneratorTests {

  // ============================================================================
  // Basic Discovery Tests
  // ============================================================================

  /// <summary>
  /// Test that generator discovers PopulateTimestamp attribute and generates registry.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithTimestampAttribute_GeneratesRegistryAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("OrderCreatedEvent");
    await Assert.That(code).Contains("SentAt");
    await Assert.That(code).Contains("TimestampKind.SentAt");
  }

  /// <summary>
  /// Test that generator discovers PopulateFromContext attribute.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithContextAttribute_GeneratesRegistryAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateFromContext(ContextKind.UserId)] string? CreatedBy = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("OrderCreatedEvent");
    await Assert.That(code).Contains("CreatedBy");
    await Assert.That(code).Contains("ContextKind.UserId");
  }

  /// <summary>
  /// Test that generator discovers PopulateFromService attribute.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithServiceAttribute_GeneratesRegistryAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateFromService(ServiceKind.ServiceName)] string? ProcessedBy = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("OrderCreatedEvent");
    await Assert.That(code).Contains("ProcessedBy");
    await Assert.That(code).Contains("ServiceKind.ServiceName");
  }

  /// <summary>
  /// Test that generator discovers PopulateFromIdentifier attribute.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithIdentifierAttribute_GeneratesRegistryAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateFromIdentifier(IdentifierKind.CorrelationId)] Guid? CorrelationId = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("OrderCreatedEvent");
    await Assert.That(code).Contains("CorrelationId");
    await Assert.That(code).Contains("IdentifierKind.CorrelationId");
  }

  /// <summary>
  /// [PopulateFromHttpHeader] generates an extension-list read (case-insensitive) in the populator and an
  /// HttpHeaderName/PopulateKind.Header entry in the registry, and the generated code compiles.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_HttpHeaderAttribute_GeneratesExtensionExtractionAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class OrderCreatedEvent {
              [PopulateFromHttpHeader("X-Correlation-ID")] public string? CorrelationId { get; set; }
            }
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var populator = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(populator).IsNotNull();
    await Assert.That(populator).Contains("_extractExtensionValue(hop, \"X-Correlation-ID\")");
    await Assert.That(populator).Contains("StringComparison.OrdinalIgnoreCase");

    var registry = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(registry).IsNotNull();
    await Assert.That(registry).Contains("PopulateKind = PopulateKind.Header");
    await Assert.That(registry).Contains("HttpHeaderName = \"X-Correlation-ID\"");

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);
    await Assert.That(errors).IsEmpty()
      .Because($"Generated header populator must compile; errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");
  }

  // ============================================================================
  // Multiple Attributes Tests
  // ============================================================================

  /// <summary>
  /// Test that generator discovers multiple different attribute types on same message.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithMultipleAttributeTypes_DiscoversAllAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null,
              [property: PopulateFromContext(ContextKind.UserId)] string? CreatedBy = null,
              [property: PopulateFromService(ServiceKind.ServiceName)] string? ProcessedBy = null,
              [property: PopulateFromIdentifier(IdentifierKind.CorrelationId)] Guid? CorrelationId = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("SentAt");
    await Assert.That(code).Contains("CreatedBy");
    await Assert.That(code).Contains("ProcessedBy");
    await Assert.That(code).Contains("CorrelationId");
  }

  /// <summary>
  /// Test that generator discovers attributes across multiple message types.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithMultipleMessageTypes_DiscoversAllAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null
            );

            public record OrderShippedEvent(
              Guid OrderId,
              [property: PopulateFromContext(ContextKind.UserId)] string? ShippedBy = null
            );

            public record OrderDeliveredEvent(
              Guid OrderId,
              [property: PopulateTimestamp(TimestampKind.DeliveredAt)] DateTimeOffset? DeliveredAt = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("OrderCreatedEvent");
    await Assert.That(code).Contains("OrderShippedEvent");
    await Assert.That(code).Contains("OrderDeliveredEvent");
  }

  // ============================================================================
  // All Enum Values Tests
  // ============================================================================

  /// <summary>
  /// Test that generator handles all TimestampKind values.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithAllTimestampKinds_GeneratesAllAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record FullTimestampEvent(
              Guid Id,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null,
              [property: PopulateTimestamp(TimestampKind.QueuedAt)] DateTimeOffset? QueuedAt = null,
              [property: PopulateTimestamp(TimestampKind.DeliveredAt)] DateTimeOffset? DeliveredAt = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("TimestampKind.SentAt");
    await Assert.That(code).Contains("TimestampKind.QueuedAt");
    await Assert.That(code).Contains("TimestampKind.DeliveredAt");
  }

  /// <summary>
  /// Test that generator handles all ContextKind values.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithAllContextKinds_GeneratesAllAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record FullContextEvent(
              Guid Id,
              [property: PopulateFromContext(ContextKind.UserId)] string? UserId = null,
              [property: PopulateFromContext(ContextKind.TenantId)] string? TenantId = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("ContextKind.UserId");
    await Assert.That(code).Contains("ContextKind.TenantId");
  }

  /// <summary>
  /// Test that generator handles all ServiceKind values.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithAllServiceKinds_GeneratesAllAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record FullServiceEvent(
              Guid Id,
              [property: PopulateFromService(ServiceKind.ServiceName)] string? ServiceName = null,
              [property: PopulateFromService(ServiceKind.InstanceId)] Guid? InstanceId = null,
              [property: PopulateFromService(ServiceKind.HostName)] string? HostName = null,
              [property: PopulateFromService(ServiceKind.ProcessId)] int? ProcessId = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("ServiceKind.ServiceName");
    await Assert.That(code).Contains("ServiceKind.InstanceId");
    await Assert.That(code).Contains("ServiceKind.HostName");
    await Assert.That(code).Contains("ServiceKind.ProcessId");
  }

  /// <summary>
  /// Test that generator handles all IdentifierKind values.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithAllIdentifierKinds_GeneratesAllAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record FullIdentifierEvent(
              Guid Id,
              [property: PopulateFromIdentifier(IdentifierKind.MessageId)] Guid? MessageId = null,
              [property: PopulateFromIdentifier(IdentifierKind.CorrelationId)] Guid? CorrelationId = null,
              [property: PopulateFromIdentifier(IdentifierKind.CausationId)] Guid? CausationId = null,
              [property: PopulateFromIdentifier(IdentifierKind.StreamId)] Guid? StreamId = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("IdentifierKind.MessageId");
    await Assert.That(code).Contains("IdentifierKind.CorrelationId");
    await Assert.That(code).Contains("IdentifierKind.CausationId");
    await Assert.That(code).Contains("IdentifierKind.StreamId");
  }

  // ============================================================================
  // Registry Pattern Tests
  // ============================================================================

  /// <summary>
  /// Test that generated code implements IAutoPopulateRegistry.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ImplementsIAutoPopulateRegistryAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record TestEvent(
              Guid Id,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("IAutoPopulateRegistry");
    await Assert.That(code).Contains("class GeneratedAutoPopulateRegistry_");
  }

  /// <summary>
  /// Test that generated code includes ModuleInitializer for auto-registration.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_GeneratesModuleInitializerAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record TestEvent(
              Guid Id,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("[ModuleInitializer]");
    await Assert.That(code).Contains("AutoPopulateRegistry.Register");
  }

  /// <summary>
  /// Test that generated code uses priority 100 for contracts assemblies.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_UsesPriority100Async() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record TestEvent(
              Guid Id,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("priority: 100");
  }

  // ============================================================================
  // AOT Compatibility Tests
  // ============================================================================

  /// <summary>
  /// The generated registry calls none of the reflection APIs by name.
  /// </summary>
  /// <remarks>A scan of the generated text for the reflection APIs it must not call. It cannot see reflection behind a
  /// library call (#3101 passed it); the native AOT host runs the generated code (tests/Whizbang.NativeAot.Integration.Tests, #3121).</remarks>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_Output_NamesNoReflectionApisAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record TestEvent(
              Guid Id,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    // Should NOT use reflection APIs
    await Assert.That(code!.Contains("GetMethod")).IsFalse();
    await Assert.That(code.Contains("Activator.CreateInstance")).IsFalse();
    await Assert.That(code.Contains("Invoke(")).IsFalse();
    // Should use typeof() for type comparison
    await Assert.That(code).Contains("typeof(");
  }

  /// <summary>
  /// Test that generated code produces no compilation errors.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ProducesCompilableCodeAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record TestEvent(
              Guid Id,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null,
              [property: PopulateFromContext(ContextKind.UserId)] string? CreatedBy = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert - no compilation errors in generated code
    var errors = result.Diagnostics
        .Where(d => d.Severity == DiagnosticSeverity.Error)
        .ToArray();

    await Assert.That(errors).IsEmpty();
  }

  // ============================================================================
  // Edge Cases
  // ============================================================================

  /// <summary>
  /// Test that generator produces empty registry when no attributes exist.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithNoAttributes_GeneratesEmptyRegistryAsync() {
    // Arrange
    const string source = """
            using System;

            namespace TestApp;

            public record OrderCreatedEvent(Guid OrderId);
            public record OrderShippedEvent(Guid OrderId, string TrackingNumber);
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    // Generator may or may not produce output for empty case
    if (code is not null) {
      await Assert.That(code).Contains("AutoPopulateRegistry");
    }
  }

  /// <summary>
  /// Test that generator handles class-based message types (not just records).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithClassMessage_GeneratesRegistryAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class OrderCreatedCommand {
              public Guid OrderId { get; set; }

              [PopulateTimestamp(TimestampKind.SentAt)]
              public DateTimeOffset? SentAt { get; set; }

              [PopulateFromContext(ContextKind.UserId)]
              public string? CreatedBy { get; set; }
            }
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("OrderCreatedCommand");
    await Assert.That(code).Contains("SentAt");
    await Assert.That(code).Contains("CreatedBy");
  }

  /// <summary>
  /// Test that generator discovers inherited attributes from base class.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithInheritedAttribute_DiscoversFromBaseAsync() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public abstract class BaseEvent {
              [PopulateTimestamp(TimestampKind.SentAt)]
              public DateTimeOffset? SentAt { get; init; }

              [PopulateFromContext(ContextKind.UserId)]
              public string? CreatedBy { get; init; }
            }

            public class OrderCreatedEvent : BaseEvent {
              public Guid OrderId { get; init; }
            }
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    // Should discover attributes from derived type (inherited from base)
    await Assert.That(code).Contains("OrderCreatedEvent");
    await Assert.That(code).Contains("SentAt");
    await Assert.That(code).Contains("CreatedBy");
  }

  /// <summary>
  /// Test that only public types are discovered (not internal/private).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_IgnoresNonPublicTypes_Async() {
    // Arrange
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            internal record InternalEvent(
              Guid Id,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null
            );

            public record PublicEvent(
              Guid Id,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null
            );
            """;

    // Act
    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Assert
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("PublicEvent");
    // Internal type should NOT be in the registry
    await Assert.That(code.Contains("InternalEvent")).IsFalse();
  }

  // ============================================================================
  // Populator Generation Tests
  // ============================================================================

  /// <summary>
  /// Test that generator creates populator for record types with TimestampKind.SentAt.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithSentAtTimestamp_GeneratesPopulatorAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null
            );
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("TryPopulateSent");
    await Assert.That(code).Contains("OrderCreatedEvent");
    await Assert.That(code).Contains("hop.Timestamp");
  }

  /// <summary>
  /// Test that populator generates QueuedAt method for QueuedAt timestamps.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithQueuedAtTimestamp_GeneratesQueuedMethodAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderQueuedEvent(
              Guid OrderId,
              [property: PopulateTimestamp(TimestampKind.QueuedAt)] DateTimeOffset? QueuedAt = null
            );
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("TryPopulateQueued");
    await Assert.That(code).Contains("OrderQueuedEvent");
    await Assert.That(code).Contains("timestamp");
  }

  /// <summary>
  /// Test that populator generates DeliveredAt method for DeliveredAt timestamps.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithDeliveredAtTimestamp_GeneratesDeliveredMethodAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderDeliveredEvent(
              Guid OrderId,
              [property: PopulateTimestamp(TimestampKind.DeliveredAt)] DateTimeOffset? DeliveredAt = null
            );
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("TryPopulateDelivered");
    await Assert.That(code).Contains("OrderDeliveredEvent");
  }

  /// <summary>
  /// Test that populator generates context extraction for PopulateFromContext attributes.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithContextAttribute_GeneratesContextExtractionAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateFromContext(ContextKind.UserId)] string? CreatedBy = null,
              [property: PopulateFromContext(ContextKind.TenantId)] string? TenantId = null
            );
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("_extractUserId(hop)");
    await Assert.That(code).Contains("_extractTenantId(hop)");
  }

  /// <summary>
  /// The context extractor must look up scope values by their real serialized JSON key (resolved from
  /// PerspectiveScope's [JsonPropertyName] — "u"/"t"), with the long property name as a fallback alias. This
  /// is the fix for context values silently returning null because the extractor searched for "UserId"/"TenantId".
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ContextExtractor_UsesResolvedScopeAliasesAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class OrderCreatedEvent {
              [PopulateFromContext(ContextKind.UserId)] public string? CreatedBy { get; set; }
              [PopulateFromContext(ContextKind.TenantId)] public string? Tenant { get; set; }
            }
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("_extractScopeValue(hop, \"u\", \"UserId\")");
    await Assert.That(code).Contains("_extractScopeValue(hop, \"t\", \"TenantId\")");
    await Assert.That(code).Contains("params string[] aliases");
  }

  /// <summary>
  /// Test that populator generates service info extraction.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithServiceAttribute_GeneratesServiceExtractionAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateFromService(ServiceKind.ServiceName)] string? OriginService = null
            );
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("hop.ServiceInstance.ServiceName");
  }

  /// <summary>
  /// Test that populator generates identifier extraction.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithIdentifierAttribute_GeneratesIdentifierExtractionAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateFromIdentifier(IdentifierKind.MessageId)] Guid? OrderMessageId = null,
              [property: PopulateFromIdentifier(IdentifierKind.CorrelationId)] Guid? CorrelationId = null
            );
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("messageId.Value");
    // A WhizbangId's `.Value` is the Guid, so a Guid? target uses a single `.Value` (the prior
    // `?.Value.Value` never compiled — a Guid has no `.Value`).
    await Assert.That(code).Contains("hop.CorrelationId?.Value");
  }

  /// <summary>
  /// Class messages with settable auto-populate properties must ALSO get a populator (mutated in place),
  /// not just records. A consumer's events may all be classes deriving from a base class, so without this their
  /// [PopulateFrom*] properties (CorrelationId, UserId, ...) are silently never set on the object.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithClassMessage_GeneratesInPlacePopulatorAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class OrderCreatedEvent {
              public Guid OrderId { get; set; }
              [PopulateTimestamp(TimestampKind.SentAt)]
              public DateTimeOffset? SentAt { get; set; }
              [PopulateFromContext(ContextKind.UserId)]
              public string? CreatedBy { get; set; }
            }
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    // Registry is generated for all types (records + classes)
    var registryCode = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(registryCode).IsNotNull();
    await Assert.That(registryCode).Contains("OrderCreatedEvent");

    // Populator IS now generated for the class and sets its properties (in-place assignment).
    var populatorCode = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(populatorCode).IsNotNull()
      .Because("Class messages must get a populator so their auto-populate properties are set on the object.");
    await Assert.That(populatorCode).Contains("OrderCreatedEvent");
    await Assert.That(populatorCode).Contains("_extractUserId(hop)");
    await Assert.That(populatorCode).Contains("hop.Timestamp");
  }

  /// <summary>
  /// The generated class populator must compile — a settable class property populated from an auto-populate
  /// source must receive an assignable value.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ClassMessageWithMixedAttrs_GeneratesCompilableCodeAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class OrderCreatedEvent {
              public Guid OrderId { get; set; }
              [PopulateTimestamp(TimestampKind.SentAt)]
              public DateTimeOffset? SentAt { get; set; }
              [PopulateFromContext(ContextKind.UserId)]
              public string? CreatedBy { get; set; }
              [PopulateFromIdentifier(IdentifierKind.CorrelationId)]
              public string? CorrelationId { get; set; }
            }
            """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);

    await Assert.That(errors).IsEmpty()
      .Because($"Generated class populator must compile; errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");
  }

  /// <summary>
  /// A string CorrelationId populated from the framework's Guid CorrelationId must convert (Guid→string).
  /// The record path exercises the generated 'with' expression directly; without a conversion the generated
  /// <c>hop.CorrelationId?.Value.Value</c> (Guid?) fails to assign to a <c>string?</c> property.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_RecordCorrelationIdStringProperty_GeneratesCompilableCodeAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateFromIdentifier(IdentifierKind.CorrelationId)] string? CorrelationId = null
            );
            """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);

    await Assert.That(errors).IsEmpty()
      .Because($"A string CorrelationId must convert from the Guid source; errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");
  }

  /// <summary>
  /// A base class that declares auto-populate properties plus several classes that inherit them (a real-world shape:
  /// one <c>BaseConsumerEvent</c>, many derived events). The populator must NOT emit a case for every derived type
  /// (a base-typed case ahead of derived cases makes them unreachable — CS8120 — and bloats the output);
  /// instead the base case populates all derived instances in place. Generated code must compile.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ClassHierarchy_InheritedProps_GeneratesCompilableCodeAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class BaseEvent {
              [PopulateFromIdentifier(IdentifierKind.CorrelationId)] public string? CorrelationId { get; set; }
              [PopulateTimestamp(TimestampKind.SentAt)] public DateTimeOffset SentAt { get; set; }
              [PopulateFromContext(ContextKind.UserId)] public Guid? AccountId { get; set; }
            }

            public class OrderCreated : BaseEvent { public Guid OrderId { get; set; } }
            public class OrderShipped : BaseEvent { public Guid ShipmentId { get; set; } }
            public class OrderDelivered : OrderShipped { public DateTimeOffset DeliveredAt { get; set; } }
            """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);
    await Assert.That(errors).IsEmpty()
      .Because($"A base class + inheriting classes must not produce unreachable (CS8120) cases; errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);
    var populator = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(populator).IsNotNull();
    await Assert.That(populator).Contains("case global::TestApp.BaseEvent m")
      .Because("The declaring base type populates all inheriting instances in place.");
    await Assert.That(populator!.Contains("global::TestApp.OrderCreated m")).IsFalse()
      .Because("Derived types that only inherit the attributes must not get their own (redundant, unreachable) case.");
  }

  /// <summary>
  /// Mirrors a consumer's <c>BaseConsumerEvent</c> exactly — a CLASS with a string CorrelationId (from the Guid id), a
  /// non-null SentAt timestamp, a string OriginatingService (from ServiceName), and a <b>Guid?</b> AccountId
  /// populated from the <b>string</b> UserId context. The AccountId conversion (string→Guid) is the one that
  /// would break a real consumer contracts build, so this compiles the exact generated shape in isolation.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ClassMirroringConsumerBaseEvent_GeneratesCompilableCodeAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class BaseEvent {
              public Guid StreamId { get; set; }
              [PopulateFromIdentifier(IdentifierKind.CorrelationId)]
              public string? CorrelationId { get; set; }
              [PopulateTimestamp(TimestampKind.SentAt)]
              public DateTimeOffset SentAt { get; set; }
              [PopulateFromService(ServiceKind.ServiceName)]
              public string OriginatingService { get; set; } = "";
              [PopulateFromContext(ContextKind.UserId)]
              public Guid? AccountId { get; set; }
            }
            """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);

    await Assert.That(errors).IsEmpty()
      .Because($"Generated populator for a consumer-shaped class must compile (AccountId Guid? from string UserId); errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");
  }

  /// <summary>
  /// Exercises every source→string conversion (MessageId, CausationId, service InstanceId/ProcessId) and the
  /// non-nullable <c>Guid</c> context coercion (<c>_parseGuid(...) ?? Guid.Empty</c>) on a class, ensuring all
  /// generated assignments compile.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ClassStringAndGuidConversions_GenerateCompilableCodeAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class ConvEvent {
              [PopulateFromIdentifier(IdentifierKind.MessageId)] public string? Mid { get; set; }
              [PopulateFromIdentifier(IdentifierKind.CausationId)] public string? Cause { get; set; }
              [PopulateFromService(ServiceKind.InstanceId)] public string? Inst { get; set; }
              [PopulateFromService(ServiceKind.ProcessId)] public string? Pid { get; set; }
              [PopulateFromContext(ContextKind.UserId)] public Guid Owner { get; set; }
            }
            """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);

    await Assert.That(errors).IsEmpty()
      .Because($"All source→target conversions must compile; errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");
  }

  /// <summary>
  /// A class's init-only property cannot be assigned outside an initializer, so the class populator must skip
  /// it (records reach init-only members via 'with'). The generated code must compile and must not emit an
  /// assignment for the init-only property.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ClassInitOnlyProperty_IsSkipped_AndCompilesAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class InitOnlyEvent {
              [PopulateTimestamp(TimestampKind.SentAt)] public DateTimeOffset? SentAt { get; init; }
              [PopulateFromContext(ContextKind.UserId)] public string? CreatedBy { get; set; }
            }
            """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);
    await Assert.That(errors).IsEmpty()
      .Because($"Init-only property must be skipped, not assigned; errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);
    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code!.Contains("m.SentAt =")).IsFalse()
      .Because("The init-only SentAt cannot be assigned in place, so no assignment is emitted for it.");
    await Assert.That(code).Contains("m.CreatedBy =");
  }

  /// <summary>
  /// Control for the compile helper: the existing Guid CorrelationId record must compile clean, proving the
  /// helper's reference set is sufficient and that a RED in the sibling string test is the real defect.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_RecordCorrelationIdGuidProperty_GeneratesCompilableCodeAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateFromIdentifier(IdentifierKind.CorrelationId)] Guid? CorrelationId = null
            );
            """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);

    await Assert.That(errors).IsEmpty()
      .Because($"Baseline Guid CorrelationId record must compile; errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");
  }

  /// <summary>
  /// Test that populator generates with expression for multiple properties.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_WithMultipleAttributes_GeneratesCompoundWithExpressionAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null,
              [property: PopulateFromContext(ContextKind.UserId)] string? CreatedBy = null,
              [property: PopulateFromService(ServiceKind.ServiceName)] string? OriginService = null,
              [property: PopulateFromIdentifier(IdentifierKind.MessageId)] Guid? OrderMessageId = null
            );
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(code).IsNotNull();
    // Should have a single 'with' expression containing all SentAt-phase properties
    await Assert.That(code).Contains("hop.Timestamp");
    await Assert.That(code).Contains("_extractUserId(hop)");
    await Assert.That(code).Contains("hop.ServiceInstance.ServiceName");
    await Assert.That(code).Contains("messageId.Value");
  }

  /// <summary>
  /// Test that generated registry includes GetAllRegistrations method.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_GeneratedRegistry_IncludesGetAllRegistrationsAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateTimestamp(TimestampKind.SentAt)] DateTimeOffset? SentAt = null
            );
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var code = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(code).IsNotNull();
    await Assert.That(code).Contains("GetAllRegistrations");
    await Assert.That(code).Contains("return _registrations;");
  }

  /// <summary>
  /// Context populates must FILL, never CLOBBER: a caller that explicitly stamped an identity onto
  /// the message (e.g. an anonymous-request endpoint attributing the action to a resolved account)
  /// must not have it overwritten by the ambient context — which on an anonymous dispatch is null,
  /// silently erasing the attribution.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ContextPopulate_PreservesExplicitStringValueAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public record OrderCreatedEvent(
              Guid OrderId,
              [property: PopulateFromContext(ContextKind.UserId)] string? CreatedBy = null
            );
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var populator = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(populator).IsNotNull();
    await Assert.That(populator)
      .Contains("string.IsNullOrEmpty(m.CreatedBy) ? _extractUserId(hop) : m.CreatedBy");
  }

  /// <summary>Guid-typed context targets keep an explicit value too: nullable via ??, non-nullable via an Empty check.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ContextPopulate_PreservesExplicitGuidValuesAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class AuditCommand {
              [PopulateFromContext(ContextKind.UserId)] public Guid? AccountId { get; set; }
              [PopulateFromContext(ContextKind.TenantId)] public Guid TenantId { get; set; }
            }
            """;

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);

    var populator = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(populator).IsNotNull();
    await Assert.That(populator).Contains("(m.AccountId ?? _parseGuid(_extractUserId(hop)))");
    await Assert.That(populator).Contains(
      "(m.TenantId == global::System.Guid.Empty ? (_parseGuid(_extractTenantId(hop)) ?? global::System.Guid.Empty) : m.TenantId)");
  }

  // ============================================================================
  // Generic Type Definitions (#2894)
  // ============================================================================

  /// <summary>
  /// An abstract generic base between the declaring base and the messages (#2894). The open
  /// <c>BaseCommand&lt;TStreamId&gt;</c> has no name the generated code can use, so it gets no registration; the
  /// message that closes it does, and the generated code compiles.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_AbstractGenericBase_InheritingPopulateProps_IsSkipped_AndCompilesAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class BaseCommand {
              [PopulateTimestamp(TimestampKind.SentAt)] public virtual DateTimeOffset SentAt { get; set; }
              [PopulateFromService(ServiceKind.ServiceName)] public virtual string OriginatingService { get; set; } = "";
            }

            public abstract class BaseCommand<TStreamId> : BaseCommand where TStreamId : struct {
              public TStreamId TypedStreamId { get; set; }
            }

            public class ShipOrder : BaseCommand<Guid> { }
            """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);
    await Assert.That(errors).IsEmpty()
      .Because($"An open generic base must not be named in generated code; errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);
    var registry = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(registry).IsNotNull();
    await Assert.That(registry!).DoesNotContain("TStreamId");
    await Assert.That(registry).Contains("typeof(global::TestApp.ShipOrder)");
  }

  /// <summary>
  /// A generic base that declares the populate properties itself (#2894). It gets no case, so each class that
  /// closes it gets its own; a class deriving from one of those is covered by that case and gets none.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_GenericBaseDeclaringPopulateProps_ClosingClassGetsTheCaseAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public abstract class BaseEvent<TKey> {
              public TKey? Key { get; set; }
              [PopulateTimestamp(TimestampKind.SentAt)] public DateTimeOffset SentAt { get; set; }
            }

            public class OrderShipped : BaseEvent<Guid> { }
            public class OrderExpedited : OrderShipped { }
            public class InvoiceSent : BaseEvent<int> { }
            """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);
    await Assert.That(errors).IsEmpty()
      .Because($"errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);
    var populator = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulatePopulator.g.cs");
    await Assert.That(populator).IsNotNull();
    await Assert.That(populator!).DoesNotContain("TKey");
    await Assert.That(populator).Contains("case global::TestApp.OrderShipped m")
      .Because("No case can name the open base, so the class that closes it populates its instances.");
    await Assert.That(populator).Contains("case global::TestApp.InvoiceSent m");
    await Assert.That(populator.Contains("global::TestApp.OrderExpedited m")).IsFalse()
      .Because("OrderShipped's case already populates its derived instances in place.");
  }

  /// <summary>
  /// A type nested in a generic type is open too: its name carries the outer type parameter (#2894).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_TypeNestedInAGenericType_IsSkipped_AndCompilesAsync() {
    const string source = """
            using System;
            using Whizbang.Core.Attributes;

            namespace TestApp;

            public class Envelope<T> {
              public class Stamp {
                [PopulateTimestamp(TimestampKind.SentAt)] public DateTimeOffset SentAt { get; set; }
              }
            }

            public class OrderPlaced {
              [PopulateTimestamp(TimestampKind.SentAt)] public DateTimeOffset SentAt { get; set; }
            }
            """;

    var errors = GeneratorTestHelper.GetGeneratedCompilationErrors<AutoPopulateDiscoveryGenerator>(source);
    await Assert.That(errors).IsEmpty()
      .Because($"errors: {string.Join("; ", errors.Select(e => e.GetMessage(System.Globalization.CultureInfo.InvariantCulture)))}");

    var result = GeneratorTestHelper.RunGenerator<AutoPopulateDiscoveryGenerator>(source);
    var registry = GeneratorTestHelper.GetGeneratedSource(result, "AutoPopulateRegistry.g.cs");
    await Assert.That(registry).IsNotNull();
    await Assert.That(registry!).DoesNotContain("Envelope");
    await Assert.That(registry).Contains("typeof(global::TestApp.OrderPlaced)");
  }
}
