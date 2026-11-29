// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Perspectives;

// Receptors that write to their own stream and then read it in the same body (#2640 with #2653): a receptor's writes
// are held until it returns, so the read sees them only because the fold reads what the open units of work hold. Each
// records what its read saw in the probe, so a test asserts on the read itself rather than on what was committed.

namespace Whizbang.Data.EFCore.Postgres.Tests.StreamModels;

/// <summary>Adds a row by publishing its event, then reads the list.</summary>
public sealed record AddRowAndRead : ICommand {
  [StreamId]
  public Guid ListId { get; init; }

  public string Row { get; init; } = "";
}

/// <summary>Adds a row by publishing its event, then has another receptor read the list through a local invoke.</summary>
public sealed record AddRowThenReadNested : ICommand {
  [StreamId]
  public Guid ListId { get; init; }

  public string Row { get; init; } = "";
}

/// <summary>Reads the list; invoked locally from inside another receptor.</summary>
public sealed record ReadRows : ICommand {
  [StreamId]
  public Guid ListId { get; init; }
}

/// <summary>Adds a row by publishing its event, reads the list, then refuses.</summary>
public sealed record AddRowThenRefuse : ICommand {
  [StreamId]
  public Guid ListId { get; init; }

  public string Row { get; init; } = "";
}

/// <summary>The rows each read saw, by list and in the order the reads ran.</summary>
public sealed class HeldReadProbe {
  private readonly Lock _gate = new();
  private readonly Dictionary<Guid, List<IReadOnlyList<string>?>> _reads = [];

  public void Record(Guid listId, RowList? list) {
    lock (_gate) {
      if (!_reads.TryGetValue(listId, out var reads)) {
        _reads[listId] = reads = [];
      }
      reads.Add(list?.Rows.ToList());
    }
  }

  public IReadOnlyList<IReadOnlyList<string>?> ReadsOf(Guid listId) {
    lock (_gate) {
      return _reads.TryGetValue(listId, out var reads) ? [.. reads] : [];
    }
  }
}

public sealed class AddRowAndReadReceptor(IDispatcher dispatcher, IStreamModel<RowList> lists, HeldReadProbe probe) : IReceptor<AddRowAndRead> {
  public async ValueTask HandleAsync(AddRowAndRead message, CancellationToken cancellationToken = default) {
    await dispatcher.PublishAsync(new RowAdded { ListId = message.ListId, Row = message.Row });
    probe.Record(message.ListId, await lists.GetAsync(message.ListId, cancellationToken));
  }
}

public sealed class AddRowThenReadNestedReceptor(IDispatcher dispatcher) : IReceptor<AddRowThenReadNested> {
  public async ValueTask HandleAsync(AddRowThenReadNested message, CancellationToken cancellationToken = default) {
    await dispatcher.PublishAsync(new RowAdded { ListId = message.ListId, Row = message.Row });
    await dispatcher.LocalInvokeAsync(new ReadRows { ListId = message.ListId });
  }
}

public sealed class ReadRowsReceptor(IStreamModel<RowList> lists, HeldReadProbe probe) : IReceptor<ReadRows> {
  public async ValueTask HandleAsync(ReadRows message, CancellationToken cancellationToken = default) =>
    probe.Record(message.ListId, await lists.GetAsync(message.ListId, cancellationToken));
}

public sealed class AddRowThenRefuseReceptor(IDispatcher dispatcher, IStreamModel<RowList> lists, HeldReadProbe probe) : IReceptor<AddRowThenRefuse> {
  public const string CODE = "list-closed";

  public async ValueTask HandleAsync(AddRowThenRefuse message, CancellationToken cancellationToken = default) {
    await dispatcher.PublishAsync(new RowAdded { ListId = message.ListId, Row = message.Row });
    probe.Record(message.ListId, await lists.GetAsync(message.ListId, cancellationToken));
    throw new CommandRefusedException(CODE, "The list is closed to new rows.");
  }
}
