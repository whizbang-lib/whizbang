// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Npgsql;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The era fixtures, proven (#3010): each writes the shape its era's recognizer counts (a query over one store, or the
/// census for a pair era), on a pair that held none of it before. And the derivation of eras from the schema: every column
/// of every history table names the era its absence opens, or why it opens none.
/// </summary>
/// <docs>resilience/integrity-convergence-harness#the-era-matrix</docs>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class IntegrityEraFixtureTests : EFCoreTestBase {
  /// <summary>
  /// The pair every fixture starts from: an origin stream of four entries, the consumer holding the first, second and
  /// fourth with their positions and versions, never the third.
  /// </summary>
  internal sealed record EraBase(ConvergencePair Pair, Guid Stream, IReadOnlyList<Guid> Entries) {
    public TwoServiceHarness H => Pair.Harness;

    public IReadOnlyList<Guid> Delivered => [Entries[0], Entries[1], Entries[3]];

    public Guid Undelivered => Entries[2];
  }

  /// <summary>
  /// The base pair, built as every era test builds it: epochs and audit windows 10 wide, the stream's four entries at the
  /// start, then entries of a filler stream until the first epoch closes, all delivered with their positions and versions
  /// except the stream's third entry.
  /// </summary>
  internal static async Task<EraBase> BaseAsync(ConvergencePair pair) {
    await EraFixtures.UseEpochWidthAsync(pair.Harness, 10);
    var stream = TrackedGuid.New().Value;
    var fillers = TrackedGuid.New().Value;
    var entries = await pair.Harness.EmitAsync([.. Enumerable.Range(1, 4).Select(n => ConvergenceEmit.Of(stream, new EntryAppended(stream, n)))]);
    var filled = new List<Guid>();
    await EraFixtures.FillToAsync(pair.Harness, 12, n => ConvergenceEmit.Of(fillers, new EntryAppended(fillers, n)), filled);
    var b = new EraBase(pair, stream, entries);
    _ = await pair.Harness.DeliverAsync([.. b.Delivered, .. filled], withStreamVersion: true);
    return b;
  }

  /// <summary>Each era's fixture, applied to the base pair.</summary>
  internal static IReadOnlyDictionary<IntegrityEra, Func<EraBase, Task>> Fixtures { get; } = new Dictionary<IntegrityEra, Func<EraBase, Task>> {
    [IntegrityEra.CommitSequencesBeforeMigration197] = b => EraFixtures.InvertStampsAsBeforeMigration197Async(b.H, b.Entries[0], b.Entries[3]),
    [IntegrityEra.ReceivedWithoutOriginStreamVersion] = b => EraFixtures.DeliverWithoutOriginStreamVersionAsync(b.H, [b.Undelivered]),
    [IntegrityEra.ReceivedWithoutOriginPosition] = b => EraFixtures.DeliverWithoutOriginPositionAsync(b.H, [b.Undelivered]),
    [IntegrityEra.LegacyCompositeChildIds] = async b => {
      var composite = TrackedGuid.New().Value;
      var stream = TrackedGuid.New().Value;
      var step = ConvergenceEmit.TypeOf<StepRecorded>();
      var copies = await b.H.EmitAsync([.. Enumerable.Range(0, 2).Select(k =>
        ConvergenceEmit.Of(stream, new StepRecorded(stream, k), Whizbang.Core.Messaging.CompositeChildIdentity.ForChild(composite, k, step)))]);
      _ = await EraFixtures.HoldChildrenUnderLegacyIdsAsync(b.H, TrackedGuid.New().Value, composite, copies,
        ConvergenceEmit.OlderBuildOf<StepRecorded>(1, 66));
    },
    [IntegrityEra.PurgedBeforePositionsKept] = async b => {
      // The consumer holds the stream's third entry without its position, as the era's consumers do, then the origin purges.
      _ = await b.H.DeliverAsync([b.Undelivered], withSequence: false, withStreamVersion: true);
      await EraFixtures.PurgeBeforePositionsWereKeptAsync(b.H, [b.Stream]);
    },
    [IntegrityEra.StreamsArchivedBeforeHistoryArrived] = b => EraFixtures.ArchiveOnConsumerAsync(b.H, b.Stream),
    [IntegrityEra.DeduplicationRowsPastRetention] = b => EraFixtures.AgeDeduplicationPastRetentionAsync(b.H, b.Delivered),
    [IntegrityEra.IntegrityExcludedDuplicates] = async b => {
      var phantom = TrackedGuid.New().Value;
      _ = await b.H.DeliverUnderAsync(b.Undelivered, phantom, withSequence: false);
      _ = await b.H.DeliverAsync([b.Undelivered], withStreamVersion: true);
      await EraFixtures.ExcludeAsDuplicateByRuleAsync(b.H, [phantom]);
    },
    [IntegrityEra.WrittenHereUnderAnotherOrigin] = async b => _ = await EraFixtures.RecordOwnEventUnderAnotherOriginAsync(b.H, b.Stream),
    [IntegrityEra.OriginLaneSplitByEarlierRepair] = b => EraFixtures.RecordOwnEventsAsReceivedAsync(b.H, [b.Entries[0]], b.H.ConsumerId),
    [IntegrityEra.SupersedingPlacesBeforeMigration461] = async b => _ = await EraFixtures.HoldASupersedingEventWithoutItsPlaceAsync(b.H, b.Stream),
    [IntegrityEra.EphemeralHistoryBeforeDeclaration] = async b => _ = await EraFixtures.StorePresenceBeforeItWasDeclaredEphemeralAsync(b.H, b.Stream),
    [IntegrityEra.SupersedingHistoryBeforeDeclaration] = async b => _ = await EraFixtures.StoreSupersedingHistoryBeforeItsDeclarationAsync(b.H, TrackedGuid.New().Value),
    [IntegrityEra.ReceivedWithoutOrigin] = b => EraFixtures.StripOriginsAsReceivedBeforeOriginsWereKeptAsync(b.H, [b.Entries[0]]),
    [IntegrityEra.MisattributedOrigin] = b => EraFixtures.MisattributeToAnotherOriginAsync(b.H, [b.Entries[0]], TrackedGuid.New().Value),
    [IntegrityEra.OriginHistoryOnlyInArchive] = b => EraFixtures.ArchiveOnOriginAsync(b.H, b.Stream),
    [IntegrityEra.ObjectArchivesBeforePositionsKept] = b => EraFixtures.ArchiveToObjectsBeforePositionsWereKeptAsync(b.H, b.Stream),
    [IntegrityEra.PurgedBeforeMarkersKept] = async b => {
      _ = await b.H.DeliverAsync([b.Undelivered], withStreamVersion: true);
      await EraFixtures.PurgeBeforeMarkersWereKeptAsync(b.H, [b.Stream]);
    },
    [IntegrityEra.ReceivedStreamsOutOfOriginOrder] = b => EraFixtures.DeliverAfterALaterEventAsync(b.H, [b.Undelivered]),
    [IntegrityEra.StreamsBeforeLifecycleRows] = b => EraFixtures.RemoveLifecycleRowsAsync(b.H, b.Stream),
    [IntegrityEra.DigestsBeforeIdLanes] = b => EraFixtures.RemoveIdLanesAsync(b.H, b.Stream),
    [IntegrityEra.ArchivedBeforeCutsCarriedDigest] = b => EraFixtures.ArchiveBeforeCutsCarriedTheirDigestAsync(b.H, b.Stream),
    [IntegrityEra.RestoredAfterRollOffUnderTheLegacyUncarry] = b => EraFixtures.RestoreAfterRollOffUnderTheLegacyUncarryAsync(b.H, b.Stream),
    [IntegrityEra.ReceivedUnpositionedArchivedThenRestoredUnderTheLegacyUncarry] =
      b => EraFixtures.ReceiveUnpositionedArchiveAndRestoreUnderTheLegacyUncarryAsync(b.H),
  };

  /// <summary>What the base pair's consumer consumes: every contract a fixture writes.</summary>
  private static readonly string[] _typesOf = [
    ConvergenceEmit.TypeOf<EntryAppended>(), ConvergenceEmit.TypeOf<StepRecorded>(), ConvergenceEmit.TypeOf<PresenceNoted>(),
    ConvergenceEmit.TypeOf<ItemSettingChanged>()];

  /// <summary>The eras with a fixture.</summary>
  public static IEnumerable<Func<string>> ErasWithAFixture() =>
    IntegrityEras.All.Where(d => d.Fixture is not null).Select(d => (Func<string>)(() => d.Era.ToString()));

  [Test]
  [MethodDataSource(nameof(ErasWithAFixture))]
  public async Task EachEraFixture_WritesTheShapeItsRecognizerCounts_OnAPairThatHeldNoneOfItAsync(string name) {
    var era = Enum.Parse<IntegrityEra>(name);
    var definition = IntegrityEras.All.Single(d => d.Era == era);
    await using var pair = await ConvergencePair.CreateAsync("era-" + era, ConnectionString, DbContextOptions,
      _typesOf, o => o.MaxAuditWindowSequences = 10,
      objectArchives: era == IntegrityEra.ObjectArchivesBeforePositionsKept,
      declaredEphemeral: era == IntegrityEra.EphemeralHistoryBeforeDeclaration ? [typeof(PresenceNoted)] : null);
    var b = await BaseAsync(pair);

    await Assert.That(await _recognizedAsync(definition, pair)).IsEqualTo(0L).Because($"precondition: the base pair holds no {era}");

    await Fixtures[era](b);

    await Assert.That(await _recognizedAsync(definition, pair)).IsGreaterThan(0L)
      .Because($"the fixture writes {era} as its recognizer finds it in data");
  }

  /// <summary>
  /// Every mechanism meets every era with a fixture (#3010): the base pair, the era's fixture, then the whole engine to its
  /// fixed point. It must converge, as every scenario must; an era the engine cannot settle is red until it can, and the
  /// report says why. The matrix links each mechanism of such an era here.
  /// </summary>
  [Test]
  [MethodDataSource(nameof(ErasWithAFixture))]
  public async Task EachEra_RunThroughTheWholeEngine_ConvergesAsync(string name) {
    var era = Enum.Parse<IntegrityEra>(name);
    await using var pair = await _eraPairAsync(era);
    var b = await BaseAsync(pair);
    await Fixtures[era](b);

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because($"{era} through the whole engine\n{result.Report}");
  }

  /// <summary>
  /// The same run once the fleet has upgraded (#2994): the base pair and the era's fixture are written under stream order
  /// rule 1, then an instance of this build is live on each side, so the cycle's gate latches rule 2 (origin stream version
  /// first) and the origin stream version walk and the re-sequence by the rule in force meet the era. It must converge, and
  /// both sides must have switched: a run the gate never opened would prove nothing about rule 2.
  /// </summary>
  [Test]
  [MethodDataSource(nameof(ErasWithAFixture))]
  public async Task EachEra_AfterTheFleetOrdersByOriginStreamVersion_RunThroughTheWholeEngine_ConvergesAsync(string name) {
    var era = Enum.Parse<IntegrityEra>(name);
    await using var pair = await _eraPairAsync(era);
    var b = await BaseAsync(pair);
    await Fixtures[era](b);
    await pair.UpgradeTheFleetAsync();

    var result = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(await pair.SidesOrderingByOriginStreamVersionAsync()).IsEquivalentTo(["origin", "consumer"])
      .Because("the cycle's stream order gate latches rule 2 on both sides once an instance of this build is live on each");
    await Assert.That(result.Verdict).IsEqualTo(ConvergenceVerdict.Converges)
      .Because($"{era} through the whole engine under stream order rule 2\n{result.Report}");
  }

  private Task<ConvergencePair> _eraPairAsync(IntegrityEra era) => EraPairAsync(era, ConnectionString, DbContextOptions);

  /// <summary>An era's pair before its base and fixture are written: as every era run provisions it.</summary>
  /// <remarks>
  /// Audit windows are 10 wide, one epoch. The era of superseding history before its declaration writes into sealed history,
  /// and a stored sealed fold is read only by a window that covers its epoch whole, which a window one epoch wide never does
  /// (it starts one past the seal): its pair's windows are three epochs wide, as a deployed window is many epochs wide (#3236).
  /// </remarks>
  internal static Task<ConvergencePair> EraPairAsync(
      IntegrityEra era, string connectionString, Microsoft.EntityFrameworkCore.DbContextOptions<WorkCoordinationDbContext> options) =>
    ConvergencePair.CreateAsync("era-" + era, connectionString, options,
      _typesOf, o => o.MaxAuditWindowSequences = era == IntegrityEra.SupersedingHistoryBeforeDeclaration ? 30 : 10,
      objectArchives: era == IntegrityEra.ObjectArchivesBeforePositionsKept,
      declaredEphemeral: era == IntegrityEra.EphemeralHistoryBeforeDeclaration ? [typeof(PresenceNoted)] : null);

  /// <summary>An era's pair with its base and its fixture written: what every era run starts from.</summary>
  internal static async Task<ConvergencePair> EraShapeAsync(
      IntegrityEra era, string connectionString, Microsoft.EntityFrameworkCore.DbContextOptions<WorkCoordinationDbContext> options) {
    var pair = await EraPairAsync(era, connectionString, options);
    await Fixtures[era](await BaseAsync(pair));
    return pair;
  }

  [Test]
  public async Task EveryColumnOfEveryHistoryTable_NamesTheEraItsAbsenceOpens_OrWhyItOpensNoneAsync() {
    await using var conn = new NpgsqlConnection(ConnectionString);
    await conn.OpenAsync();
    var problems = new List<string>();
    foreach (var (table, classified) in IntegrityEraDerivation.Tables) {
      var present = new List<string>();
      await using (var cmd = conn.CreateCommand()) {
        cmd.CommandText = "SELECT column_name FROM information_schema.columns WHERE table_schema = current_schema() AND table_name = @t";
        cmd.Parameters.AddWithValue("t", table);
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync()) {
          present.Add(reader.GetString(0));
        }
      }
      problems.AddRange(present.Except(classified.Keys).Select(c => $"{table}.{c} is not classified: name the era rows without it belong to, or why none"));
      problems.AddRange(classified.Keys.Except(present).Select(c => $"{table}.{c} is classified but does not exist"));
      problems.AddRange(classified.Where(c => c.Value.Era is null && string.IsNullOrWhiteSpace(c.Value.NotAnEraBecause))
        .Select(c => $"{table}.{c.Key} names neither an era nor a reason"));
    }
    await Assert.That(problems.Count).IsEqualTo(0).Because(string.Join("\n", problems));
  }

  private static async Task<long> _recognizedAsync(EraDefinition definition, ConvergencePair pair) {
    if (definition.RecognizedOn == EraSide.Pair) {
      var census = await ConvergenceCensus.TakeAsync(pair);
      return census.Blockers.Count(item => definition.CensusKinds.Contains(item.Kind));
    }
    var store = definition.RecognizedOn == EraSide.Origin ? pair.Harness.Origin : pair.Harness.Consumer;
    return await TwoServiceHarness.CountAsync(store, definition.RecognizeSql!);
  }
}
