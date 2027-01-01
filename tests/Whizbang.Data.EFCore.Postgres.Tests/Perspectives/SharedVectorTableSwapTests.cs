// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// #2629: a blue-green rebuild of a table with a shared vector field keeps every reference valid. The shadow table is
/// made LIKE the live one, which copies neither its foreign keys nor its trigger, so the swapper gives it both; the
/// vector table outlives the swap, and the read view is defined again over the table swapped in.
/// </summary>
/// <docs>fundamentals/perspectives/vector-fields#shared-vectors-and-rebuilds</docs>
/// <code-under-test>src/Whizbang.Data.Postgres/Perspectives/PostgresPerspectiveTableSwapper.cs</code-under-test>
[Category("Integration")]
[Category("Shard3")]
public class SharedVectorTableSwapTests : EFCoreTestBase {
  private static readonly float[] _oneTwoThree = [1f, 2f, 3f];
  private static readonly float[] _fourFiveSix = [4f, 5f, 6f];
  private static readonly float[] _sevenEightNine = [7f, 8f, 9f];
  private NpgsqlDataSource _dataSource = null!;

  [Before(Test)]
  public async Task SetupSharedVectorsAsync() {
    var builder = new NpgsqlDataSourceBuilder(ConnectionString);
    builder.UseVector();
    _dataSource = builder.Build();
    await SharedVectorDbContext.InitializeAsync(_dataSource);
  }

  private const string Table = SharedVectorDbContext.SHARED_TABLE;

  [After(Test)]
  public async Task TeardownSharedVectorsAsync() {
    await _dataSource.DisposeAsync();
  }

  [Test]
  [Arguments(true)]
  [Arguments(false)]
  public async Task Swap_KeepsEveryReferenceValid_AndTheViewReadsTheRebuiltTableAsync(bool keepPrevious) {
    var swapper = new PostgresPerspectiveTableSwapper(async ct => await _dataSource.OpenConnectionAsync(ct), "public");
    var live = Guid.CreateVersion7();
    await _insertAsync(Table, live, "[1,2,3]");

    var shadow = await swapper.CreateShadowAsync(Table, CancellationToken.None);
    var rebuilt = Guid.CreateVersion7();
    await _insertAsync(shadow, rebuilt, "[1,2,3]");
    var fresh = Guid.CreateVersion7();
    await _insertAsync(shadow, fresh, "[4,5,6]");
    var previous = await swapper.SwapAsync(new PerspectiveTableSwap(Table, shadow, keepPrevious, TimeSpan.FromSeconds(30)),
      _ => Task.CompletedTask, CancellationToken.None);

    var afterSwap = Guid.CreateVersion7();
    await _insertAsync(Table, afterSwap, "[7,8,9]");
    var vectors = $"{SharedVectorDbContext.SHARED_CONTRACT}__embedding_vectors";

    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {Table} WHERE embedding IS NOT NULL")).IsEqualTo(0L)
      .Because("the replay into the shadow shared its vectors, as the live table does");
    await Assert.That(await _scalarAsync<long>(
      $"SELECT count(*) FROM {Table} t WHERE NOT EXISTS (SELECT 1 FROM {vectors} v WHERE v.vector_hash = t.embedding_hash)")).IsEqualTo(0L)
      .Because("every reference of the swapped-in table names a vector that exists");
    await Assert.That(await _scalarAsync<long>(
      $"SELECT count(*) FROM pg_constraint WHERE conrelid = '{Table}'::regclass AND confrelid = '{vectors}'::regclass")).IsEqualTo(1L);
    await Assert.That(await _scalarAsync<float[]>($"SELECT embedding::real[] FROM {SharedVectorDbContext.SHARED_CONTRACT} WHERE id = @id", ("id", rebuilt)))
      .IsEquivalentTo(_oneTwoThree);
    await Assert.That(await _scalarAsync<float[]>($"SELECT embedding::real[] FROM {SharedVectorDbContext.SHARED_CONTRACT} WHERE id = @id", ("id", fresh)))
      .IsEquivalentTo(_fourFiveSix);
    await Assert.That(await _scalarAsync<float[]>($"SELECT embedding::real[] FROM {SharedVectorDbContext.SHARED_CONTRACT} WHERE id = @id", ("id", afterSwap)))
      .IsEquivalentTo(_sevenEightNine).Because("the swapped-in table shares a vector written after the swap");
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {SharedVectorDbContext.SHARED_CONTRACT} WHERE id = @id", ("id", live))).IsEqualTo(0L)
      .Because("the view reads the table swapped in, not the one it replaced");
    await Assert.That(await _scalarAsync<long>($"SELECT count(*) FROM {vectors}")).IsEqualTo(3L)
      .Because("the vector table outlives the swap, and the rebuilt row shares the live row's vector");
    await Assert.That(previous is not null).IsEqualTo(keepPrevious);
  }

  [Test]
  public async Task ARedirectedRead_DuringARebuild_ReadsEachVectorFromTheShadowRow_SharedOrInlineAsync() {
    var swapper = new PostgresPerspectiveTableSwapper(async ct => await _dataSource.OpenConnectionAsync(ct), "public");
    var shadow = await swapper.CreateShadowAsync(Table, CancellationToken.None);
    var id = Guid.CreateVersion7();
    await _insertAsync(shadow, id, "[1,2,3]");
    await using var context = _context();
    const string inlineTable = SharedVectorDbContext.INLINE_TABLE;
    var inlineShadow = await swapper.CreateShadowAsync(inlineTable, CancellationToken.None);
    await _insertAsync(inlineShadow, id, "[4,5,6]", withReference: false);

    SharedVectorDocument? shared;
    using (PerspectiveTableRedirect.Begin(Table, shadow)) {
      shared = await new EFCorePostgresPerspectiveStore<SharedVectorDocument>(context, Table).GetByStreamIdAsync(id);
    }
    InlineVectorDocument? inline;
    using (PerspectiveTableRedirect.Begin(inlineTable, inlineShadow)) {
      inline = await new EFCorePostgresPerspectiveStore<InlineVectorDocument>(context, inlineTable).GetByStreamIdAsync(id);
    }

    await Assert.That(shared!.Embedding).IsEquivalentTo(_oneTwoThree)
      .Because("the shadow row's reference names a vector in the live table's vector table");
    await Assert.That(inline!.Embedding).IsEquivalentTo(_fourFiveSix);
  }

  private SharedVectorDbContext _context() => new(SharedVectorDbContext.Options(_dataSource));

  private async Task _insertAsync(string table, Guid id, string vector, bool withReference = true) {
    await using var command = _dataSource.CreateCommand($$"""
      INSERT INTO {{table}} (id, data, metadata, scope, created_at, updated_at, version, embedding{{(withReference ? ", embedding_hash" : "")}})
      VALUES (@id, '{}', '{}', '{}', now(), now(), 1, '{{vector}}'::vector{{(withReference ? ", NULL" : "")}})
      """);
    command.Parameters.AddWithValue(nameof(id), id);
    await command.ExecuteNonQueryAsync();
  }

  private async Task<T> _scalarAsync<T>(string sql, params (string Name, object Value)[] parameters) {
    await using var command = _dataSource.CreateCommand(sql);
    foreach (var (name, value) in parameters) {
      command.Parameters.AddWithValue(name, value);
    }
    var result = await command.ExecuteScalarAsync();
    return result is DBNull or null ? default! : (T)result;
  }
}
