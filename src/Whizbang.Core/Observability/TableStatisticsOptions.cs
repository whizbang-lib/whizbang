// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Observability;

/// <summary>
/// Settings for the table statistics the <c>Whizbang.TableStatistics</c> meter reports, bound from the
/// <c>Whizbang:TableStatistics</c> configuration section.
/// </summary>
/// <remarks>
/// Every framework table and every perspective table in the service's schema is reported, and a
/// service can declare as many perspectives as it likes. The cap is what keeps the number of series a
/// metrics backend has to store from growing with the schema.
/// </remarks>
/// <docs>operations/observability/metrics#table-statistics</docs>
/// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsRegistrationTests.cs</tests>
public sealed class TableStatisticsOptions {
#pragma warning disable CA1707
  /// <summary>
  /// The <c>table_name</c> the tables past <see cref="MaxTrackedTables"/> are summed under. No table
  /// the framework reports can have this name, because every reported table's name starts with
  /// <c>wh_</c>.
  /// </summary>
  public const string OTHER_TABLES = "other";

  /// <summary>The default for <see cref="MaxTrackedTables"/>.</summary>
  public const int DEFAULT_MAX_TRACKED_TABLES = 500;

  /// <summary>
  /// The <c>event_type</c> the event types past <see cref="MaxEventTypes"/> are summed under. No stored
  /// event type can have this name, because every stored one names its assembly after a comma.
  /// </summary>
  public const string OTHER_EVENT_TYPES = "other";

  /// <summary>The default for <see cref="MaxEventTypes"/>.</summary>
  public const int DEFAULT_MAX_EVENT_TYPES = 50;

  /// <summary>The default for <see cref="EventTypeSamplePercent"/>.</summary>
  public const double DEFAULT_EVENT_TYPE_SAMPLE_PERCENT = 1;

  /// <summary>The default for <see cref="PendingReclamationCountCap"/>.</summary>
  public const int DEFAULT_PENDING_RECLAMATION_COUNT_CAP = 10_000;

  /// <summary>The default for <see cref="EventTypeSampleMaxRows"/>.</summary>
  public const int DEFAULT_EVENT_TYPE_SAMPLE_MAX_ROWS = 5_000;

  /// <summary>The default for <see cref="SampleJitter"/>.</summary>
  public const double DEFAULT_SAMPLE_JITTER = 0.25;
#pragma warning restore CA1707

  /// <summary>
  /// The default for <see cref="PendingReclamationSampleInterval"/>: thirty minutes (#2912; five before, which read every
  /// database of a shared server every five minutes for a gauge).
  /// </summary>
  public static readonly TimeSpan DefaultPendingReclamationSampleInterval = TimeSpan.FromMinutes(30);

  /// <summary>The default for <see cref="CollectionInterval"/>: five minutes (#2349; thirty seconds before).</summary>
  public static readonly TimeSpan DefaultCollectionInterval = TimeSpan.FromMinutes(5);

  /// <summary>The default for <see cref="EventTypeSampleInterval"/>: one hour (#2912; fifteen minutes before).</summary>
  public static readonly TimeSpan DefaultEventTypeSampleInterval = TimeSpan.FromHours(1);

  /// <summary>
  /// How often each instance reads the tables' sizes, rows, bloat, unused indexes and queue depths into the gauges.
  /// Each reading is one catalog statement for every table, so it costs the same however much the tables hold. Must be
  /// greater than zero.
  /// </summary>
  /// <remarks>
  /// Configuration key <c>Whizbang:TableStatistics:CollectionInterval</c>, environment variable
  /// <c>Whizbang__TableStatistics__CollectionInterval</c>. Default <c>00:05:00</c>: sizes and bloat move over minutes.
  /// </remarks>
  /// <docs>operations/configuration/configuration-reference#tablestatisticsoptions</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsRegistrationTests.cs:TheCollectionInterval_BindsFromTheTableStatisticsSectionAsync</tests>
  /// <tests>tests/Whizbang.Core.Component.Tests/Observability/TableStatisticsCollectorIntervalTests.cs:TheConfiguredInterval_IsTheWaitBetweenCyclesAsync</tests>
  public TimeSpan CollectionInterval { get; set; } = DefaultCollectionInterval;

