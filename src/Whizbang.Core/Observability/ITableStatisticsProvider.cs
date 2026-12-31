// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Observability;

/// <summary>
/// Provides estimated table sizes and queue depths for Whizbang infrastructure tables.
/// Implementations use database-specific catalog queries
/// (e.g., PostgreSQL pg_stat_user_tables + pg_total_relation_size).
/// </summary>
/// <docs>operations/observability/metrics#table-statistics</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/Observability/TableStatisticsCollectorBranchTests.cs:ProviderRegistered_PopulatesMetricsThenWaitsAsync</tests>
/// <tests>tests/Whizbang.Core.Component.Tests/Observability/TableStatisticsCollectorBranchTests.cs:ProviderThrows_LogsAndContinuesLoopAsync</tests>
public interface ITableStatisticsProvider {
  /// <summary>
  /// Returns the name of the database the readings come from, which every table-statistics gauge carries as its
  /// <c>database</c> tag.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Services on different databases report the same <c>wh_</c> tables, so without the name, two databases'
  /// <c>wh_outbox</c> would be one series each overwrote. A provider's database does not change, so the collector
  /// asks until it has an answer and keeps it.
  /// </para>
  /// <para>Defaults to null, so a provider written before the tag existed reports its gauges without it.</para>
  /// </remarks>
  /// <param name="ct">Cancels the read.</param>
  /// <returns>The database name, or null where the provider cannot name it.</returns>
  /// <docs>operations/observability/metrics#table-statistics-database</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsContractTests.cs:AProviderThatCannotNameItsDatabase_AnswersNullAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresTableStatisticsProviderTests.cs:GetDatabaseNameAsync_IsTheDatabaseTheConnectionReadsAsync</tests>
  Task<string?> GetDatabaseNameAsync(CancellationToken ct = default) => Task.FromResult<string?>(null);

  /// <summary>
  /// Returns estimated disk size in bytes per table name.
  /// Uses database catalog statistics, with no table scans.
  /// </summary>
  Task<IReadOnlyDictionary<string, long>> GetEstimatedTableSizesAsync(CancellationToken ct = default);

  /// <summary>
  /// Returns unprocessed message count per queue (inbox, outbox).
  /// Uses partial index scans, cheap on indexed columns.
  /// </summary>
  Task<IReadOnlyDictionary<string, long>> GetQueueDepthsAsync(CancellationToken ct = default);

