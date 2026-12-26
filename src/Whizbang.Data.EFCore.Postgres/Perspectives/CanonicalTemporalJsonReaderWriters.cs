// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.Storage.Json;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Entity Framework's JSON reader/writers for the canonical temporal form, one per kind, each
/// reading through <see cref="CanonicalTemporalReaders"/>.
/// </summary>
/// <remarks>
/// <para>
/// A value conversion tells Entity Framework what a temporal is stored as; it does not decide how
/// the stored value is read out of the document. Left to itself, Entity Framework reads the number
/// with its own integer reader, which refuses a rendering the serializer's readers would take and
/// refuses an unexpected token with a generic error naming the token and nothing else. These put
/// the serializer's reader on the mapped path, so a mapped document is read exactly as an opaque
/// one is and refused in the same words, which is what lets a failure be classified downstream.
/// </para>
/// <para>
/// Writing is the number in the canonical unit, the same value the conversion produces.
/// </para>
/// <para>
/// Each reader/writer is a public top-level type with a public static <c>Instance</c> (#3320). A compiled model
/// (<c>dotnet ef dbcontext optimize</c>) names a reader/writer by its type and writes <c>Type.Instance</c> only when
/// the type is public and top-level (<see cref="Type.IsPublic"/>, which is false for a nested type); otherwise it
/// writes <c>new Type()</c>, which a private constructor refuses (CS1729) and every perspective row needs, since the
/// row's metadata carries a timestamp. <c>ConstructorExpression</c> is not used there. Nested in this class, they
/// stopped the consumer's build. Reported upstream as dotnet/efcore#40188; top-level types need no change when it is
/// fixed.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/CanonicalTemporalConventionTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/QueryTranslation/CanonicalTemporalStorageTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.CompiledModel.Tests/CompiledModelCompilationTests.cs</tests>
public static class CanonicalTemporalJsonReaderWriters {
  /// <summary>The reader/writer for a kind, or null when the kind is none.</summary>
  /// <param name="kind">The temporal kind.</param>
  /// <returns>The reader/writer type Entity Framework instantiates, or <see langword="null"/>.</returns>
  public static Type? TypeFor(StoredTemporalKind? kind) => kind switch {
    StoredTemporalKind.Instant => typeof(CanonicalInstantJsonReaderWriter),
    StoredTemporalKind.OffsetInstant => typeof(CanonicalOffsetInstantJsonReaderWriter),
    StoredTemporalKind.Day => typeof(CanonicalDayJsonReaderWriter),
    StoredTemporalKind.TimeOfDay => typeof(CanonicalTimeOfDayJsonReaderWriter),
    StoredTemporalKind.Duration => typeof(CanonicalDurationJsonReaderWriter),
    _ => null,
  };
}

/// <summary>An instant, as microseconds since the Unix epoch.</summary>
/// <remarks>The reader/writer <see cref="CanonicalTemporalJsonReaderWriters.TypeFor"/> names for <see cref="StoredTemporalKind.Instant"/>.</remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
public sealed class CanonicalInstantJsonReaderWriter : JsonValueReaderWriter<DateTime> {
  /// <summary>The single instance Entity Framework uses.</summary>
  public static CanonicalInstantJsonReaderWriter Instance { get; } = new();

  private CanonicalInstantJsonReaderWriter() {
  }

  /// <inheritdoc/>
  public override DateTime FromJsonTyped(ref Utf8JsonReaderManager manager, object? existingObject = null) =>
    CanonicalTemporalReaders.Instant(ref manager.CurrentReader);

  /// <inheritdoc/>
  public override void ToJsonTyped(Utf8JsonWriter writer, DateTime value) =>
    writer.WriteNumberValue(CanonicalTemporalFormat.ToEpochMicroseconds(value));

  /// <inheritdoc/>
  public override Expression ConstructorExpression =>
    Expression.Property(null, typeof(CanonicalInstantJsonReaderWriter), nameof(Instance));
}

/// <summary>An instant carrying an offset, reduced to the instant it names.</summary>
/// <remarks>The reader/writer <see cref="CanonicalTemporalJsonReaderWriters.TypeFor"/> names for <see cref="StoredTemporalKind.OffsetInstant"/>.</remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
public sealed class CanonicalOffsetInstantJsonReaderWriter : JsonValueReaderWriter<DateTimeOffset> {
  /// <summary>The single instance Entity Framework uses.</summary>
  public static CanonicalOffsetInstantJsonReaderWriter Instance { get; } = new();