  /// <summary>
  /// How much each wait between collections is lengthened at random, as a fraction of <see cref="CollectionInterval"/>
  /// (#2349), so instances started together do not read the catalog together. Default 0.2; 0 gives a fixed interval, and
  /// a value outside 0 to 1 is held to that range.
  /// </summary>
  /// <docs>operations/observability/metrics#table-statistics-refresh</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Observability/TableStatisticsCollectorIntervalTests.cs:TwoCollectors_WaitDifferentTimes_SoTheirReadsSpreadAsync</tests>
  public double CollectionJitter { get; set; } = 0.2;

  /// <summary>
  /// The most tables reported by name. Past this, the smallest tables are summed under
  /// <see cref="OTHER_TABLES"/>: bytes and rows are added, so every total stays right, and the bloat
  /// ratio, which cannot be added, is not reported for them. Must be at least 1.
  /// </summary>
  /// <remarks>
  /// Configuration key <c>Whizbang:TableStatistics:MaxTrackedTables</c>, environment variable
  /// <c>Whizbang__TableStatistics__MaxTrackedTables</c>. Default 500. The cap is per database: each database's
  /// readings are folded at it, and each is reported under its own <c>database</c> tag.
  /// </remarks>
  /// <docs>operations/configuration/configuration-reference#tablestatisticsoptions</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsRegistrationTests.cs:MaxTrackedTables_BindsFromTheTableStatisticsSectionAsync</tests>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsRegistrationTests.cs:AValueNoReadingCouldHonor_IsRefusedNamingItsKeyAsync</tests>
  /// <tests>tests/Whizbang.Data.Dapper.Postgres.Tests/DapperTableStatisticsDatabaseTests.cs:TheConfiguredCap_FoldsTheSmallestTablesUnderOtherAsync</tests>
  public int MaxTrackedTables { get; set; } = DEFAULT_MAX_TRACKED_TABLES;

  /// <summary>
  /// How often the event store is sampled by event type. One instance of the fleet samples per interval;
  /// <see cref="TimeSpan.Zero"/> turns the sample off. Must not be negative.
  /// </summary>
  /// <remarks>
  /// Configuration key <c>Whizbang:TableStatistics:EventTypeSampleInterval</c>, environment variable
  /// <c>Whizbang__TableStatistics__EventTypeSampleInterval</c>. Default <c>01:00:00</c> (#2912).
  /// </remarks>
  public TimeSpan EventTypeSampleInterval { get; set; } = DefaultEventTypeSampleInterval;

  /// <summary>
  /// The share of the event store's pages one sample reads, as a percentage greater than 0 and at most 100.
  /// The cost of a sample grows with it; so does its accuracy for rare event types.
  /// </summary>
  /// <remarks>
  /// Configuration key <c>Whizbang:TableStatistics:EventTypeSamplePercent</c>, environment variable
  /// <c>Whizbang__TableStatistics__EventTypeSamplePercent</c>. Default 1.
  /// </remarks>
  public double EventTypeSamplePercent { get; set; } = DEFAULT_EVENT_TYPE_SAMPLE_PERCENT;

  /// <summary>
  /// About how many rows of each table one event-type sample reads, at most (#2912). Each table is sampled at the smaller
  /// of <see cref="EventTypeSamplePercent"/> and the share that reads this many rows by the catalog's row estimate, so
  /// a sample costs the same however large the store grows. Must be at least 1.
  /// </summary>
  /// <remarks>
  /// Configuration key <c>Whizbang:TableStatistics:EventTypeSampleMaxRows</c>, environment variable
  /// <c>Whizbang__TableStatistics__EventTypeSampleMaxRows</c>. Default 5000.
  /// </remarks>
  /// <docs>operations/observability/metrics#event-type-bytes</docs>
  /// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/EventTypeSampleSharesTests.cs:TheShare_ReadsAboutTheCap_AndNeverMoreThanAskedAsync</tests>
  public int EventTypeSampleMaxRows { get; set; } = DEFAULT_EVENT_TYPE_SAMPLE_MAX_ROWS;