  /// <summary>
  /// Returns a per-table bloat ratio: heap bytes per live row divided by the expected row width.
  /// Roughly 1.0 means the heap is about the size its rows need; a large sustained multiple means
  /// the table is carrying space it cannot use: dead tuples awaiting vacuum, or bytes from a
  /// dropped column, which Postgres keeps in every pre-existing row until the table is rewritten.
  /// </summary>
  /// <remarks>
  /// Defaults to empty so providers that cannot estimate this keep working unchanged; the gauge
  /// simply reports nothing for them.
  /// </remarks>
  Task<IReadOnlyDictionary<string, double>> GetTableBloatRatiosAsync(CancellationToken ct = default) =>
    Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double>());

  /// <summary>
  /// Returns, per table, what its size is made of and how many rows it holds, from one catalog read.
  /// </summary>
  /// <remarks>
  /// <para>
  /// One reading answers the size, the split of that size into heap, TOAST and indexes, the live row
  /// count and the bloat ratio for every table, so a refresh costs one catalog statement however many
  /// tables the schema holds. A provider that implements this is asked for nothing else about tables
  /// on a refresh: the sizes and bloat ratios are taken from it.
  /// </para>
  /// <para>
  /// The number of tables answered is bounded by the provider. Tables past its cap, smallest first,
  /// are summed under <see cref="TableStatisticsOptions.OTHER_TABLES"/>, so the totals are preserved
  /// while the number of series is not allowed to grow with the schema.
  /// </para>
  /// <para>
  /// Defaults to empty, which tells the collector to ask the older per-reading methods instead, so a
  /// provider written before this existed keeps reporting exactly what it reported.
  /// </para>
  /// </remarks>
  /// <param name="ct">Cancels the read.</param>
  /// <returns>The storage reading per table name, or empty where the provider does not offer one.</returns>
  /// <docs>operations/observability/metrics#table-statistics</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsContractTests.cs:AProviderWithoutTheMeasuredReadings_AnswersEmptyRatherThanFailingAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresTableStatisticsProviderTests.cs:GetTableStorageAsync_SplitsEachTableIntoHeapToastAndIndexesAsync</tests>
  Task<IReadOnlyDictionary<string, TableStorageStatistics>> GetTableStorageAsync(CancellationToken ct = default) =>
    Task.FromResult<IReadOnlyDictionary<string, TableStorageStatistics>>(
      new Dictionary<string, TableStorageStatistics>());

  /// <summary>
  /// Samples the event store and reports its stored bytes by event type, when this instance takes the
  /// window's claim.
  /// </summary>
  /// <remarks>
  /// <para>
  /// The table sizes say how large the event store is; this says which event types the bytes belong to,
  /// and where each event's bytes sit: payload and metadata, the event-store pointer row, and the outbox's inline
  /// metadata (see <see cref="EventStoreBytesParts"/>). That is what decides whether a type
  /// should be excluded from audit, marked ephemeral or slimmed, a decision otherwise made with ad-hoc SQL.
  /// </para>
  /// <para>
  /// Reading every row would cost as much as the table is large, so the reading is a sample of the table's
  /// pages, and the totals are extrapolated from it. One instance of the fleet takes it per window: the
  /// claim is <see cref="EventTypeSampleRequest.ClaimKey"/>, and an instance that does not get it answers
  /// null without reading anything.
  /// </para>
  /// <para>Defaults to null, so a provider that does not sample reports nothing.</para>
  /// </remarks>
  /// <param name="request">The window's claim, the share of the table to read, and the cap on types.</param>
  /// <param name="ct">Cancels the read.</param>
  /// <returns>
  /// The sample per event type, or null where another instance holds the window or the provider does not sample.
  /// </returns>
  /// <docs>operations/observability/metrics#event-type-bytes</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresTableStatisticsProviderTests.cs:SampleEventTypeBytesAsync_AtAFullSample_ReportsEachTypesBytesAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsContractTests.cs:AProviderThatDoesNotSample_AnswersNullAsync</tests>
  Task<IReadOnlyDictionary<string, EventTypeBytes>?> SampleEventTypeBytesAsync(
      EventTypeSampleRequest request, CancellationToken ct = default) =>
    Task.FromResult<IReadOnlyDictionary<string, EventTypeBytes>?>(null);

  /// <summary>
  /// Reads how much storage cleanup has left to do (#2289): per maintenance task whose predicate an index serves, the
  /// rows it would remove now, counted up to <see cref="PendingReclamationRequest.CountCap"/>; and per incomplete
  /// ephemeral history walk, the events it has yet to visit.
  /// </summary>
  /// <remarks>
  /// <para>
  /// One instance of the fleet reads per window: the claim is <see cref="PendingReclamationRequest.ClaimKey"/>, and an
  /// instance that does not get it answers null without reading anything. A task whose count no index serves is left
  /// out of the reading rather than guessed.
  /// </para>
  /// <para>Defaults to null, so a provider that does not count reports nothing.</para>
  /// </remarks>
  /// <param name="request">The window's claim and the cap on each count.</param>
  /// <param name="ct">Cancels the read.</param>
  /// <returns>The reading, or null where another instance holds the window or the provider does not count.</returns>
  /// <docs>operations/observability/metrics#pending-reclamation</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsContractTests.cs:AProviderThatDoesNotCountPendingReclamation_AnswersNullAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PendingReclamationSqlTests.cs:EachTask_CountsWhatItWouldRemove_AndNothingElseAsync</tests>
  Task<PendingReclamation?> SamplePendingReclamationAsync(PendingReclamationRequest request, CancellationToken ct = default) =>
    Task.FromResult<PendingReclamation?>(null);

  /// <summary>
  /// Returns the indexes on the framework's tables that nothing has scanned since the statistics were last reset, by
  /// index name, with their table and size.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Every index costs on every write to its table and holds space on disk, so one nothing reads is worth knowing
  /// about. This is a report and nothing more: an index with no scans may serve a rare path, so nothing acts on it.
  /// </para>
  /// <para>
  /// An index that enforces a constraint (unique, primary key, exclusion) is never reported, because it does its work
  /// whether or not a query reads it. The number answered is bounded the same way as the tables: past the cap, the
  /// smallest are summed under <see cref="TableStatisticsOptions.OTHER_TABLES"/>.
  /// </para>
  /// <para>Defaults to empty, so an engine that does not count index scans reports nothing rather than every index.</para>
  /// </remarks>
  /// <param name="ct">Cancels the read.</param>
  /// <returns>The unused indexes by name, or empty where the provider does not count index scans.</returns>
  /// <docs>operations/observability/metrics#unused-indexes</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsContractTests.cs:AProviderWithoutIndexStatistics_ReportsNoUnusedIndexesAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresTableStatisticsProviderTests.cs:GetUnusedIndexesAsync_ReportsTheIndexesNothingScanned_WithTheirSizeAsync</tests>
  Task<IReadOnlyDictionary<string, UnusedIndex>> GetUnusedIndexesAsync(CancellationToken ct = default) =>
    Task.FromResult<IReadOnlyDictionary<string, UnusedIndex>>(new Dictionary<string, UnusedIndex>());

  /// <summary>
  /// The ratio each table's latest recorded rewrite left it at (<c>wh_table_rewrite_history.bloat_after</c>, #2319):
  /// the floor the post-rewrite guard measures regrowth from.
  /// </summary>
  /// <param name="ct">Cancels the read.</param>
  /// <returns>The latest post-rewrite ratio by table, or empty where the provider keeps no rewrite history (the default).</returns>
  /// <docs>operations/observability/metrics#table-rewrites</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsContractTests.cs:AProviderWithoutRewriteHistory_ReportsNoFloorsAsync</tests>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/PostgresTableStatisticsProviderTests.cs:GetRewriteFloorsAsync_ReadsTheLatestRewritePerTableAsync</tests>
  Task<IReadOnlyDictionary<string, double>> GetRewriteFloorsAsync(CancellationToken ct = default) =>
    Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double>());

  /// <summary>
  /// Returns, per table, how much reading has been done by sequential scan rather than by index.
  /// </summary>
  /// <remarks>
  /// <para>
  /// What a filter costs cannot be told from the shape of the model. A perspective with no index on
  /// the field it is filtered by is free while it holds two hundred rows and is a third of a
  /// service's database time when it holds two million, and nothing about the declaration changes
  /// in between. This is the counter that does change.
  /// </para>
  /// <para>
  /// Defaults to empty so an engine that does not keep these counters reports nothing rather than
  /// failing. An advisory built on it then simply has nothing to say, which is the correct answer
  /// where the measurement does not exist.
  /// </para>
  /// </remarks>
  /// <param name="ct">Cancels the read.</param>
  /// <returns>The scan statistics per table name.</returns>
  Task<IReadOnlyDictionary<string, TableScanStatistics>> GetTableScanStatisticsAsync(CancellationToken ct = default) =>
    Task.FromResult<IReadOnlyDictionary<string, TableScanStatistics>>(new Dictionary<string, TableScanStatistics>());

  /// <summary>
  /// Returns, per table, the document filters the database has measured as expensive.
  /// </summary>
  /// <remarks>
  /// <para>
  /// Where the engine records statement statistics, the advice can name the filter rather than only
  /// the table. Scan counters say reading is happening; this says what was reading.
  /// </para>
  /// <para>
  /// Defaults to empty, and an implementation is expected to answer empty rather than throw when
  /// the statistics are not collected. Naming the filter is an improvement on the advice, never a
  /// condition of it, so an engine without it still advises on the table.
  /// </para>
  /// </remarks>
  /// <param name="ct">Cancels the read.</param>
  /// <returns>The measured filters per table name, or empty where none are recorded.</returns>
  Task<IReadOnlyDictionary<string, IReadOnlyList<ExpensivePredicate>>> GetExpensivePredicatesAsync(
      CancellationToken ct = default) =>
    Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<ExpensivePredicate>>>(
      new Dictionary<string, IReadOnlyList<ExpensivePredicate>>());
}

