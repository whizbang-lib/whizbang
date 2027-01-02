// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;
using Whizbang.Data.EFCore.Postgres.Configuration;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// A context whose schema is named by a PostgreSQL reserved word, the natural name for the schema of a
/// service that owns orders. Written bare in SQL the name is a syntax error, so only quoted it is a schema.
/// </summary>
[WhizbangDbContext("reserved-word-schema", Schema = SCHEMA)]
public partial class ReservedWordSchemaDbContext(DbContextOptions<ReservedWordSchemaDbContext> options) : DbContext(options) {
  /// <summary>The schema this context migrates.</summary>
  public const string SCHEMA = "order";
}

/// <summary>
/// A context whose schema name has upper-case letters, a hyphen and a space. Written bare the name folds to
/// lower case and stops at the hyphen, so only quoted it names the schema that was created.
/// </summary>
[WhizbangDbContext("special-character-schema", Schema = SCHEMA)]
public partial class SpecialCharacterSchemaDbContext(DbContextOptions<SpecialCharacterSchemaDbContext> options) : DbContext(options) {
  /// <summary>The schema this context migrates.</summary>
  public const string SCHEMA = "Fleet-Orders 2";
}

/// <summary>An order read model, so each schema also holds a perspective table and its message associations.</summary>
public sealed record UnusualSchemaOrder {
  /// <summary>The order: the stream.</summary>
  [StreamId] public Guid OrderId { get; init; }

  /// <summary>The order's name.</summary>
  public string Name { get; init; } = "";
}

/// <summary>An order placed.</summary>
public sealed record UnusualSchemaOrderPlaced([property: StreamId] Guid OrderId, string Name) : IEvent;

/// <summary>The perspective over <see cref="UnusualSchemaOrder"/>, in both unusually named schemas.</summary>
[WhizbangPerspective("reserved-word-schema", "special-character-schema")]
public sealed class UnusualSchemaOrders : IPerspectiveFor<UnusualSchemaOrder, UnusualSchemaOrderPlaced> {
  /// <inheritdoc />
  public UnusualSchemaOrder Apply(UnusualSchemaOrder current, UnusualSchemaOrderPlaced eventData) =>
    new() { OrderId = eventData.OrderId, Name = eventData.Name };
}

/// <summary>
/// The model a work coordinator reads its schema from, for one of the unusually named schemas. The generated model
/// configuration is one per assembly and names one schema, so in this project a second generated context's model does
/// not name its own; these two name theirs, as the generated configuration does for a service's only context.
/// </summary>
public abstract class UnusualSchemaCoordinatorContext(DbContextOptions options, string schema) : DbContext(options) {
  /// <inheritdoc />
  protected override void OnModelCreating(ModelBuilder modelBuilder) {
    modelBuilder.HasDefaultSchema(schema);
    modelBuilder.ConfigureWhizbangInfrastructure(null);
  }
}

/// <summary>The coordinator's model over <see cref="ReservedWordSchemaDbContext.SCHEMA"/>.</summary>
public sealed class ReservedWordCoordinatorContext(DbContextOptions<ReservedWordCoordinatorContext> options)
  : UnusualSchemaCoordinatorContext(options, ReservedWordSchemaDbContext.SCHEMA);

/// <summary>The coordinator's model over <see cref="SpecialCharacterSchemaDbContext.SCHEMA"/>.</summary>
public sealed class SpecialCharacterCoordinatorContext(DbContextOptions<SpecialCharacterCoordinatorContext> options)
  : UnusualSchemaCoordinatorContext(options, SpecialCharacterSchemaDbContext.SCHEMA);
