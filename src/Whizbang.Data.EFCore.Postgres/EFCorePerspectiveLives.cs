// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The records of a perspective as an Entity Framework context maps them (#3063). The generated configuration maps a
/// row's life (the <c>deleted_id</c> key column) on the row's field; a hand-configured context maps none, and every row
/// it reads is live. Reads narrow to the live record, or to deleted ones, only through these.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#reading-deleted-records</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteLensTests.cs</tests>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteStoreSqlTests.cs</tests>
internal static class EFCorePerspectiveLives {
  /// <summary>Whether the context maps the model's rows by their life.</summary>
  public static bool Maps<TModel>(DbContext context) where TModel : class =>
    context.Model.FindEntityType(typeof(PerspectiveRow<TModel>))?.FindProperty(PerspectiveLives.KEY_MEMBER) is not null;

  /// <summary>The live records of <paramref name="rows"/>; all of them when the context maps no lives.</summary>
  public static IQueryable<PerspectiveRow<TModel>> Live<TModel>(IQueryable<PerspectiveRow<TModel>> rows, DbContext context)
      where TModel : class =>
    Maps<TModel>(context)
      ? rows.Where(r => EF.Property<Guid>(r, PerspectiveLives.KEY_MEMBER) == PerspectiveLives.LiveKey)
      : rows;

  /// <summary>The deleted records of <paramref name="rows"/>; none when the context maps no lives.</summary>
  public static IQueryable<PerspectiveRow<TModel>> Deleted<TModel>(IQueryable<PerspectiveRow<TModel>> rows, DbContext context)
      where TModel : class =>
    Maps<TModel>(context)
      ? rows.Where(r => EF.Property<Guid>(r, PerspectiveLives.KEY_MEMBER) != PerspectiveLives.LiveKey)
      : rows.Where(_ => false);

  /// <summary>One life of a stream: the live record for the sentinel, a deleted one by its deleting event's id.</summary>
  public static IQueryable<PerspectiveRow<TModel>> Life<TModel>(IQueryable<PerspectiveRow<TModel>> rows, DbContext context, Guid deletedId)
      where TModel : class =>
    Maps<TModel>(context)
      ? rows.Where(r => EF.Property<Guid>(r, PerspectiveLives.KEY_MEMBER) == deletedId)
      : rows.Where(_ => false);

  /// <summary>
  /// The predicate, with a leading AND, that narrows a raw statement to the live record; empty for no lives. The text is
  /// the writes' (<see cref="Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeys.LivePredicate"/>), and the
  /// <c>PerspectiveLives</c> startup step refuses a table whose catalog and model disagree on lives (#3159), so a read
  /// through the model and a write narrow to the same record.
  /// </summary>
  public static string LivePredicate<TModel>(DbContext context, string qualifier = "") where TModel : class =>
    Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeys.LivePredicate(
      Maps<TModel>(context)
        ? Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeyShape.LivesKey
        : Whizbang.Data.Postgres.Perspectives.PerspectiveLifeKeyShape.NoLives,
      qualifier);
}

/// <summary>Which records of a perspective a lens access reads (#3063).</summary>
internal enum LensRecordSet {
  /// <summary>The live record of each stream: the default.</summary>
  Live,

  /// <summary>Every record, live and deleted.</summary>
  All,

  /// <summary>Deleted records only.</summary>
  Deleted,
}

/// <summary>
/// The rows a lens access starts from, in one place (#3063): materialized with the service's keys, tracked for a Split
/// model's hydrator and not otherwise, expired TTL rows hidden, and narrowed to the record set the access reads.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#reading-deleted-records</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/SoftDeleteLensTests.cs</tests>
internal static class LensRecords {
  /// <summary>The rows of <typeparamref name="TModel"/> an access reading <paramref name="set"/> starts from.</summary>
  public static IQueryable<PerspectiveRow<TModel>> Of<TModel>(DbContext context, LensRecordSet set) where TModel : class {
    // #2918: the rows this query materializes open their sealed members with the service's keys.
    Perspectives.ProtectedDocumentMembers.UseKeysOf(context);
    IQueryable<PerspectiveRow<TModel>> rows;
    if (SplitModeChangeTrackerHydrator.HasHydrator(typeof(PerspectiveRow<TModel>))) {
      SplitModeChangeTrackerHydrator.EnsureHooked(context);
      rows = context.Set<PerspectiveRow<TModel>>().AsQueryable();
    } else {
      rows = context.Set<PerspectiveRow<TModel>>().AsNoTracking();
    }
    rows = LensExpiryFilter.Apply(rows);
    return set switch {
      LensRecordSet.Live => EFCorePerspectiveLives.Live(rows, context),
      LensRecordSet.Deleted => EFCorePerspectiveLives.Deleted(rows, context),
      _ => rows,
    };
  }

  /// <summary>
  /// A stream's model in <paramref name="rows"/>: the live record's, or, for an access that reads deleted records only,
  /// the most recently deleted one's.
  /// </summary>
  public static async Task<TModel?> ByIdAsync<TModel>(
      DbContext context, IQueryable<PerspectiveRow<TModel>> rows, LensRecordSet set, Guid id, CancellationToken cancellationToken)
      where TModel : class {
    if (set == LensRecordSet.Deleted) {
      return EFCorePerspectiveLives.Maps<TModel>(context)
        ? LensRowReads.DataOf(await rows.Where(r => r.Id == id).OrderByDescending(r => r.DeletedAt).FirstOrDefaultAsync(cancellationToken))
        : null;
    }
    var live = set == LensRecordSet.All ? EFCorePerspectiveLives.Live(rows, context) : rows;
    return LensRowReads.DataOf(await live.OrderBy(r => r.Id).FirstOrDefaultAsync(r => r.Id == id, cancellationToken));
  }

  /// <summary>One deleted life of a stream in <paramref name="rows"/>, by its deleting event's id.</summary>
  public static async Task<TModel?> LifeAsync<TModel>(
      DbContext context, IQueryable<PerspectiveRow<TModel>> rows, Guid id, Guid deletedId, CancellationToken cancellationToken)
      where TModel : class =>
    deletedId == PerspectiveLives.LiveKey
      ? null
      : LensRowReads.DataOf(await EFCorePerspectiveLives.Life(rows, context, deletedId).FirstOrDefaultAsync(r => r.Id == id, cancellationToken));
}
