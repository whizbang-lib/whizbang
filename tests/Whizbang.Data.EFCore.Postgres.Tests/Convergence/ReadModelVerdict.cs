// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Tests.Generated;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The read-model verdict (#3028 E, #3063): at quiescence a stream's records as live application left them equal the
/// records a rewind from each of its snapshots produces, and the records a rebuild produces. Each comparison is of every
/// record of the stream (its life key, when it was deleted, and its document), so a missing, extra or different life
/// fails it.
/// </summary>
internal sealed class ReadModelVerdict {
  private ReadModelVerdict(IReadOnlyList<StoredLife> live) => Live = live;

  /// <summary>The records live application left.</summary>
  public IReadOnlyList<StoredLife> Live { get; }

  /// <summary>Each rewind's records that differ from live, named by the snapshot event it started from.</summary>
  public List<string> Differences { get; } = [];

  /// <summary>How many snapshots a rewind started from.</summary>
  public int RewoundSnapshots { get; private set; }

  /// <summary>Whether every rewind and the rebuild produced the live records.</summary>
  public bool Converges => Differences.Count == 0;

  /// <summary>
  /// Takes the verdict for the orders perspective's <paramref name="streamId"/>: live, a rewind from each snapshot (the
  /// event after it triggers the rewind, so the latest snapshot before the trigger is that one), then a rebuild.
  /// </summary>
  public static async Task<ReadModelVerdict> OfOrdersAsync(
      LivesDatabase db, Guid streamId, IReadOnlyList<MessageEnvelope<IEvent>> history) {
    var verdict = new ReadModelVerdict(await db.LivesAsync(LivesDatabase.ORDER_TABLE, streamId));
    var snapshots = await _snapshotEventsAsync(db, streamId);
    foreach (var snapshot in snapshots) {
      var at = history.ToList().FindIndex(e => e.MessageId.Value == snapshot);
      if (at < 0 || at == history.Count - 1) {
        continue;
      }
      await using (var runner = await OrdersRunner.CreateAsync(db)) {
        await runner.Runner.RewindAndRunAsync(streamId, LivesDatabase.ORDERS, history[at + 1].MessageId.Value);
      }
      verdict.RewoundSnapshots++;
      verdict._compare($"rewind from snapshot at event {at + 1} of {history.Count}",
        await db.LivesAsync(LivesDatabase.ORDER_TABLE, streamId));
    }
    // A rebuild runs as the rebuilder runs it, in the rebuild processing mode.
    var mode = ProcessingModeAccessor.Current;
    ProcessingModeAccessor.Current = ProcessingMode.Rebuild;
    try {
      await using var runner = await OrdersRunner.CreateAsync(db);
      await runner.Runner.RunRebuildAsync(streamId, LivesDatabase.ORDERS);
    } finally {
      ProcessingModeAccessor.Current = mode;
    }
    verdict._compare("rebuild", await db.LivesAsync(LivesDatabase.ORDER_TABLE, streamId));
    return verdict;
  }

  /// <summary>What the verdict found, for an assertion message.</summary>
  public override string ToString() =>
    $"live: [{string.Join("; ", Live.Select(_describe))}]; {RewoundSnapshots} rewind(s); differences: "
      + (Differences.Count == 0 ? "none" : string.Join(" | ", Differences));

  private void _compare(string what, IReadOnlyList<StoredLife> produced) {
    if (!produced.SequenceEqual(Live)) {
      Differences.Add($"{what}: [{string.Join("; ", produced.Select(_describe))}]");
    }
  }

  private static string _describe(StoredLife life) => $"{life.DeletedId} at {life.DeletedAt:O} {life.Data}";

  private static async Task<List<Guid>> _snapshotEventsAsync(LivesDatabase db, Guid streamId) {
    await using var connection = new NpgsqlConnection(db.ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(
      "SELECT snapshot_event_id FROM wh_perspective_snapshots WHERE stream_id = @s AND perspective_name = @p ORDER BY snapshot_event_id",
      connection);
    command.Parameters.AddWithValue("s", streamId);
    command.Parameters.AddWithValue("p", LivesDatabase.ORDERS);
    await using var reader = await command.ExecuteReaderAsync();
    var events = new List<Guid>();
    while (await reader.ReadAsync()) {
      events.Add(reader.GetGuid(0));
    }
    return events;
  }
}

/// <summary>
/// The orders perspective's generated runner over a <see cref="LivesDatabase"/>, with snapshots after every event so a
/// verdict has a snapshot to rewind from at each point of the history. One runner applies a whole live history, as a
/// host keeps it.
/// </summary>
internal sealed class OrdersRunner : IAsyncDisposable {
  private readonly ServiceProvider _services;
  private readonly AsyncServiceScope _scope;
  private readonly NpgsqlDataSource _dataSource;

  private OrdersRunner(ServiceProvider services, AsyncServiceScope scope, NpgsqlDataSource dataSource, LivesOrdersRunner runner) {
    _services = services;
    _scope = scope;
    _dataSource = dataSource;
    Runner = runner;
  }

  /// <summary>The runner.</summary>
  public LivesOrdersRunner Runner { get; }

  /// <summary>Creates the runner.</summary>
  public static Task<OrdersRunner> CreateAsync(LivesDatabase db) {
    var dataSource = NpgsqlDataSource.Create(db.ConnectionString);
    var services = db.Services();
    var scope = services.CreateAsyncScope();
    var sp = scope.ServiceProvider;
    var runner = new LivesOrdersRunner(
      sp, sp.GetRequiredService<ILogger<LivesOrdersRunner>>(), db.Events, sp.GetRequiredService<IPerspectiveStore<LivesOrder>>(),
      sp.GetRequiredService<IServiceScopeFactory>(),
      snapshotStore: new EFCorePerspectiveSnapshotStore(dataSource),
      snapshotOptions: Microsoft.Extensions.Options.Options.Create(new PerspectiveSnapshotOptions {
        Enabled = true,
        SnapshotEveryNEvents = 1,
        MaxSnapshotsPerStream = 100
      }));
    return Task.FromResult(new OrdersRunner(services, scope, dataSource, runner));
  }

  /// <summary>Applies <paramref name="batches"/> in order, each from the cursor the last one reported.</summary>
  public async Task<Guid?> LiveAsync(Guid streamId, Guid? cursor, params MessageEnvelope<IEvent>[][] batches) {
    foreach (var batch in batches) {
      cursor = (await Runner.RunWithEventsAsync(streamId, LivesDatabase.ORDERS, cursor, batch)).LastEventId;
    }
    return cursor;
  }

  /// <inheritdoc />
  public async ValueTask DisposeAsync() {
    await _scope.DisposeAsync();
    await _services.DisposeAsync();
    await _dataSource.DisposeAsync();
  }
}
