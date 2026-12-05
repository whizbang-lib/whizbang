using global::System;
using global::System.Collections.Generic;
using global::System.Collections.Immutable;
using global::System.Text.Json;
using global::System.Text.Json.Serialization;
using global::System.Text.Json.Serialization.Metadata;
using global::Whizbang.Core;
using global::Whizbang.Core.Observability;
using global::Whizbang.Core.Policies;
using global::Whizbang.Core.ValueObjects;
using global::Whizbang.Core.Transports;

#region NAMESPACE
namespace Whizbang.Core.Generated;
#endregion

#region HEADER
// This region will be replaced with auto-generated header
#endregion

#nullable enable

/// <summary>
/// Generated JsonSerializerContext with manual JsonTypeInfo objects for AOT-compatible serialization.
/// Implements IJsonTypeInfoResolver to properly handle options in resolver chains.
/// </summary>
public partial class MessageJsonContext : JsonSerializerContext, IJsonTypeInfoResolver {
  /// <summary>
  /// Default singleton instance of MessageJsonContext.
  /// Use this in resolver chains: MessageJsonContext.Default
  /// </summary>
  public static MessageJsonContext Default { get; } = new();

  /// <summary>Initializes a new instance of the <see cref="MessageJsonContext"/> class.</summary>
  public MessageJsonContext() : base(null) { }
  /// <summary>Initializes a new instance of the <see cref="MessageJsonContext"/> class with the specified options.</summary>
  /// <param name="options">The JSON serializer options to use.</param>
  public MessageJsonContext(JsonSerializerOptions options) : base(options) { }

  /// <inheritdoc/>
  protected override JsonSerializerOptions? GeneratedSerializerOptions => null;

  #region LAZY_FIELDS
  // Lazy-initialized fields for all JsonTypeInfo objects
  #endregion

  #region LAZY_PROPERTIES
  // Lazy-initialized properties for all JsonTypeInfo objects
  #endregion

  #region ASSEMBLY_AWARE_HELPER
  // Assembly-aware helper method for creating JsonSerializerOptions with all contexts
  #endregion

  #region GET_DISCOVERED_TYPE_INFO
  // GetTypeInfo implementation for discovered message types (ICommand, IEvent)
  // The manually-written partial class calls this from its GetTypeInfo override
  #endregion

  #region HELPER_METHODS
  // Generic helper methods for creating JsonTypeInfo objects
  #endregion

  #region GET_TYPE_INFO_BY_NAME
  // AOT-safe type name to JsonTypeInfo lookup using compile-time typeof() calls
  #endregion

  #region CORE_TYPE_FACTORIES
  // Factory methods for Whizbang core types (MessageId, CorrelationId, etc.)
  #endregion

  #region JSON_METADATA_SHARDS
  // The factories of every discovered type (messages, nested types, collections, enums, polymorphic bases and
  // MessageEnvelope<T>), spread over shard classes of bounded size, and the context's field for each shard
  #endregion
}