/// <summary>
/// A filter the database has measured as expensive, and the field it reads.
/// </summary>
/// <remarks>
/// This is what turns "look at this perspective" into "promote this property". The scan counters
/// say a table is being read through; this says which filter was doing the reading, which is the
/// difference between a finding someone has to investigate and one they can act on.
/// </remarks>
/// <param name="Document">The stored document the field is read out of: data, metadata or scope.</param>
/// <param name="Field">The field read out of it, as the filter names it.</param>
/// <param name="Calls">How many times the statement ran over the measured window.</param>
/// <param name="MeanMilliseconds">Its mean execution time, which is what makes it worth naming.</param>
/// <docs>operations/diagnostics/whiz306</docs>
public readonly record struct ExpensivePredicate(
    string Document, string Field, long Calls, double MeanMilliseconds);

/// <summary>
/// How much of a table's reading has been done by sequential scan, and how much by index.
/// </summary>
/// <param name="SequentialScans">Sequential scans started since the counters were last reset.</param>
/// <param name="SequentialRowsRead">
/// Live rows returned by those scans. This is the number that says what the scanning cost, because
/// a sequential scan of a small table is cheap however often it happens.
/// </param>
/// <param name="IndexScans">Index scans started, which is what the sequential ones are weighed against.</param>
/// <docs>operations/observability/metrics#table-statistics</docs>
public readonly record struct TableScanStatistics(
    long SequentialScans, long SequentialRowsRead, long IndexScans);