  /// <summary>
  /// The most event types reported by name, the largest by bytes. The rest are summed under
  /// <see cref="OTHER_EVENT_TYPES"/>, so the number of series stays bounded however many types a service
  /// declares. Must be at least 1.
  /// </summary>
  /// <remarks>
  /// Configuration key <c>Whizbang:TableStatistics:MaxEventTypes</c>, environment variable
  /// <c>Whizbang__TableStatistics__MaxEventTypes</c>. Default 50.
  /// </remarks>
  public int MaxEventTypes { get; set; } = DEFAULT_MAX_EVENT_TYPES;

  /// <summary>
  /// How often how much storage cleanup has left to do is read into the <c>Whizbang.Maintenance</c> meter (#2289). One
  /// instance of the fleet reads per interval; <see cref="TimeSpan.Zero"/> turns the reading off. Must not be negative.
  /// </summary>
  /// <remarks>
  /// Configuration key <c>Whizbang:TableStatistics:PendingReclamationSampleInterval</c>, environment variable
  /// <c>Whizbang__TableStatistics__PendingReclamationSampleInterval</c>. Default <c>00:30:00</c> (#2912).
  /// </remarks>
  /// <docs>operations/observability/metrics#pending-reclamation</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsRegistrationTests.cs:ThePendingReclamationReading_BindsFromTheTableStatisticsSectionAsync</tests>
  public TimeSpan PendingReclamationSampleInterval { get; set; } = DefaultPendingReclamationSampleInterval;

  /// <summary>
  /// The most rows one cleanup task's pending count reads (#2289). A count that reaches it is reported as at least this
  /// many, so a reading costs the same however large the backlog is. Must be at least 1.
  /// </summary>
  /// <remarks>
  /// Configuration key <c>Whizbang:TableStatistics:PendingReclamationCountCap</c>, environment variable
  /// <c>Whizbang__TableStatistics__PendingReclamationCountCap</c>. Default 10000.
  /// </remarks>
  /// <docs>operations/observability/metrics#pending-reclamation</docs>
  /// <tests>tests/Whizbang.Core.Tests/Observability/TableStatisticsRegistrationTests.cs:WithoutConfiguration_PendingReclamationIsReadEveryThirtyMinutes_CountingUpToTenThousandAsync</tests>
  public int PendingReclamationCountCap { get; set; } = DEFAULT_PENDING_RECLAMATION_COUNT_CAP;

  /// <summary>
  /// How far into its window the event-type sample and the pending-reclamation reading start, at most, as a share of
  /// their interval drawn at random for each run (#2911). Each database's windows are already shifted by a phase read
  /// from its name, so databases sharing a server read at different times; this spreads one database's instances inside
  /// the window too. From 0 to 0.5, so a run never leaves the window it claims.
  /// </summary>
  /// <remarks>
  /// Configuration key <c>Whizbang:TableStatistics:SampleJitter</c>, environment variable
  /// <c>Whizbang__TableStatistics__SampleJitter</c>. Default 0.25.
  /// </remarks>
  /// <docs>operations/observability/metrics#when-the-readings-run</docs>
  /// <tests>tests/Whizbang.Core.Component.Tests/Observability/PendingReclamationSamplerTests.cs:TheJitter_DelaysTheRunInsideItsWindow_AndTheClaimIsStillTheWindowAsync</tests>
  public double SampleJitter { get; set; } = DEFAULT_SAMPLE_JITTER;
}
