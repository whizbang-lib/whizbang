// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>A Split model with a shared vector field (#2629), applied through the generated runner and the Dapper store.</summary>
public class DapperSharedVectorPerspective :
    IPerspectiveFor<DapperSharedVectorModel, DapperSharedVectorEmbedded>,
    IPerspectiveFor<DapperSharedVectorModel, DapperSharedVectorRetitled> {

  public DapperSharedVectorModel Apply(DapperSharedVectorModel currentData, DapperSharedVectorEmbedded @event) =>
    currentData with { Id = @event.StreamId, Embedding = @event.Embedding };

  public DapperSharedVectorModel Apply(DapperSharedVectorModel currentData, DapperSharedVectorRetitled @event) =>
    currentData with { Title = @event.Title };
}

[PerspectiveStorage(FieldStorageMode.Split)]
public record DapperSharedVectorModel {
  [StreamId]
  public Guid Id { get; init; }

  [VectorField(3, Shared = true)]
  public float[]? Embedding { get; init; }

  public string? Title { get; init; }
}

public record DapperSharedVectorEmbedded : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public float[]? Embedding { get; init; }
}

public record DapperSharedVectorRetitled : IEvent {
  [StreamId]
  public required Guid StreamId { get; init; }
  public required string Title { get; init; }
}

[JsonSerializable(typeof(DapperSharedVectorModel))]
[JsonSerializable(typeof(PerspectiveScope))]
internal sealed partial class DapperSharedVectorJsonContext : JsonSerializerContext;
