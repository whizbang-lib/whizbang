// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// Marks a property of a keyed perspective's model as one part of its row key. The row's full key is the owning stream
/// (the model's <see cref="StreamIdAttribute"/> property), then each row-key part in <see cref="Order"/>.
/// </summary>
/// <remarks>
/// <para>
/// The generator gives each part a real, non-null column (its snake_case name) and makes the table's primary key the
/// stream followed by the parts in order: a model with <c>[RowKey(Order = 1)] LevelId</c> and
/// <c>[RowKey(Order = 2)] CriterionId</c> is keyed <c>(id, level_id, criterion_id)</c>, where <c>id</c> holds the stream.
/// The orders run 1, 2, 3 with no gap or repeat, and a part is a <see cref="Guid"/>, <see cref="string"/>,
/// <see cref="int"/> or <see cref="long"/> (WHIZ194).
/// </para>
/// <para>
/// The framework writes the key fields into a row after its <c>Apply</c>, so a row can never disagree with its key.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed record LevelCell {
///   [StreamId]          public Guid OwnerId { get; init; }
///   [RowKey(Order = 1)] public Guid LevelId { get; init; }
///   [RowKey(Order = 2)] public Guid CriterionId { get; init; }
///   public string Content { get; init; } = "";
/// }
/// </code>
/// </example>
/// <docs>fundamentals/perspectives/keyed-perspectives#model</docs>
/// <tests>tests/Whizbang.Generators.Tests/KeyedPerspectiveSchemaGenerationTests.cs:Schema_AKeyedModel_HasTheStreamThenTheRowKeyPartsAsItsPrimaryKeyAsync</tests>
[AttributeUsage(AttributeTargets.Property, AllowMultiple = false, Inherited = true)]
public sealed class RowKeyAttribute : Attribute {
  /// <summary>The part's position in the row key, from 1; the stream always comes first, before part 1.</summary>
  public int Order { get; set; }
}