  private CanonicalOffsetInstantJsonReaderWriter() {
  }

  /// <inheritdoc/>
  public override DateTimeOffset FromJsonTyped(ref Utf8JsonReaderManager manager, object? existingObject = null) =>
    CanonicalTemporalReaders.OffsetInstant(ref manager.CurrentReader);

  /// <inheritdoc/>
  public override void ToJsonTyped(Utf8JsonWriter writer, DateTimeOffset value) =>
    writer.WriteNumberValue(CanonicalTemporalFormat.ToEpochMicroseconds(value));

  /// <inheritdoc/>
  public override Expression ConstructorExpression =>
    Expression.Property(null, typeof(CanonicalOffsetInstantJsonReaderWriter), nameof(Instance));
}

/// <summary>A date without a time, as microseconds since the Unix epoch at its midnight.</summary>
/// <remarks>The reader/writer <see cref="CanonicalTemporalJsonReaderWriters.TypeFor"/> names for <see cref="StoredTemporalKind.Day"/>.</remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
public sealed class CanonicalDayJsonReaderWriter : JsonValueReaderWriter<DateOnly> {
  /// <summary>The single instance Entity Framework uses.</summary>
  public static CanonicalDayJsonReaderWriter Instance { get; } = new();

  private CanonicalDayJsonReaderWriter() {
  }

  /// <inheritdoc/>
  public override DateOnly FromJsonTyped(ref Utf8JsonReaderManager manager, object? existingObject = null) =>
    CanonicalTemporalReaders.Day(ref manager.CurrentReader);

  /// <inheritdoc/>
  public override void ToJsonTyped(Utf8JsonWriter writer, DateOnly value) =>
    writer.WriteNumberValue(CanonicalTemporalFormat.ToEpochMicroseconds(value));

  /// <inheritdoc/>
  public override Expression ConstructorExpression =>
    Expression.Property(null, typeof(CanonicalDayJsonReaderWriter), nameof(Instance));
}

/// <summary>A time of day, as microseconds since midnight.</summary>
/// <remarks>The reader/writer <see cref="CanonicalTemporalJsonReaderWriters.TypeFor"/> names for <see cref="StoredTemporalKind.TimeOfDay"/>.</remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
public sealed class CanonicalTimeOfDayJsonReaderWriter : JsonValueReaderWriter<TimeOnly> {
  /// <summary>The single instance Entity Framework uses.</summary>
  public static CanonicalTimeOfDayJsonReaderWriter Instance { get; } = new();

  private CanonicalTimeOfDayJsonReaderWriter() {
  }

  /// <inheritdoc/>
  public override TimeOnly FromJsonTyped(ref Utf8JsonReaderManager manager, object? existingObject = null) =>
    CanonicalTemporalReaders.TimeOfDay(ref manager.CurrentReader);

  /// <inheritdoc/>
  public override void ToJsonTyped(Utf8JsonWriter writer, TimeOnly value) =>
    writer.WriteNumberValue(CanonicalTemporalFormat.ToMicrosecondsOfDay(value));

  /// <inheritdoc/>
  public override Expression ConstructorExpression =>
    Expression.Property(null, typeof(CanonicalTimeOfDayJsonReaderWriter), nameof(Instance));
}

/// <summary>A duration, as microseconds.</summary>
/// <remarks>The reader/writer <see cref="CanonicalTemporalJsonReaderWriters.TypeFor"/> names for <see cref="StoredTemporalKind.Duration"/>.</remarks>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
public sealed class CanonicalDurationJsonReaderWriter : JsonValueReaderWriter<TimeSpan> {
  /// <summary>The single instance Entity Framework uses.</summary>
  public static CanonicalDurationJsonReaderWriter Instance { get; } = new();

  private CanonicalDurationJsonReaderWriter() {
  }

  /// <inheritdoc/>
  public override TimeSpan FromJsonTyped(ref Utf8JsonReaderManager manager, object? existingObject = null) =>
    CanonicalTemporalReaders.Duration(ref manager.CurrentReader);

  /// <inheritdoc/>
  public override void ToJsonTyped(Utf8JsonWriter writer, TimeSpan value) =>
    writer.WriteNumberValue(CanonicalTemporalFormat.ToMicroseconds(value));

  /// <inheritdoc/>
  public override Expression ConstructorExpression =>
    Expression.Property(null, typeof(CanonicalDurationJsonReaderWriter), nameof(Instance));
}
