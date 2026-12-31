// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using Whizbang.Core;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Data.Postgres.Tests.StorageChangeSaves;

/// <summary>What <see cref="StorageFollowUpReceptor"/> emits for each object created.</summary>
public sealed record StorageFollowUpRecorded([property: StreamId] Guid ObjectStream, string Followed) : IEvent;

/// <summary>This service's own handler of a storage change, observed through <see cref="StorageHandlingProbe"/>.</summary>
public sealed class StorageFollowUpReceptor : IReceptor<StorageObjectCreated, StorageFollowUpRecorded> {
  /// <inheritdoc />
  public ValueTask<StorageFollowUpRecorded> HandleAsync(StorageObjectCreated message, CancellationToken cancellationToken = default) {
    StorageHandlingProbe.Of(message.ProviderEventId).Run();
    return ValueTask.FromResult(new StorageFollowUpRecorded(message.StreamId, message.ProviderEventId));
  }
}

/// <summary>
/// The storage change save step (#3241) against a real database and a real dispatcher: a change's event, its provider id and
/// the source's position are saved together or not at all, so a crash at any point, a redelivery and two callers at once
/// each leave exactly one event. Shared by the EF Core and Dapper test projects, each running them on its own driver.
/// </summary>
/// <remarks>
/// A crash is a real one: a trigger ends the server process that is writing, so the connection is lost in the middle of the
/// save, and the caller learns nothing about what was written.
/// </remarks>
internal static class StorageChangeSaveScenarios {
  private const string SOURCE = "feed";
  private const string CREATED = "%StorageObjectCreated%";
  private const string FOLLOWED = "%StorageFollowUpRecorded%";

  /// <summary>The tables the save writes: a crash can come while any of them is.</summary>
  public static readonly string[] WrittenTables =
    ["wh_outbox", "wh_event_store", "wh_inbox", "wh_storage_change_dispatched", "wh_storage_change_cursors"];

  /// <summary>A crash while <paramref name="table"/> is written leaves nothing behind, and the next read dispatches the change once.</summary>
  public static async Task ACrash_WhileATableIsWritten_LosesNothing_AndDispatchesOnceAsync(
      IServiceProvider services, string connectionString, string table, CancellationToken ct) {
    var batch = new StorageChangeBatch([_created("crash-1"), _created("crash-2")], "after-2");
    var source = new QueuedSource().Then(batch).Then(batch);
    await _executeAsync(connectionString, $"""
      CREATE FUNCTION crash_here() RETURNS trigger AS $$ BEGIN PERFORM pg_terminate_backend(pg_backend_pid()); RETURN NEW; END $$ LANGUAGE plpgsql;
      CREATE TRIGGER crash_here BEFORE INSERT ON {table} FOR EACH ROW EXECUTE FUNCTION crash_here();
      """, ct);

    await Assert.That(async () => await _reader(services, source).ReadNextAsync(ct)).Throws<Exception>();
    var acknowledged = source.Acknowledged;
    var eventsAfterCrash = await _countAsync(connectionString, "wh_event_store", "event_type", CREATED, ct);
    await _executeAsync(connectionString, $"DROP TRIGGER crash_here ON {table}", ct);
    var retry = await _reader(services, source).ReadNextAsync(ct);

    await Assert.That(acknowledged).IsEqualTo(0).Because("a batch is acknowledged only after its save committed");
    await Assert.That(eventsAfterCrash).IsEqualTo(0).Because("the save is one transaction, so a crash inside it leaves nothing");
    await Assert.That(retry.Dispatched).IsEqualTo(2).Because("nothing was dispatched before the crash, so nothing is lost by it");
    await _assertEachOnceAsync(connectionString, 2, ct);
    await Assert.That(await services.GetRequiredService<IStorageChangeLedger>().ReadCursorAsync(SOURCE, ct)).IsEqualTo("after-2");
    await Assert.That(source.Acknowledged).IsEqualTo(1);
  }

