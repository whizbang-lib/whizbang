// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Whizbang.Core;
using Whizbang.Core.Serialization;

namespace Whizbang.Data.EFCore.Postgres.Configuration;

/// <summary>
/// Converts the framework's own jsonb documents (envelope metadata, inbox and outbox message data, service instance
/// metadata) to and from their stored text with the source-generated serializer, in the wire's form.
/// </summary>
/// <remarks>
/// <para>
/// These columns were mapped as plain objects to <c>jsonb</c>, which Npgsql serializes only when the data source has
/// <c>EnableDynamicJson</c>: a reflection-based serializer that is <c>[RequiresDynamicCode]</c>, raises IL2026 and
/// IL3050 in every consumer, and cannot run under native AOT (#3105). Bound here explicitly, a column is written and
/// read through the same options the data source was configured with, the default profile of the serialization
/// registry, so what is stored does not change.
/// </para>
/// <para>
/// Public because a compiled model, generated into the consumer's assembly by <c>dotnet ef dbcontext optimize</c>,
/// re-creates these converters by calling these methods.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Aot/InfrastructureDocumentSerializationTests.cs</tests>
public static class InfrastructureDocumentSerialization {
  private static readonly Lock _gate = new();
  private static long _builtForGeneration = -1;
  private static JsonSerializerOptions? _built;

  /// <summary>
  /// The options the documents are written and read with: the registry's combined options for the default profile,
  /// reused until the registry changes.
  /// </summary>
  public static JsonSerializerOptions Options {
    get {
      var generation = JsonContextRegistry.Generation;
      lock (_gate) {
        if (_built is null || _builtForGeneration != generation) {
          _built = JsonContextRegistry.CreateCombinedOptions();
          _builtForGeneration = generation;
        }
        return _built;
      }
    }
  }

  /// <summary>A converter for a document column of type <typeparamref name="T"/>.</summary>
  /// <typeparam name="T">The document's type.</typeparam>
  /// <returns>The converter.</returns>
  public static ValueConverter<T, string> ConverterFor<T>() where T : class =>
    new(document => Serialize(document), stored => Deserialize<T>(stored));

  /// <summary>
  /// A converter for an optional document column of type <typeparamref name="T"/>: the JSON value <c>null</c> reads as
  /// no document, as Npgsql's dynamic JSON read it. A row can hold it: an inbox or outbox scope written without one.
  /// </summary>
  /// <typeparam name="T">The document's type.</typeparam>
  /// <returns>The converter.</returns>
  public static ValueConverter<T?, string> OptionalConverterFor<T>() where T : class =>
    // Entity Framework writes SQL NULL for a null document and never hands it to a converter.
    new(document => Serialize(document!), stored => DeserializeOptional<T>(stored));

  /// <summary>Reads an optional document from its stored text; the JSON value <c>null</c> is no document.</summary>
  /// <typeparam name="T">The document's type.</typeparam>
  /// <param name="stored">The JSON text.</param>
  /// <returns>The document, or null.</returns>
  public static T? DeserializeOptional<T>(string stored) where T : class =>
    JsonSerializer.Deserialize(stored, _typeInfo<T>());

  /// <summary>Serializes a document to its stored text.</summary>
  /// <typeparam name="T">The document's type.</typeparam>
  /// <param name="document">The document.</param>
  /// <returns>The JSON text.</returns>
  public static string Serialize<T>(T document) where T : class =>
    JsonSerializer.Serialize(document, _typeInfo<T>());

  /// <summary>Reads a document from its stored text.</summary>
  /// <typeparam name="T">The document's type.</typeparam>
  /// <param name="stored">The JSON text.</param>
  /// <returns>The document.</returns>
  /// <exception cref="JsonException">The stored text is JSON <c>null</c>, which no document is.</exception>
  public static T Deserialize<T>(string stored) where T : class =>
    JsonSerializer.Deserialize(stored, _typeInfo<T>())
      ?? throw new JsonException($"A stored {TypeNameFormatter.ForLog(typeof(T))} document was null, which no document is");

  private static JsonTypeInfo<T> _typeInfo<T>() => (JsonTypeInfo<T>)Options.GetTypeInfo(typeof(T));
}