/// <summary>
/// What one table's size is made of, and how many rows it holds.
/// </summary>
/// <remarks>
/// The three byte components add up to <see cref="TotalBytes"/>, which is the size
/// <c>whizbang.table.estimated_bytes</c> reports, so a dashboard can show the split without the total
/// changing meaning.
/// </remarks>
/// <param name="HeapBytes">The table's own pages: the rows stored inline, plus its free space and visibility maps.</param>
/// <param name="ToastBytes">
/// Values too large to store inline (large JSON documents, long strings), kept in the table's TOAST
/// relation together with that relation's index.
/// </param>
/// <param name="IndexBytes">Every index on the table.</param>
/// <param name="LiveRows">
/// The planner's estimate of the rows the table holds, refreshed by every <c>ANALYZE</c> and
/// <c>VACUUM</c>, which autovacuum runs on its own.
/// </param>
/// <param name="BloatRatio">
/// Heap bytes per live row over the width those rows should need, or null where the table is too
/// small for the ratio to mean anything, or has no column statistics to size its rows by. See <see cref="ITableStatisticsProvider.GetTableBloatRatiosAsync"/>.
/// </param>
/// <docs>operations/observability/metrics#table-statistics</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsMetricsStorageTests.cs:TotalBytes_IsTheSumOfTheThreeComponentsAsync</tests>
public readonly record struct TableStorageStatistics(
    long HeapBytes, long ToastBytes, long IndexBytes, long LiveRows, double? BloatRatio) {
  /// <summary>The table's whole size on disk: heap, TOAST and indexes together.</summary>
  public long TotalBytes => HeapBytes + ToastBytes + IndexBytes;

  /// <summary>
  /// The TOAST relation's bloat ratio (#2319): its bytes over its live chunks times a quarter page, the chunk count
  /// floored at the row floor; null where there is no TOAST relation, its chunk count is unknown, or the table is too
  /// small for a ratio. <see cref="BloatRatio"/> is the heap's.
  /// </summary>
  /// <docs>operations/observability/metrics#table-statistics</docs>
  public double? ToastBloatRatio { get; init; }

  /// <summary>
  /// The heap bytes a rewrite would free now (#2319): the heap's size less what its live rows are expected to occupy,
  /// at least 0; null where <see cref="BloatRatio"/> is. Summed under the cap's rollup.
  /// </summary>
  /// <docs>operations/observability/metrics#table-statistics</docs>
  public long? ReclaimableHeapBytes { get; init; }

  /// <summary>
  /// The TOAST bytes a rewrite would free now (#2319): the TOAST relation's size less what its live chunks occupy, at
  /// least 0; null where <see cref="ToastBloatRatio"/> is. Summed under the cap's rollup.
  /// </summary>
  /// <docs>operations/observability/metrics#table-statistics</docs>
  public long? ReclaimableToastBytes { get; init; }
}

/// <summary>An index nothing has scanned since the statistics were last reset, and what it costs on disk.</summary>
/// <param name="TableName">The table the index is on; a partitioned table's own name for an index on its partitions.</param>
/// <param name="Bytes">The index's size on disk, its partitions' sizes summed for an index on a partitioned table.</param>
/// <docs>operations/observability/metrics#unused-indexes</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsMetricsUnusedIndexTests.cs</tests>
public readonly record struct UnusedIndex(string TableName, long Bytes);

