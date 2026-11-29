// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Perspectives;

// The issue's scenario (#2640): a list of rows per stream whose command receptors enforce a limit. Each receptor reads
// the stream's model through IStreamModel, which folds the stream's events onto the stored row, so a command sent
// right after another sees the other's event whether or not the perspective has applied it. The namespace is an owned
// domain of the test host, so the commands are handled in process.

namespace Whizbang.Data.EFCore.Postgres.Tests.StreamModels;

/// <summary>A stream's rows.</summary>
[SuppressIndexAdvisory("test fixture; the table holds a handful of rows")]
public sealed class RowList {
  [StreamId]
  public Guid ListId { get; init; }

  public List<string> Rows { get; init; } = [];
}

public sealed record RowAdded : IEvent {
  [StreamId]
  public Guid ListId { get; init; }

  public string Row { get; init; } = "";
}

public sealed record RowRemoved : IEvent {
  [StreamId]
  public Guid ListId { get; init; }

  public string Row { get; init; } = "";
}

public sealed record AddRow : ICommand {
  [StreamId]
  public Guid ListId { get; init; }

  public string Row { get; init; } = "";
}

public sealed record RemoveRow : ICommand {
  [StreamId]
  public Guid ListId { get; init; }

  public string Row { get; init; } = "";
}

/// <summary>The rows of each list.</summary>
public sealed class RowListPerspective : IPerspectiveFor<RowList, RowAdded, RowRemoved> {
  public RowList Apply(RowList currentData, RowAdded @event) =>
    new() { ListId = @event.ListId, Rows = [.. currentData.Rows, @event.Row] };

  public RowList Apply(RowList currentData, RowRemoved @event) =>
    new() { ListId = @event.ListId, Rows = [.. currentData.Rows.Where(r => r != @event.Row)] };
}

/// <summary>Adds a row, refusing one past the limit.</summary>
public sealed class AddRowReceptor(IStreamModel<RowList> lists) : IReceptor<AddRow, RowAdded> {
  public const int LIMIT = 2;

  public async ValueTask<RowAdded> HandleAsync(AddRow message, CancellationToken cancellationToken = default) {
    var list = await lists.GetAsync(message.ListId, cancellationToken);
    if (list is { Rows.Count: >= LIMIT }) {
      throw new InvalidOperationException($"The list already holds {LIMIT} rows.");
    }
    return new RowAdded { ListId = message.ListId, Row = message.Row };
  }
}

/// <summary>Removes a row, refusing one the list does not hold.</summary>
public sealed class RemoveRowReceptor(IStreamModel<RowList> lists) : IReceptor<RemoveRow, RowRemoved> {
  public async ValueTask<RowRemoved> HandleAsync(RemoveRow message, CancellationToken cancellationToken = default) {
    var list = await lists.GetAsync(message.ListId, cancellationToken);
    if (list?.Rows.Contains(message.Row) != true) {
      throw new InvalidOperationException($"The list holds no row '{message.Row}'.");
    }
    return new RowRemoved { ListId = message.ListId, Row = message.Row };
  }
}
