// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>One read-model row to seed (#2774).</summary>
/// <typeparam name="TModel">The read model.</typeparam>
/// <docs>operations/testing/read-model-sql#seeding-through-the-store</docs>
/// <tests>tests/Whizbang.Testing.Integration.Tests/ReadModels/ReadModelSeederTests.cs</tests>
public sealed record ReadModelSeedRow<TModel> where TModel : class {
  /// <summary>The row's stream id.</summary>
  public required Guid Id { get; init; }

  /// <summary>The model, as its perspective would hold it.</summary>
  public required TModel Model { get; init; }

  /// <summary>The row's scope; an empty one when null, as a perspective without a scope writes.</summary>
  public PerspectiveScope? Scope { get; init; }
}

/// <summary>
/// Seeds read-model rows through the framework's own write path (#2774): each row is the one the model's generated
/// runner writes (its document and physical values, <see cref="PerspectiveRowForms"/>), prepared by the store and loaded
/// by the write sink's <c>COPY</c>, the path a rebuild's staging load takes. Where a value lands (a promoted column, a
/// shared vector's vector table, any later storage layout) is the framework's decision, never the test's.
/// </summary>
/// <remarks>
/// A row whose id the table already holds is overwritten. Fast enough for thousands of rows at full vector width: each
/// batch is one binary copy.
/// </remarks>
/// <docs>operations/testing/read-model-sql#seeding-through-the-store</docs>
/// <tests>tests/Whizbang.Testing.Integration.Tests/ReadModels/ReadModelSeederTests.cs</tests>
public static class ReadModelSeeder {
  /// <summary>The rows written per copy when the caller names no batch size.</summary>
  public const int DEFAULT_BATCH_SIZE = 500;

  /// <summary>The event type the seeded rows' metadata names.</summary>
  public const string SEED_EVENT_TYPE = "Whizbang.ReadModelSeed";

  /// <summary>Writes <paramref name="rows"/> into <typeparamref name="TModel"/>'s read model.</summary>
  /// <typeparam name="TModel">The read model, the model of one of <paramref name="context"/>'s perspectives.</typeparam>
  /// <param name="context">The context whose connection and transaction the rows are written through.</param>
  /// <param name="rows">The rows.</param>
  /// <param name="batchSize">The rows written per copy.</param>
  /// <param name="timeProvider">The clock the rows' system times and metadata are stamped from; the system clock by default.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The number of rows written.</returns>
  /// <exception cref="InvalidOperationException">The model has no generated perspective, is not a read model of the
  /// context, the context does not write through Npgsql, or the database refused a row.</exception>
  public static async Task<int> SeedAsync<TModel>(
      DbContext context,
      IEnumerable<ReadModelSeedRow<TModel>> rows,
      int batchSize = DEFAULT_BATCH_SIZE,
      TimeProvider? timeProvider = null,
      CancellationToken cancellationToken = default) where TModel : class {
    ArgumentNullException.ThrowIfNull(context);
    ArgumentNullException.ThrowIfNull(rows);
    ArgumentOutOfRangeException.ThrowIfLessThan(batchSize, 1);
    var clock = timeProvider ?? TimeProvider.System;
    var model = Whizbang.Core.TypeNameFormatter.ForLog(typeof(TModel));
    if (!PerspectiveRowForms.TryGet<TModel>(out var form)) {
      throw new InvalidOperationException(
        $"{model} has no generated perspective, so the row its runner writes is unknown; seed the model of a perspective.");
    }
    if (!context.Database.IsNpgsql()) {
      throw new InvalidOperationException(
        $"{Whizbang.Core.TypeNameFormatter.ForLog(context.GetType())} does not write through Npgsql, so its rows cannot be seeded.");
    }
    var entity = context.Model.FindEntityType(typeof(PerspectiveRow<TModel>))
      ?? throw new InvalidOperationException(
        $"{model} is not a read model of {Whizbang.Core.TypeNameFormatter.ForLog(context.GetType())}.");
    var store = new EFCorePostgresPerspectiveStore<TModel>(context, PerspectiveRowTables.TableOf(entity)!);
    var sink = new EFCorePostgresPerspectiveWriteSink(context, clock);

    var written = 0;
    var batch = new List<(Guid Id, PendingPerspectiveWrite Write)>(batchSize);
    foreach (var row in rows) {
      var (document, values) = form.Of(row.Model);
      var metadata = new PerspectiveMetadata {
        EventType = SEED_EVENT_TYPE,
        EventId = row.Id.ToString(),
        Timestamp = clock.GetUtcNow().UtcDateTime,
      };
      // A stated scope replaces the one an overwritten row holds; an Npgsql context always prepares the write.
      var write = store.PrepareWrite(row.Id, document, row.Scope ?? new PerspectiveScope(), row.Scope is not null, metadata,
          PerspectiveRowVersion.Unchecked, values)!;
      batch.Add((row.Id, write));
      if (batch.Count == batchSize) {
        written += await _loadAsync(sink, batch, model, cancellationToken).ConfigureAwait(false);
        batch.Clear();
      }
    }
    if (batch.Count > 0) {
      written += await _loadAsync(sink, batch, model, cancellationToken).ConfigureAwait(false);
    }
    return written;
  }

  private static async Task<int> _loadAsync(
      EFCorePostgresPerspectiveWriteSink sink, List<(Guid Id, PendingPerspectiveWrite Write)> batch, string model,
      CancellationToken cancellationToken) {
    var outcomes = await sink.LoadAsync([.. batch.Select(b => b.Write)], cancellationToken).ConfigureAwait(false);
    for (var i = 0; i < outcomes.Count; i++) {
      if (outcomes[i].Status != PerspectiveWriteStatus.Written) {
        throw new InvalidOperationException(
          $"Seeding {model} row {batch[i].Id} ended {outcomes[i].Status}.", outcomes[i].Error);
      }
    }
    return outcomes.Count;
  }
}
