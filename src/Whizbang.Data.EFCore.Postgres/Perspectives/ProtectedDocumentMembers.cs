// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.Json;
using Whizbang.Core;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Entity Framework's side of protected perspective documents (#2918): every protected member a model's document maps is
/// read through <see cref="ProtectedDocuments.Read{T}"/>, so a lens query materializes a sealed member in plaintext (or
/// redacted, once its key is destroyed) and reads a member stored in either form. Called by every generated perspective
/// context's <c>OnModelCreating</c>.
/// </summary>
/// <remarks>
/// <para>
/// A protected member must be a scalar the document maps. One promoted to a column (<c>[PhysicalField]</c>, a split
/// model) or one that is itself an object is refused when the model is built, naming it: its value would be written
/// somewhere the sealing converter does not reach.
/// </para>
/// <para>
/// Entity Framework never writes a protected member: perspective documents are written by the perspective pipeline, which
/// seals them. A document Entity Framework tries to write with one throws rather than store it in plaintext.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#protected-projections</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedProjectionsTests.cs</tests>
public static class ProtectedDocumentMembers {
  /// <summary>Gives every protected member the model's documents map the protected reader.</summary>
  /// <param name="modelBuilder">The builder, after every entity and complex property is configured.</param>
  /// <exception cref="ProtectedDataException">A protected member is not a scalar the document maps.</exception>
  public static void Apply(ModelBuilder modelBuilder) {
    ArgumentNullException.ThrowIfNull(modelBuilder);
    var documents = modelBuilder.Model.GetEntityTypes()
      .SelectMany(static entityType => entityType.GetComplexProperties())
      .Select(static complex => complex.ComplexType)
      .Where(static document => document.IsMappedToJson());
    foreach (var document in documents) {
      _apply(document);
    }
  }

  /// <summary>
  /// Gives every protected member the protected reader again once the model is finalized, after the canonical temporal
  /// convention, which would otherwise put its own reader back on a protected date or time.
  /// </summary>
  internal static void ApplyFinal(IConventionModel model) {
    foreach (var document in model.GetEntityTypes()
        .SelectMany(static entityType => entityType.GetComplexProperties())
        .Select(static complex => complex.ComplexType)
        .Where(static document => document.IsMappedToJson())) {
      foreach (var name in ProtectedTypes.MembersOf(document.ClrType).Select(static member => member.Name)) {
        if (document.FindProperty(name) is { } property && _readerFor(property) is { } reader) {
          property.SetJsonValueReaderWriterType(reader, fromDataAnnotation: true);
        }
      }
    }
  }

  // The protected reader for a mapped member: by temporal kind, else by stored type; null when none reads it.
  private static Type? _readerFor(IReadOnlyProperty property) =>
    CanonicalTemporalConvention.KindOf(property.ClrType) is { } kind
      ? ProtectedJsonValueReaderWriter.TypeFor(kind)
      : ProtectedJsonValueReaderWriter.TypeFor(property.GetValueConverter()?.ProviderClrType ?? property.ClrType);

  private static void _apply(IMutableComplexType document) {
    foreach (var name in ProtectedTypes.MembersOf(document.ClrType).Select(static member => member.Name)) {
      var property = document.FindProperty(name) ?? throw new ProtectedDataException(
        $"{TypeNameFormatter.DisplayName(document.ClrType)}.{name} is protected, but its document does not map it as a "
        + "value: a protected member is a scalar stored in the document, never a promoted column ([PhysicalField]) or a "
        + "nested object, which the sealing converter does not reach.");
      var stored = property.GetValueConverter()?.ProviderClrType ?? property.ClrType;
      // A date or time is stored as its canonical number; its reader redacts to the number of the member's own default.
      property.SetJsonValueReaderWriterType(_readerFor(property) ?? throw new ProtectedDataException(
        $"{TypeNameFormatter.DisplayName(document.ClrType)}.{name} is protected, but a protected member of type "
        + $"{TypeNameFormatter.DisplayName(stored)} is not supported in a document: protect a string, a number, a Boolean, a "
        + "Guid, a date or a time."));
    }
  }

  /// <summary>
  /// Names the service's keys for the rest of this flow from <paramref name="context"/>'s application services: what every
  /// lens query does before handing out a query, so the rows it materializes open their sealed members.
  /// </summary>
  /// <param name="context">The lens's context.</param>
  internal static void UseKeysOf(DbContext context) {
    // A context with no application services, or services that register no leases, leaves the flow's keys as they are.
    if (context.GetService<IDbContextOptions>().FindExtension<CoreOptionsExtension>()?.ApplicationServiceProvider is { } services
        && services.GetService(typeof(ProtectedPayloadLeases)) is ProtectedPayloadLeases leases) {
      ProtectedDocuments.Use(leases);
    }
  }
}