  /// <summary>
  /// A crash after the save committed and before the provider was told: the change is delivered again, found dispatched, and
  /// acknowledged without another event.
  /// </summary>
  public static async Task ACrash_BetweenTheSaveAndTheAcknowledgment_DispatchesNothingAgainAsync(
      IServiceProvider services, string connectionString, CancellationToken ct) {
    var delivery = new StorageChangeBatch([_created("delivered-twice")], null);
    var source = new QueuedSource { FailNextAcknowledgment = new IOException("the process ended here") }.Then(delivery).Then(delivery);

    await Assert.That(async () => await _reader(services, source).ReadNextAsync(ct)).Throws<IOException>();
    var redelivered = await _reader(services, source).ReadNextAsync(ct);

    await Assert.That(redelivered.Dispatched).IsEqualTo(0);
    await Assert.That(redelivered.Duplicates).IsEqualTo(1);
    await Assert.That(source.Acknowledged).IsEqualTo(1);
    await _assertEachOnceAsync(connectionString, 1, ct);
  }

  /// <summary>Two callers handed the same pushed change at the same moment: one dispatches it, the other reports a duplicate.</summary>
  public static async Task TwoCallers_WithTheSamePushedChange_DispatchItOnceAsync(
      IServiceProvider services, string connectionString, CancellationToken ct) {
    var meeting = new MeetingPublisher(services.GetRequiredService<IStorageChangePublisher>(), parties: 2);
    var first = new QueuedSource().Then(new StorageChangeBatch([_created("same")], null));
    var second = new QueuedSource().Then(new StorageChangeBatch([_created("same")], null));

    var passes = await Task.WhenAll(
      _reader(services, first, meeting).ReadNextAsync(ct), _reader(services, second, meeting).ReadNextAsync(ct));

    await Assert.That(passes.Sum(p => p.Dispatched)).IsEqualTo(1);
    await Assert.That(passes.Sum(p => p.Duplicates)).IsEqualTo(1).Because("the caller that lost reports a duplicate, not an error");
    await Assert.That(first.Acknowledged + second.Acknowledged).IsEqualTo(2)
      .Because("the change is saved, so both deliveries of it are acknowledged");
    await _assertEachOnceAsync(connectionString, 1, ct);
  }

  /// <summary>Two callers whose batches overlap in part: the shared change is dispatched once, and neither loses its own.</summary>
  public static async Task TwoCallers_WithOverlappingBatches_DispatchEveryChangeOnceAsync(
      IServiceProvider services, string connectionString, CancellationToken ct) {
    var meeting = new MeetingPublisher(services.GetRequiredService<IStorageChangePublisher>(), parties: 2, on: "shared");
    var first = new QueuedSource().Then(new StorageChangeBatch([_created("only-first"), _created("shared")], null));
    var second = new QueuedSource().Then(new StorageChangeBatch([_created("shared"), _created("only-second")], null));

    var passes = await Task.WhenAll(
      _reader(services, first, meeting).ReadNextAsync(ct), _reader(services, second, meeting).ReadNextAsync(ct));

    await Assert.That(passes.Sum(p => p.Dispatched)).IsEqualTo(3);
    await Assert.That(passes.Sum(p => p.Duplicates)).IsEqualTo(1);
    await _assertEachOnceAsync(connectionString, 3, ct);
  }

  /// <summary>Two readers of one position: one saves, and the other, whose position moved under it, saves nothing.</summary>
  public static async Task TwoReaders_OfTheSamePosition_SaveItOnceAsync(
      IServiceProvider services, string connectionString, CancellationToken ct) {
    var meeting = new MeetingPublisher(services.GetRequiredService<IStorageChangePublisher>(), parties: 2);
    var first = new QueuedSource().Then(new StorageChangeBatch([_created("p1"), _created("p2")], "after-2"));
    var second = new QueuedSource().Then(new StorageChangeBatch([_created("p1")], "after-1"));

    var passes = await Task.WhenAll(
      _reader(services, first, meeting).ReadNextAsync(ct), _reader(services, second, meeting).ReadNextAsync(ct));
    var saved = await services.GetRequiredService<IStorageChangeLedger>().ReadCursorAsync(SOURCE, ct);

    var expected = passes[0].Dispatched > 0 ? 2 : 1;
    await Assert.That(passes.Count(p => p.Dispatched > 0)).IsEqualTo(1).Because("only the reader whose position still held saved");
    await Assert.That(first.Acknowledged + second.Acknowledged).IsEqualTo(1);
    await Assert.That(saved).IsEqualTo("after-" + expected).Because("the position is the one that reader saved");
    await _assertEachOnceAsync(connectionString, expected, ct);
  }

