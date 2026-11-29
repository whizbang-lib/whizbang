// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;
using Whizbang.Data.Dapper.Postgres.Collective;
using Whizbang.Data.Dapper.Postgres.Tests.Generated;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.Dapper.Postgres.Tests.Perspectives;

/// <summary>
/// #2629 (V6 of the vector storage plan), the Dapper driver end to end: the generated schema wires a
/// <c>[VectorField(Shared = true)]</c> field, the generated runner writes it through the Dapper store, and the store
/// reads each exact vector back from the vector table that holds it once.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/PerspectiveSchemaGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/PerspectiveRunnerGenerator.cs</code-under-test>
[NotInParallel("PostgreSQL")]
public class DapperSharedVectorFieldTests : PostgresTestBase {
  private const string TABLE_NAME = "wh_per_dapper_shared_vector";
  private static readonly float[] _edge = [-0f, float.Epsilon, float.MaxValue];
  private static readonly float[] _other = [1f, 2f, 3f];

  private static readonly JsonSerializerOptions _jsonOptions = new() {
    TypeInfoResolver = JsonTypeInfoResolver.Combine(
      DapperSharedVectorJsonContext.Default,
      global::Whizbang.Core.Generated.InfrastructureJsonContext.Default),
  };

  [Before(Test)]
  public async Task CreateTableAsync() {
    var ddl = global::Whizbang.Generated.PerspectiveSchemas.Entries.Single(e => e.Key == nameof(DapperSharedVectorPerspective)).Value;
    await _executeAsync("CREATE EXTENSION IF NOT EXISTS vector");
    await _executeAsync(ddl);
  }

  private DapperPostgresPerspectiveStore<DapperSharedVectorModel> _store() => new(ConnectionString, TABLE_NAME, _jsonOptions);

  private DapperSharedVectorPerspectiveRunner _runner(InMemoryEventStore eventStore) {
    var services = new ServiceCollection();
    services.AddTransient<DapperSharedVectorPerspective>();
    services.AddLogging();
    var provider = services.BuildServiceProvider();
    return new DapperSharedVectorPerspectiveRunner(
        provider,
        provider.GetRequiredService<ILogger<DapperSharedVectorPerspectiveRunner>>(),
        eventStore,
        _store(),
        provider.GetRequiredService<IServiceScopeFactory>());
  }

  [Test]
  public async Task TheRunner_StoresTwoStreamsWithTheSameVectorOnce_AndTheStoreReadsEachBackBitExactAsync() {
    var eventStore = new InMemoryEventStore();
    var first = Guid.CreateVersion7();
    var second = Guid.CreateVersion7();
    await _appendAsync(eventStore, first, new DapperSharedVectorEmbedded { StreamId = first, Embedding = _edge });
    await _appendAsync(eventStore, second, new DapperSharedVectorEmbedded { StreamId = second, Embedding = _edge });

    await _runner(eventStore).RunAsync(first, TABLE_NAME, null, CancellationToken.None);
    await _runner(eventStore).RunAsync(second, TABLE_NAME, null, CancellationToken.None);

    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {TABLE_NAME}__embedding_vectors")).IsEqualTo(1L)
      .Because("two rows with the same bits share one vector row");
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {TABLE_NAME} WHERE embedding IS NOT NULL")).IsEqualTo(0L);
    foreach (var id in new[] { first, second }) {
      var model = await _store().GetByStreamIdAsync(id);
      await Assert.That(_bits(model!.Embedding!)).IsEquivalentTo(_bits(_edge));
    }
  }

