// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage.Json;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// Reads and writes every <see cref="JsonElement"/> member of a perspective document as the JSON value it holds, at
/// whatever depth Entity Framework maps it (#3210).
/// </summary>
/// <remarks>
/// <para>
/// The Npgsql provider maps a <see cref="JsonElement"/> to a jsonb column, and its mapping has no reader for one inside a
/// document, so every query over a model holding one failed while it was compiled. This names a reader/writer of its own on each such member. A <see cref="JsonElement"/>
/// mapped to a column of its own is left alone.
/// </para>
/// <para>
/// Applied twice, as <see cref="CanonicalTemporalConvention"/> is: the convention rides the Whizbang options extension,
/// and the generated <c>OnModelCreating</c> calls <see cref="Apply"/> for a context built without it. A member that
/// already has a reader/writer or a value converter keeps it.
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/dictionary-members</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/JsonElementMemberStorageTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/JsonElementMemberConventionTests.cs</tests>
public sealed class JsonElementMemberConvention : IModelFinalizingConvention {
  // upstream-workaround: npgsql/efcore.pg#4213. As for the event body: the Npgsql provider renders a required
  // JsonElement's default sentinel as JsonDocument.Parse(""), which throws while a compiled model loads (#3327); an empty
  // object renders as JSON. A sentinel marks a value as unset for value generation and store defaults only, and a
  // document member has neither.
  private static readonly JsonElement _requiredSentinel = JsonElement.Parse("{}");

  /// <inheritdoc/>
  public void ProcessModelFinalizing(
      IConventionModelBuilder modelBuilder, IConventionContext<IConventionModelBuilder> context) {
    ArgumentNullException.ThrowIfNull(modelBuilder);
    // The model under construction is one object behind both views, until it is finalized.
    _apply((IMutableModel)modelBuilder.Metadata);
  }

  /// <summary>Gives every <see cref="JsonElement"/> member the model maps into a document its reader/writer.</summary>
  /// <param name="modelBuilder">The builder, after every entity and complex property is configured.</param>
  public static void Apply(ModelBuilder modelBuilder) {
    ArgumentNullException.ThrowIfNull(modelBuilder);
    _apply(modelBuilder.Model);
  }

  private static void _apply(IMutableModel model) {
    foreach (var complexType in model.GetEntityTypes().SelectMany(e => e.GetComplexProperties()).Select(c => c.ComplexType)
        .Where(c => c.IsMappedToJson())) {
      _apply(complexType);
    }
  }

  // Everything beneath a document is in it: Entity Framework maps a document at an entity's own complex property only.
  private static void _apply(IMutableComplexType document) {
    foreach (var property in document.GetProperties()) {
      _applyProperty(property);
    }

    foreach (var nested in document.GetComplexProperties().Select(c => c.ComplexType)) {
      _apply(nested);
    }
  }

  private static void _applyProperty(IMutableProperty property) {
    if (!_isJson(property.ClrType) || property.GetValueConverter() is not null || property.GetJsonValueReaderWriter() is not null) {
      return;
    }

    property.SetJsonValueReaderWriterType(typeof(JsonElementMemberReaderWriter));
    if (!property.IsNullable) {
      property.Sentinel = _requiredSentinel;
    }
  }

  private static bool _isJson(Type type) => type == typeof(JsonElement) || type == typeof(JsonElement?);
}

/// <summary>
/// Adds <see cref="JsonElementMemberConvention"/> to the convention set of every context that carries the Whizbang options
/// extension.
/// </summary>
/// <docs>fundamentals/perspectives/dictionary-members</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/JsonElementMemberStorageTests.cs</tests>
public sealed class JsonElementMemberConventionSetPlugin : IConventionSetPlugin {
  /// <inheritdoc/>
  public ConventionSet ModifyConventions(ConventionSet conventionSet) {
    ArgumentNullException.ThrowIfNull(conventionSet);
    conventionSet.ModelFinalizingConventions.Add(new JsonElementMemberConvention());
    return conventionSet;
  }
}

/// <summary>Entity Framework's JSON reader/writer for a <see cref="JsonElement"/> inside a perspective document.</summary>
/// <remarks>
/// <para>
/// Entity Framework reads a document a buffer at a time, so a value may not be whole in the reader. Its tokens are copied
/// into a buffer of their own, then parsed from there; the element owns its memory and outlives the row's reader.
/// </para>
/// <para>
/// Public and top-level with a static <see cref="Instance"/>, which is how a compiled model names it (#3320).
/// </para>
/// </remarks>
/// <docs>fundamentals/perspectives/dictionary-members</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/JsonElementMemberStorageTests.cs</tests>
public sealed class JsonElementMemberReaderWriter : JsonValueReaderWriter<JsonElement> {
  /// <summary>The single instance Entity Framework uses.</summary>
  public static JsonElementMemberReaderWriter Instance { get; } = new();

  private JsonElementMemberReaderWriter() {
  }

  /// <inheritdoc/>
  public override JsonElement FromJsonTyped(ref Utf8JsonReaderManager manager, object? existingObject = null) {
    var buffer = new ArrayBufferWriter<byte>();
    using (var writer = new Utf8JsonWriter(buffer)) {
      JsonTokenCopy.CopyValue(ref manager, writer);
    }
    return JsonElement.Parse(buffer.WrittenSpan);
  }

  /// <inheritdoc/>
  public override void ToJsonTyped(Utf8JsonWriter writer, JsonElement value) => value.WriteTo(writer);

  /// <inheritdoc/>
  public override Expression ConstructorExpression =>
    Expression.Property(null, typeof(JsonElementMemberReaderWriter), nameof(Instance));
}