  /// <summary>
  /// Saves one pushed batch of created objects, one per provider id, through <paramref name="services"/>: each its own
  /// object, or all the same one, <paramref name="path"/>.
  /// </summary>
  public static async Task<StorageChangePass> SaveAsync(IServiceProvider services, IReadOnlyList<string> providerEventIds, CancellationToken ct, string? path = null) {
    var source = new QueuedSource().Then(new StorageChangeBatch([.. providerEventIds.Select(id => _created(id, path))], null));
    var pass = await _reader(services, source).ReadNextAsync(ct);
    await Assert.That(source.Acknowledged).IsEqualTo(1);
    return pass;
  }

  // Each change's event is stored once, waits once in this service's inbox, and was handled by nothing of it yet: these
  // scenarios run no worker.
  private static async Task _assertEachOnceAsync(string connectionString, int changes, CancellationToken ct) {
    foreach (var (table, column) in new[] { ("wh_event_store", "event_type"), ("wh_outbox", "message_type"), ("wh_inbox", "message_type") }) {
      await Assert.That(await _countAsync(connectionString, table, column, CREATED, ct)).IsEqualTo(changes)
        .Because($"each change's event is in {table} exactly once");
    }
    await Assert.That(await _countAsync(connectionString, "wh_event_store", "event_type", FOLLOWED, ct)).IsEqualTo(0)
      .Because("the service's handlers run from its inbox, after the save, never while it saves");
  }

  private static StorageChangeReader _reader(IServiceProvider services, IStorageChangeSource source, IStorageChangePublisher? publisher = null) {
    var options = new StorageChangeOptions();
    options.Watches["all"] = new StorageChangeWatch();
    var saving = services.GetRequiredService<StorageChangeSaveServices>();
    return new StorageChangeReader(source, options, publisher is null ? saving : saving with { Publisher = publisher });
  }

  private static StorageChange _created(string providerEventId, string? path = null) => new() {
    Kind = StorageChangeKind.ObjectCreated,
    Location = new StorageObjectLocation("test", "account", "uploads", path ?? (providerEventId + ".txt")),
    OccurredAt = DateTimeOffset.UnixEpoch,
    ProviderEventId = providerEventId,
  };

  private static async Task _executeAsync(string connectionString, string sql, CancellationToken ct) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(ct);
    await using var command = new NpgsqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync(ct);
  }

  private static async Task<int> _countAsync(string connectionString, string table, string column, string type, CancellationToken ct) {
    await using var connection = new NpgsqlConnection(connectionString);
    await connection.OpenAsync(ct);
    await using var command = new NpgsqlCommand($"SELECT count(*)::int FROM {table} WHERE {column} LIKE @type", connection);
    command.Parameters.AddWithValue(nameof(type), type);
    return (int)(await command.ExecuteScalarAsync(ct))!;
  }

  /// <summary>A source that returns the queued batches in order and counts the acknowledged ones.</summary>
  private sealed class QueuedSource : IStorageChangeSource {
    private readonly Queue<StorageChangeBatch> _batches = new();
    public int Acknowledged { get; private set; }
    public Exception? FailNextAcknowledgment { get; set; }
    public string Name => SOURCE;
    public string Provider => "test";
    public string Account => "account";
    public StorageChangeCapabilities Capabilities => StorageChangeCapabilities.AllKinds;
    public string DescribeFix(StorageChangeCapabilities missing) => "none";

    public QueuedSource Then(StorageChangeBatch batch) {
      _batches.Enqueue(batch);
      return this;
    }

    public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) =>
      Task.FromResult(_batches.Dequeue());

    public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) {
      if (FailNextAcknowledgment is { } failure) {
        FailNextAcknowledgment = null;
        throw failure;
      }
      Acknowledged++;
      return Task.CompletedTask;
    }
  }

  /// <summary>
  /// Publishes as the real publisher does, then waits until every party has published <paramref name="on"/> (or its first
  /// change), so each looked for duplicates before any of them saved: the race, made certain.
  /// </summary>
  private sealed class MeetingPublisher(IStorageChangePublisher inner, int parties, string? on = null) : IStorageChangePublisher {
    private readonly TaskCompletionSource _met = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int _arrived;

    public async Task PublishAsync(IStorageChangeEvent change, CancellationToken cancellationToken) {
      await inner.PublishAsync(change, cancellationToken);
      if (on is not null && change.ProviderEventId != on) {
        return;
      }
      if (Interlocked.Increment(ref _arrived) >= parties) {
        _met.TrySetResult();
      }
      await _met.Task.WaitAsync(cancellationToken);
    }
  }
}
