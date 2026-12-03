// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Pgvector;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Collective;
using Whizbang.Data.Postgres.Collective;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2629 (V6 of the vector storage plan), the EF Core driver end to end: a <c>[VectorField(Shared = true)]</c> field
/// built by the shipped schema pass and mapped by the shipped model stores each exact vector once, reads back exactly
/// through every reader, and searches the same as an inline copy of the same data.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/EFCorePerspectiveConfigurationGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/EFCoreServiceRegistrationGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/EFCorePostgresPerspectiveStore.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class SharedVectorFieldTests : EFCoreTestBase {
  private static readonly float[] _north = [0f, 1f, 0f];
  private static readonly float[] _east = [1f, 0f, 0f];
  private static readonly float[] _between = [0.6f, 0.8f, 0f];
  private static readonly float[] _south = [0f, -1f, 0.1f];
  private static readonly float[] _edge = [-0f, float.Epsilon, float.MaxValue];

  private NpgsqlDataSource _dataSource = null!;

  [Before(Test)]
  public async Task SetupSharedVectorsAsync() {
    var builder = new NpgsqlDataSourceBuilder(ConnectionString);
    builder.UseVector();
    _dataSource = builder.Build();
    await SharedVectorDbContext.InitializeAsync(_dataSource);
  }

  [After(Test)]
  public async Task TeardownSharedVectorsAsync() {
    await _dataSource.DisposeAsync();
  }

  private SharedVectorDbContext _context() => new(SharedVectorDbContext.Options(_dataSource));

  [Test]
  public async Task TwoRowsWithTheSameVector_StoreOneVector_AndEveryReaderReadsItBackBitExactAsync() {
    var a = Guid.CreateVersion7();
    var b = Guid.CreateVersion7();
    await _upsertSharedAsync(a, "a", _edge);
    await _upsertSharedAsync(b, "b", _edge);

    await using var context = _context();
    var store = new EFCorePostgresPerspectiveStore<SharedVectorDocument>(context, _table<SharedVectorDocument>(context));
    var loaded = await store.GetByStreamIdAsync(a);
    var queried = await context.Set<PerspectiveRow<SharedVectorDocument>>().SingleAsync(r => r.Id == b);

    await Assert.That(await _vectorRowsAsync()).IsEqualTo(1L).Because("two rows with the same bits share one vector row");
    await Assert.That(_bits(loaded!.Embedding!)).IsEquivalentTo(_bits(_edge)).Because("the store's read hydrates from the view");
    await Assert.That(_bits(queried.Data.Embedding!)).IsEquivalentTo(_bits(_edge)).Because("a lens query hydrates from the view");
    await Assert.That(await _inlineVectorsAsync()).IsEqualTo(0L).Because("the rows keep a reference, never the vector");
  }

  [Test]
  public async Task Search_OverASharedField_ReturnsTheSameRowsInTheSameOrder_AsOverAnInlineCopyAsync() {
    var data = new (string Title, float[]? Vector)[] {
      ("n1", _north), ("e1", _east), ("n2", _north), ("b1", _between), ("s1", _south), ("none", null), ("e2", _east),
    };
    foreach (var (title, vector) in data) {
      await _upsertSharedAsync(Guid.CreateVersion7(), title, vector);
      await _upsertInlineAsync(Guid.CreateVersion7(), title, vector);
    }
    await using var context = _context();
    var shared = context.Set<PerspectiveRow<SharedVectorDocument>>().AsNoTracking();
    var inline = context.Set<PerspectiveRow<InlineVectorDocument>>().AsNoTracking();

    var queries = new (string Name, Func<Task<List<string>>> Shared, Func<Task<List<string>>> Inline)[] {
      ("cosine", () => _titles(shared.WhereHasVector(m => m.Embedding).OrderByCosineDistance(m => m.Embedding, _between).ThenBy(r => r.Data.Title)),
                 () => _titles(inline.WhereHasVector(m => m.Embedding).OrderByCosineDistance(m => m.Embedding, _between).ThenBy(r => r.Data.Title))),
      ("l2", () => _titles(shared.WhereHasVector(m => m.Embedding).OrderByL2Distance(m => m.Embedding, _north).ThenBy(r => r.Data.Title)),
             () => _titles(inline.WhereHasVector(m => m.Embedding).OrderByL2Distance(m => m.Embedding, _north).ThenBy(r => r.Data.Title))),
      ("inner product", () => _titles(shared.WhereHasVector(m => m.Embedding).OrderByInnerProductDistance(m => m.Embedding, _east).ThenBy(r => r.Data.Title)),
                        () => _titles(inline.WhereHasVector(m => m.Embedding).OrderByInnerProductDistance(m => m.Embedding, _east).ThenBy(r => r.Data.Title))),
      ("within cosine", () => _titles(shared.WithinCosineDistance(m => m.Embedding, _north, 0.5).OrderBy(r => r.Data.Title)),
                        () => _titles(inline.WithinCosineDistance(m => m.Embedding, _north, 0.5).OrderBy(r => r.Data.Title))),
      ("within l2", () => _titles(shared.WithinL2Distance(m => m.Embedding, _east, 0.9).OrderBy(r => r.Data.Title)),
                    () => _titles(inline.WithinL2Distance(m => m.Embedding, _east, 0.9).OrderBy(r => r.Data.Title))),
      ("has vector", () => _titles(shared.WhereHasVector(m => m.Embedding).OrderBy(r => r.Data.Title)),
                     () => _titles(inline.WhereHasVector(m => m.Embedding).OrderBy(r => r.Data.Title))),
    };

    foreach (var (name, sharedQuery, inlineQuery) in queries) {
      var expected = await inlineQuery();
      await Assert.That(expected).IsNotEmpty().Because($"control: the inline {name} search finds rows");
      await Assert.That(await sharedQuery()).IsEquivalentTo(expected, TUnit.Assertions.Enums.CollectionOrdering.Matching)
        .Because($"a {name} search over a shared field returns the inline copy's rows in its order");
    }
    await Assert.That(await _vectorRowsAsync()).IsEqualTo(4L).Because("seven rows, one without a vector, four distinct vectors");
  }

  [Test]
  public async Task TheSetBasedWriter_SharesTheVector_ReplacesIt_AndClearsItAsync() {
    var id = Guid.CreateVersion7();
    await using var context = _context();
    var table = _table<SharedVectorDocument>(context);
    var sink = new EFCorePostgresPerspectiveWriteSink(context);

    var inserted = await sink.WriteAsync([_pending(context, table, id, "set", _north, PerspectiveRowVersion.Absent)]);
    var afterInsert = await _readVectorAsync(id);
    var replaced = await sink.WriteAsync([_pending(context, table, id, "set", _east, PerspectiveRowVersion.Unchecked)]);
    var afterUpsert = await _readVectorAsync(id);
    var version = await _xminAsync(id);
    var cleared = await sink.WriteAsync([_pending(context, table, id, "set", null, PerspectiveRowVersion.Of(version))]);

    await Assert.That(inserted[0].Status).IsEqualTo(PerspectiveWriteStatus.Written);
    await Assert.That(afterInsert).IsEquivalentTo(_north);
    await Assert.That(replaced[0].Status).IsEqualTo(PerspectiveWriteStatus.Written);
    await Assert.That(afterUpsert).IsEquivalentTo(_east).Because("the upsert's conflict path copies the hash its insert computed");
    await Assert.That(cleared[0].Status).IsEqualTo(PerspectiveWriteStatus.Written);
    await Assert.That(await _readVectorAsync(id)).IsNull().Because("an update that writes no vector clears the reference");
  }

  [Test]
  public async Task ACollectiveThatSetsTheVector_SharesIt_AndOneThatClearsIt_ClearsTheReferenceAsync() {
    var id = Guid.CreateVersion7();
    await _upsertSharedAsync(id, "collective", _north);
    await _scalarAsync<int>($"UPDATE {_sharedTable} SET scope = '{{\"t\": \"t-A\"}}'::jsonb RETURNING 1");

    await _applyAsync(new SharedVectorSpec(s => s.SetProperty(m => m.Embedding, _east)));
    var set = await _readVectorAsync(id);
    await _applyAsync(new SharedVectorSpec(s => s.SetProperty(m => m.Embedding, (float[]?)null)));

    await Assert.That(set).IsEquivalentTo(_east).Because("the collective's vector is shared like any write's");
    await Assert.That(await _inlineVectorsAsync()).IsEqualTo(0L);
    await Assert.That(await _scalarAsync<byte[]?>($"SELECT embedding_hash FROM {_sharedTable} WHERE id = @id", ("id", id))).IsNull()
      .Because("a collective that sets no vector writes the reference as a null beside it");
  }

  private sealed record SharedVectorSpec(
      Expression<Action<ICollectiveSetters<SharedVectorDocument>>> Setters,
      Expression<Func<PerspectiveRow<SharedVectorDocument>, bool>>? Where = null) : ICollectiveSpec<SharedVectorDocument>;

  private sealed record SharedVectorCollectiveEvent : ICollectiveEvent {
    public required CollectiveScope Scope { get; init; }
  }

  private sealed class SpecHandler;

  private async Task<int> _applyAsync(ICollectiveSpec<SharedVectorDocument> spec) {
    var entry = new CollectiveApplyEntry(
      typeof(SharedVectorDocument), typeof(SharedVectorCollectiveEvent), typeof(SpecHandler), "Apply",
      CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq, (_, _, _) => spec);
    await using var context = _context();
    return await CollectiveEventApplier<SharedVectorDocument>.ApplyAsync(
      entry, new SpecHandler(), new SharedVectorCollectiveEvent { Scope = new TenantCollectiveScope("t-A") },
      new TenantCollectiveScopeResolver(), context, Guid.NewGuid(), CollectiveApplyOptions.Default);
  }

  // ===== helpers =====

  private async Task _upsertSharedAsync(Guid id, string title, float[]? vector) {
    await using var context = _context();
    var store = new EFCorePostgresPerspectiveStore<SharedVectorDocument>(context, _table<SharedVectorDocument>(context));
    // The physical values the generated runner writes for a shared field: the vector, and its reference as a null.
    await store.UpsertWithPhysicalFieldsAsync(id, new SharedVectorDocument { Title = title, Embedding = [] },
      new Dictionary<string, object?> { ["embedding"] = vector is null ? null : new Vector(vector), ["embedding_hash"] = null });
  }

  private async Task _upsertInlineAsync(Guid id, string title, float[]? vector) {
    await using var context = _context();
    var store = new EFCorePostgresPerspectiveStore<InlineVectorDocument>(context, _table<InlineVectorDocument>(context));
    await store.UpsertWithPhysicalFieldsAsync(id, new InlineVectorDocument { Title = title, Embedding = [] },
      new Dictionary<string, object?> { ["embedding"] = vector is null ? null : new Vector(vector) });
  }

  private static PendingPerspectiveWrite _pending(
      DbContext context, string table, Guid id, string title, float[]? vector, PerspectiveRowVersion expected) =>
    new PostgresUpsertStrategy().PreparePendingWrite(context, new BaseUpsertStrategy.UpsertRowArgs<SharedVectorDocument>(
      table, id, new SharedVectorDocument { Title = title, Embedding = [] },
      new PerspectiveMetadata { EventType = "SharedVectorDocumentNoted", EventId = Guid.CreateVersion7().ToString(), Timestamp = DateTime.UtcNow }, // review-checks:allow a metadata value, nothing waits on it
      new PerspectiveScope(),
      new Dictionary<string, object?> { ["embedding"] = vector is null ? null : new Vector(vector), ["embedding_hash"] = null },
      false, expected))!;

  private static string _table<TModel>(DbContext context) where TModel : class =>
    PerspectiveRowTables.TableOf(context.Model.FindEntityType(typeof(PerspectiveRow<TModel>))!)!;

  private static async Task<List<string>> _titles<TModel>(IQueryable<PerspectiveRow<TModel>> query) where TModel : class =>
    [.. (await query.ToListAsync()).Select(r => _title(r.Data))];

  private static string _title(object model) => model switch {
    SharedVectorDocument s => s.Title,
    InlineVectorDocument i => i.Title,
    _ => throw new InvalidOperationException(),
  };

  private const string _sharedTable = SharedVectorDbContext.SHARED_TABLE;

  private async Task<long> _vectorRowsAsync() =>
    await _scalarAsync<long>($"SELECT count(*) FROM {SharedVectorDbContext.SHARED_CONTRACT}__embedding_vectors");

  private async Task<long> _inlineVectorsAsync() =>
    await _scalarAsync<long>($"SELECT count(*) FROM {_sharedTable} WHERE embedding IS NOT NULL");

  private async Task<float[]?> _readVectorAsync(Guid id) =>
    await _scalarAsync<float[]?>($"SELECT embedding::real[] FROM {SharedVectorDbContext.SHARED_CONTRACT} WHERE id = @id", ("id", id));

  private async Task<uint> _xminAsync(Guid id) =>
    await _scalarAsync<uint>($"SELECT xmin FROM {_sharedTable} WHERE id = @id", ("id", id));

  private async Task<T> _scalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var command = _dataSource.CreateCommand(sql);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    var result = await command.ExecuteScalarAsync();
    return result is DBNull or null ? default! : (T)result;
  }

  private static int[] _bits(float[] vector) => [.. vector.Select(BitConverter.SingleToInt32Bits)];
}