  [Test]
  public async Task AnEventThatLeavesTheVectorAlone_KeepsIt_ANewVectorReplacesIt_AndANullClearsItAsync() {
    var eventStore = new InMemoryEventStore();
    var id = Guid.CreateVersion7();
    await _appendAsync(eventStore, id, new DapperSharedVectorEmbedded { StreamId = id, Embedding = _edge });
    var run = await _runner(eventStore).RunAsync(id, TABLE_NAME, null, CancellationToken.None);

    await _appendAsync(eventStore, id, new DapperSharedVectorRetitled { StreamId = id, Title = "kept" });
    run = await _runner(eventStore).RunAsync(id, TABLE_NAME, run.LastEventId, CancellationToken.None);
    var kept = await _store().GetByStreamIdAsync(id);
    await _appendAsync(eventStore, id, new DapperSharedVectorEmbedded { StreamId = id, Embedding = _other });
    run = await _runner(eventStore).RunAsync(id, TABLE_NAME, run.LastEventId, CancellationToken.None);
    var replaced = await _store().GetByStreamIdAsync(id);
    await _appendAsync(eventStore, id, new DapperSharedVectorEmbedded { StreamId = id, Embedding = null });
    await _runner(eventStore).RunAsync(id, TABLE_NAME, run.LastEventId, CancellationToken.None);

    await Assert.That(kept!.Title).IsEqualTo("kept");
    await Assert.That(_bits(kept.Embedding!)).IsEquivalentTo(_bits(_edge))
      .Because("the load hydrated the vector, so the write that followed wrote it back");
    await Assert.That(replaced!.Embedding).IsEquivalentTo(_other);
    await Assert.That(await _scalarAsync<byte[]?>($"SELECT embedding_hash FROM {TABLE_NAME} WHERE id = @id", ("id", id))).IsNull()
      .Because("a write of no vector clears the reference");
  }

  [Test]
  public async Task ACollectiveThatSetsTheVector_SharesIt_AndOneThatClearsIt_ClearsTheReferenceAsync() {
    var eventStore = new InMemoryEventStore();
    var id = Guid.CreateVersion7();
    await _appendAsync(eventStore, id, new DapperSharedVectorEmbedded { StreamId = id, Embedding = _edge });
    await _runner(eventStore).RunAsync(id, TABLE_NAME, null, CancellationToken.None);
    // A collective reaches the rows of its tenant; an update that leaves the vector out keeps the reference.
    await _executeAsync($"UPDATE {TABLE_NAME} SET scope = '{{\"t\": \"t-A\"}}'::jsonb");

    await _applyAsync(new SharedVectorSpec(s => s.SetProperty(m => m.Embedding, _other)));
    var set = await _store().GetByStreamIdAsync(id);
    await _applyAsync(new SharedVectorSpec(s => s.SetProperty(m => m.Embedding, (float[]?)null)));

    await Assert.That(set!.Embedding).IsEquivalentTo(_other).Because("the collective's vector is shared like any write's");
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {TABLE_NAME} WHERE embedding IS NOT NULL")).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<byte[]?>($"SELECT embedding_hash FROM {TABLE_NAME} WHERE id = @id", ("id", id))).IsNull()
      .Because("a collective that sets no vector writes the reference as a null beside it");
  }

  private sealed record SharedVectorSpec(
      Expression<Action<ICollectiveSetters<DapperSharedVectorModel>>> Setters,
      Expression<Func<PerspectiveRow<DapperSharedVectorModel>, bool>>? Where = null) : ICollectiveSpec<DapperSharedVectorModel>;

  private sealed record SharedVectorCollectiveEvent : ICollectiveEvent {
    public required CollectiveScope Scope { get; init; }
  }

  private sealed class SpecHandler;

  private Task<int> _applyAsync(ICollectiveSpec<DapperSharedVectorModel> spec) {
    var entry = new CollectiveApplyEntry(
      typeof(DapperSharedVectorModel), typeof(SharedVectorCollectiveEvent), typeof(SpecHandler), "Apply",
      CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq, (_, _, _) => spec);
    return DapperCollectiveEventApplier<DapperSharedVectorModel>.ApplyAsync(
      entry, new SpecHandler(), new SharedVectorCollectiveEvent { Scope = new TenantCollectiveScope("t-A") },
      new TenantCollectiveScopeResolver(), ConnectionFactory, TABLE_NAME, new Dictionary<Type, string>(), CollectiveApplyOptions.Default);
  }

  private static async Task _appendAsync<TEvent>(InMemoryEventStore eventStore, Guid streamId, TEvent payload)
      where TEvent : Whizbang.Core.IEvent {
    await eventStore.AppendAsync(streamId, new MessageEnvelope<TEvent> {
      MessageId = MessageId.New(),
      Payload = payload,
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
      Hops = []
    });
  }

  private async Task _executeAsync(string sql) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    await command.ExecuteNonQueryAsync();
  }

  private async Task<T> _scalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var connection = new NpgsqlConnection(ConnectionString);
    await connection.OpenAsync();
    await using var command = new NpgsqlCommand(sql, connection);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    var result = await command.ExecuteScalarAsync();
    return result is DBNull or null ? default! : (T)result;
  }

  private static int[] _bits(float[] vector) => [.. vector.Select(BitConverter.SingleToInt32Bits)];
}