/// <summary>Entity Framework's reader of a protected document member: sealed or plaintext, through the one reading rule.</summary>
/// <docs>fundamentals/security/subject-data-protection#protected-projections</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedProjectionsTests.cs</tests>
public static class ProtectedJsonValueReaderWriter {
  private static readonly Dictionary<Type, Type> _byStoredType = new() {
    [typeof(string)] = typeof(ProtectedJsonValueReaderWriter<string>),
    [typeof(bool)] = typeof(ProtectedJsonValueReaderWriter<bool>),
    [typeof(byte)] = typeof(ProtectedJsonValueReaderWriter<byte>),
    [typeof(short)] = typeof(ProtectedJsonValueReaderWriter<short>),
    [typeof(int)] = typeof(ProtectedJsonValueReaderWriter<int>),
    [typeof(long)] = typeof(ProtectedJsonValueReaderWriter<long>),
    [typeof(float)] = typeof(ProtectedJsonValueReaderWriter<float>),
    [typeof(double)] = typeof(ProtectedJsonValueReaderWriter<double>),
    [typeof(decimal)] = typeof(ProtectedJsonValueReaderWriter<decimal>),
    [typeof(Guid)] = typeof(ProtectedJsonValueReaderWriter<Guid>),
  };

  /// <summary>
  /// The reader for a member stored as <paramref name="storedType"/> (its value converter's provider type, or its own), or
  /// <see langword="null"/> when protected members of that type are not supported.
  /// </summary>
  /// <param name="storedType">The member's stored type; an optional value type is read as its underlying type.</param>
  /// <returns>The reader's type, or <see langword="null"/>.</returns>
  public static Type? TypeFor(Type storedType) {
    ArgumentNullException.ThrowIfNull(storedType);
    return _byStoredType.GetValueOrDefault(Nullable.GetUnderlyingType(storedType) ?? storedType);
  }

  /// <summary>
  /// The reader for a date or time member. Entity Framework reads a document's date or time with a reader of the member's
  /// own type over its canonical number, so the protected one reads the member's type too, and a value whose key was
  /// destroyed reads as that type's default (<see cref="DateTime.MinValue"/>, never the epoch).
  /// </summary>
  /// <param name="kind">The member's temporal kind.</param>
  /// <returns>The reader's type.</returns>
  public static Type TypeFor(StoredTemporalKind kind) => kind switch {
    StoredTemporalKind.Instant => typeof(ProtectedJsonValueReaderWriter<DateTime>),
    StoredTemporalKind.OffsetInstant => typeof(ProtectedJsonValueReaderWriter<DateTimeOffset>),
    StoredTemporalKind.Day => typeof(ProtectedJsonValueReaderWriter<DateOnly>),
    StoredTemporalKind.TimeOfDay => typeof(ProtectedJsonValueReaderWriter<TimeOnly>),
    _ => typeof(ProtectedJsonValueReaderWriter<TimeSpan>),
  };
}

/// <summary>Entity Framework's reader of a protected document member stored as <typeparamref name="T"/>.</summary>
/// <typeparam name="T">The member's stored type.</typeparam>
/// <docs>fundamentals/security/subject-data-protection#protected-projections</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedProjectionsTests.cs</tests>
[SuppressMessage("Design", "CA1000:Do not declare static members on generic types",
  Justification = "Entity Framework's reader/writers are built per closed stored type, found through Instance")]
public sealed class ProtectedJsonValueReaderWriter<T> : JsonValueReaderWriter<T> {
  /// <summary>The single instance Entity Framework uses.</summary>
  public static ProtectedJsonValueReaderWriter<T> Instance { get; } = new();

  private ProtectedJsonValueReaderWriter() {
  }

  /// <inheritdoc/>
  public override T FromJsonTyped(ref Utf8JsonReaderManager manager, object? existingObject = null) {
    var buffer = new ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(buffer)) {
      JsonTokenCopy.CopyValue(ref manager, writer);
    }
    using var stored = JsonDocument.Parse(buffer.WrittenMemory);
    // A value whose key was destroyed reads as the type's default.
    return ProtectedDocuments.Read(stored.RootElement, (JsonTypeInfo<T>)PerspectiveDocumentSerialization.Options.GetTypeInfo(typeof(T)))!;
  }

  /// <inheritdoc/>
  public override void ToJsonTyped(Utf8JsonWriter writer, T value) =>
    throw new ProtectedDataException(
      "Entity Framework was asked to write a protected perspective document member. Perspective documents are written by "
      + "the perspective pipeline, which seals their protected members; a document is never written with one in plaintext.");

  /// <inheritdoc/>
  public override Expression ConstructorExpression =>
    Expression.Property(null, typeof(ProtectedJsonValueReaderWriter<T>), nameof(Instance));
}

/// <summary>
/// Adds the finalizing convention that gives protected document members their reader after every other convention, the
/// canonical temporal one included (#2918).
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#protected-projections</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/DataProtection/ProtectedProjectionsTests.cs</tests>
public sealed class ProtectedDocumentMembersConventionSetPlugin : IConventionSetPlugin {
  /// <inheritdoc/>
  public ConventionSet ModifyConventions(ConventionSet conventionSet) {
    ArgumentNullException.ThrowIfNull(conventionSet);
    conventionSet.ModelFinalizingConventions.Add(new Convention());
    return conventionSet;
  }

  private sealed class Convention : IModelFinalizingConvention {
    public void ProcessModelFinalizing(IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context) =>
      ProtectedDocumentMembers.ApplyFinal(modelBuilder.Metadata);
  }
}
