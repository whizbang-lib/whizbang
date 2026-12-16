// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;

namespace Whizbang.Data.EFCore.Postgres.CompiledModel.Tests;

/// <summary>An event a perspective of the fixture context applies.</summary>
public record ParcelShipped : IEvent {
  /// <summary>The parcel's stream.</summary>
  [StreamId] public Guid ParcelId { get; init; }

  /// <summary>Where it went.</summary>
  public string Destination { get; init; } = string.Empty;
}

/// <summary>The perspective's model, stored as a jsonb document the containment rewrite filters.</summary>
public record ParcelView {
  /// <summary>The parcel's stream.</summary>
  [StreamId] public Guid ParcelId { get; init; }

  /// <summary>Where it went.</summary>
  public string Destination { get; init; } = string.Empty;
}

/// <summary>Gives the fixture context a perspective, so its model carries a perspective row as a generated one does.</summary>
public class ParcelPerspective : IPerspectiveFor<ParcelView, ParcelShipped> {
  /// <inheritdoc />
  public ParcelView Apply(ParcelView currentData, ParcelShipped eventData) =>
    currentData with { ParcelId = eventData.ParcelId, Destination = eventData.Destination };
}

/// <summary>A context the Whizbang generator configures: infrastructure tables, the perspective, the containment opt-in.</summary>
[WhizbangDbContext(Schema = "public")]
public partial class CompiledModelDbContext(DbContextOptions<CompiledModelDbContext> options) : DbContext(options);