/// <summary>What one sample of the event store by event type reads.</summary>
/// <param name="ClaimKey">The window's claim; the instance that takes it samples, the others do not.</param>
/// <param name="SamplePercent">The share of the table's pages read, greater than 0 and at most 100.</param>
/// <param name="MaxEventTypes">
/// The most event types reported by name, at least 1; the rest are summed under
/// <see cref="TableStatisticsOptions.OTHER_EVENT_TYPES"/>.
/// </param>
/// <param name="MaxRows">
/// About how many rows of each table the sample reads, at most (#2912): each table is read at the smaller of
/// <paramref name="SamplePercent"/> and the share that reads this many rows by the catalog's estimate.
/// </param>
/// <docs>operations/observability/metrics#event-type-bytes</docs>
public readonly record struct EventTypeSampleRequest(
    string ClaimKey, double SamplePercent, int MaxEventTypes,
    int MaxRows = TableStatisticsOptions.DEFAULT_EVENT_TYPE_SAMPLE_MAX_ROWS) {
  /// <summary>The bytes the whole table holds, estimated from the bytes the sample read.</summary>
  /// <param name="sampledBytes">The bytes the sample read.</param>
  /// <returns>The sampled bytes scaled up by the share of the table that was not read.</returns>
  /// <remarks>
  /// A sample of pages reads each page with the same probability, so the bytes it reads are, in expectation, the
  /// table's bytes times that share.
  /// </remarks>
  public long Extrapolate(long sampledBytes) => Extrapolate(sampledBytes, SamplePercent);

  /// <summary>
  /// The bytes a whole table holds, estimated from the bytes a sample of <paramref name="percent"/> of its pages read
  /// (#2912: each table of the sample is read at its own share).
  /// </summary>
  /// <param name="sampledBytes">The bytes the sample read.</param>
  /// <param name="percent">The share of the table's pages the sample read, greater than 0 and at most 100.</param>
  /// <returns>The sampled bytes scaled up by the share of the table that was not read.</returns>
  public static long Extrapolate(long sampledBytes, double percent) =>
    (long)Math.Round(sampledBytes * 100d / percent, MidpointRounding.AwayFromZero);
}

/// <summary>
/// The values of the <c>part</c> tag on the event-type gauges: where in the database an event type's bytes are stored.
/// </summary>
/// <remarks>
/// An event is stored in up to three places, and each has its own remedy, so each is its own series: the body
/// (<see cref="DATA"/> and <see cref="METADATA"/>, in <c>wh_event_body</c>) shrinks by slimming the event or marking
/// it ephemeral, the pointer row (<see cref="POINTER_ROW"/>, in <c>wh_event_store</c>) is paid once per event whatever
/// its body, and the outbox copy of the metadata (<see cref="OUTBOX_METADATA"/>, in <c>wh_outbox</c>) is held only
/// until the outbox row is purged.
/// </remarks>
/// <docs>operations/observability/metrics#event-type-bytes-parts</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsMetricsEventTypeTests.cs</tests>
public static class EventStoreBytesParts {
#pragma warning disable CA1707
  /// <summary>The event's payload, stored in <c>wh_event_body.event_data</c>.</summary>
  public const string DATA = "data";

  /// <summary>The event's envelope metadata, mostly hops, stored in <c>wh_event_body.metadata</c>.</summary>
  public const string METADATA = "metadata";

  /// <summary>The event's whole row in <c>wh_event_store</c>: its identity, stream, type, scope and ordering.</summary>
  public const string POINTER_ROW = "pointer";

  /// <summary>The metadata an outbox row carries inline beside the event it publishes, in <c>wh_outbox.metadata</c>.</summary>
  public const string OUTBOX_METADATA = "outbox_metadata";
#pragma warning restore CA1707
}

/// <summary>What one part of an event type's storage holds, from a sample.</summary>
/// <param name="SampledRows">How many rows of the part the sample read; zero where it read none.</param>
/// <param name="MeanBytes">The mean stored size of the part per row read, after any compression.</param>
/// <param name="EstimatedTotalBytes">The part's bytes for every row of the type, extrapolated from the share sampled.</param>
/// <docs>operations/observability/metrics#event-type-bytes-parts</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsMetricsEventTypeTests.cs</tests>
public readonly record struct EventPartBytes(long SampledRows, double MeanBytes, long EstimatedTotalBytes);

/// <summary>The stored bytes of one event type, from a sample of the event store, by part.</summary>
/// <param name="Data">The payload, in the event body table.</param>
/// <param name="Metadata">The envelope metadata, in the event body table.</param>
/// <param name="PointerRow">The event-store row every event has, whether or not its body is still stored.</param>
/// <param name="OutboxMetadata">The metadata outbox rows for events of the type carry inline.</param>
/// <docs>operations/observability/metrics#event-type-bytes</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsMetricsEventTypeTests.cs</tests>
public readonly record struct EventTypeBytes(
    EventPartBytes Data, EventPartBytes Metadata, EventPartBytes PointerRow, EventPartBytes OutboxMetadata);
