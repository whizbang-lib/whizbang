// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The options a collective apply runs with (#3028 addendum A.3 to A.5): resolved once, field by field, most specific
/// first (per apply, the handler, the consumer's defaults), recorded as canonical JSON with a fingerprint of the semantic
/// fields, and packed into the coverage bits SQL filters on.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/CollectiveDefaults.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/CollectiveCoverage.cs</code-under-test>
public class CollectiveOptionsResolutionTests {
  private static readonly string[] _statusCode = ["Status", "Code"];
  private static readonly string[] _statusName = ["Status", "Name"];

  private static CollectiveApplyEntry _entry(
      SoftDeletedRowTreatment softDeleted = SoftDeletedRowTreatment.Inherit,
      AbsentRowTreatment archived = AbsentRowTreatment.Inherit,
      AbsentRowTreatment evicted = AbsentRowTreatment.Inherit,
      int batchSize = 0, int statementTimeoutSeconds = 0) {
    var entry = new CollectiveApplyEntry(
      ModelType: typeof(object),
      EventType: typeof(object),
      HandlerType: typeof(object),
      MethodName: "Apply",
      ScopeHandling: default,
      SpecKind: default,
      Invoker: static (_, _, _) => new object(),
      BatchSizeOverride: batchSize,
      StatementTimeoutSecondsOverride: statementTimeoutSeconds);
    return entry with {
      SoftDeletedRowsOverride = softDeleted,
      ArchivedRowsOverride = archived,
      EvictedRowsOverride = evicted,
    };
  }

  [Test]
  public async Task Resolve_TakesEachFieldFromTheMostSpecificLayerThatSetsItAsync() {
    var defaults = new CollectiveDefaults { EvictedRows = AbsentRowTreatment.Skip, BatchSize = 100, StatementTimeoutSeconds = 9 };
    var entry = _entry(softDeleted: SoftDeletedRowTreatment.Defer, archived: AbsentRowTreatment.Skip, batchSize: 50);
    var perApply = new CollectiveApplyOptions { SoftDeletedRows = SoftDeletedRowTreatment.Skip, StatementTimeoutSeconds = 3 };

    var resolved = defaults.Resolve(entry, perApply);

    await Assert.That(resolved).IsEqualTo(new ResolvedCollectiveOptions(
      ResolvedCollectiveOptions.CURRENT_VERSION, SoftDeletedRowTreatment.Skip, AbsentRowTreatment.Skip, AbsentRowTreatment.Skip,
      BatchSize: 50, StatementTimeoutSeconds: 3))
      .Because("soft-deleted and timeout from the apply, archived and batch size from the handler, evicted from the defaults");
  }

  [Test]
  public async Task Resolve_WithNothingOverridden_IsTheDefaultsAsync() {
    var resolved = CollectiveDefaults.BuiltIn().Resolve(_entry(), perApply: null);

    await Assert.That(resolved).IsEqualTo(new ResolvedCollectiveOptions(
      ResolvedCollectiveOptions.CURRENT_VERSION, SoftDeletedRowTreatment.Apply, AbsentRowTreatment.Defer, AbsentRowTreatment.Defer,
      BatchSize: 1000, StatementTimeoutSeconds: null));
  }

  [Test]
  public async Task Resolve_APerApplyBatchSizeBelowOne_InheritsAsync() {
    var resolved = CollectiveDefaults.BuiltIn().Resolve(_entry(), new CollectiveApplyOptions { BatchSize = 0 });

    await Assert.That(resolved.BatchSize).IsEqualTo(1000);
  }

  [Test]
  public async Task Resolve_WithANullEntry_ThrowsAsync() {
    await Assert.That(() => CollectiveDefaults.BuiltIn().Resolve(null!, null)).Throws<ArgumentNullException>();
  }

  [Test]
  [Arguments(0)]
  [Arguments(1)]
  [Arguments(2)]
  [Arguments(3)]
  public async Task Validate_APassBoundBelowOne_IsRefused_NamingItAsync(int which) {
    var (defaults, name) = which switch {
      0 => (new CollectiveDefaults { RecaptureBatchSize = 0 }, nameof(CollectiveDefaults.RecaptureBatchSize)),
      1 => (new CollectiveDefaults { MaxBatchesPerCycle = 0 }, nameof(CollectiveDefaults.MaxBatchesPerCycle)),
      2 => (new CollectiveDefaults { DriftReportCountCap = 0 }, nameof(CollectiveDefaults.DriftReportCountCap)),
      _ => (new CollectiveDefaults { ReplayCollectiveReadBatchSize = 0 }, nameof(CollectiveDefaults.ReplayCollectiveReadBatchSize)),
    };

    var refused = await Assert.That(defaults.Validate).Throws<InvalidOperationException>()
      .Because("a recapture, settling or drift bound of zero would stall its pass or count nothing");
    await Assert.That(refused!.Message).Contains(name);
  }

  [Test]
  public async Task TheRecaptureAndDriftBounds_HaveTheirDefaultsAsync() {
    var defaults = new CollectiveDefaults();

    await Assert.That((defaults.RecaptureBatchSize, defaults.MaxBatchesPerCycle, defaults.FingerprintCheckCapacity, defaults.DriftReportCountCap))
      .IsEqualTo((1000, 50, 65536, 10000));
  }

  [Test]
  public async Task Validate_CompleteDefaults_PassAsync() {
    await Assert.That(() => CollectiveDefaults.BuiltIn().Validate()).ThrowsNothing();
  }

  [Test]
  [Arguments(0)]
  [Arguments(1)]
  [Arguments(2)]
  [Arguments(3)]
  [Arguments(4)]
  [Arguments(5)]
  public async Task Validate_DefaultsThatInheritOrBatchNothing_AreRefusedAsync(int which) {
    var defaults = which switch {
      0 => new CollectiveDefaults { SoftDeletedRows = SoftDeletedRowTreatment.Inherit },
      1 => new CollectiveDefaults { ArchivedRows = AbsentRowTreatment.Inherit },
      2 => new CollectiveDefaults { EvictedRows = AbsentRowTreatment.Inherit },
      3 => new CollectiveDefaults { BatchSize = 0 },
      // #3028 D4: the stamp prune's batch and its batches per cycle are bounds; a bound of nothing prunes nothing, ever.
      4 => new CollectiveDefaults { StampPruneBatchSize = 0 },
      _ => new CollectiveDefaults { StampPruneMaxBatchesPerCycle = 0 },
    };

    await Assert.That(defaults.Validate).Throws<InvalidOperationException>()
      .Because("the consumer's defaults are the last layer before the built-in ones and must be complete");
  }

  [Test]
  public async Task TheStampPrune_IsBoundedByDefault_AThousandStampsABatch_FiftyBatchesACycleAsync() {
    await Assert.That((CollectiveDefaults.BuiltIn().StampPruneBatchSize, CollectiveDefaults.BuiltIn().StampPruneMaxBatchesPerCycle))
      .IsEqualTo((1000, 50)).Because("#3028 bounds row 8: about 50,000 stamps a cycle, under a second at the measured rate");
  }

  [Test]
  public async Task Coverage_PacksTheTreatmentsTwoBitsEachAsync() {
    var resolved = new ResolvedCollectiveOptions(1, SoftDeletedRowTreatment.Defer, AbsentRowTreatment.Skip, AbsentRowTreatment.Defer, 1, null);

    await Assert.That(resolved.Coverage).IsEqualTo((short)(2 | (3 << 2) | (2 << 4)));
  }

  [Test]
  public async Task ToJson_IsCanonical_KeysInAFixedOrderAsync() {
    var resolved = new ResolvedCollectiveOptions(1, SoftDeletedRowTreatment.Apply, AbsentRowTreatment.Defer, AbsentRowTreatment.Skip, 250, 7);

    await Assert.That(resolved.ToJson()).IsEqualTo(
      """{"v":1,"SoftDeletedRows":"Apply","ArchivedRows":"Defer","EvictedRows":"Skip","BatchSize":250,"StatementTimeoutSeconds":7}""");
    await Assert.That((resolved with { StatementTimeoutSeconds = null }).ToJson()).EndsWith("\"StatementTimeoutSeconds\":null}");
  }

  [Test]
  public async Task Fingerprint_CoversTheTreatments_NotTheExecutionKnobsAsync() {
    var resolved = new ResolvedCollectiveOptions(1, SoftDeletedRowTreatment.Apply, AbsentRowTreatment.Defer, AbsentRowTreatment.Defer, 1000, null);

    await Assert.That(resolved.Fingerprint().Length).IsEqualTo(32);
    await Assert.That(resolved.Fingerprint()).IsEquivalentTo((resolved with { BatchSize = 5, StatementTimeoutSeconds = 2 }).Fingerprint())
      .Because("batch size and timeout never change a result");
    await Assert.That(resolved.Fingerprint()).IsNotEquivalentTo((resolved with { ArchivedRows = AbsentRowTreatment.Skip }).Fingerprint());
    await Assert.That(resolved.Fingerprint()).IsNotEquivalentTo((resolved with { Version = 2 }).Fingerprint());
  }

  [Test]
  public async Task CollectiveFingerprint_IsTheSameWhateverTheParameterOrder_AndChangesWithAValueAsync() {
    KeyValuePair<string, object?>[] parameters = [new("b", 2), new("a", "x"), new("c", null)];
    KeyValuePair<string, object?>[] reordered = [new("c", null), new("a", "x"), new("b", 2)];
    KeyValuePair<string, object?>[] changed = [new("a", "y"), new("b", 2), new("c", null)];

    var fingerprint = CollectiveFingerprint.Of("data->>'Status' = @a", parameters);

    await Assert.That(fingerprint.Length).IsEqualTo(32);
    await Assert.That(fingerprint).IsEquivalentTo(CollectiveFingerprint.Of("data->>'Status' = @a", reordered));
    await Assert.That(fingerprint).IsNotEquivalentTo(CollectiveFingerprint.Of("data->>'Status' = @a", changed));
    await Assert.That(fingerprint).IsNotEquivalentTo(CollectiveFingerprint.Of("data->>'Status' <> @a", parameters));
  }

  // Every bound value counts by its own invariant text: an array element by element (a setter's text[] path), a database
  // null as a null, and any other value by its text.
  [Test]
  public async Task CollectiveFingerprint_CountsArraysByElement_DatabaseNullsAsNull_AndOtherValuesByTheirTextAsync() {
    KeyValuePair<string, object?>[] path = [new("p", _statusCode)];
    KeyValuePair<string, object?>[] otherPath = [new("p", _statusName)];
    KeyValuePair<string, object?>[] databaseNull = [new("p", DBNull.Value)];
    KeyValuePair<string, object?>[] plainNull = [new("p", null)];
    KeyValuePair<string, object?>[] someObject = [new("p", new Uri("https://example.test/a"))];
    KeyValuePair<string, object?>[] otherObject = [new("p", new Uri("https://example.test/b"))];

    await Assert.That(CollectiveFingerprint.Of("s", path)).IsNotEquivalentTo(CollectiveFingerprint.Of("s", otherPath));
    await Assert.That(CollectiveFingerprint.Of("s", databaseNull)).IsEquivalentTo(CollectiveFingerprint.Of("s", plainNull));
    await Assert.That(CollectiveFingerprint.Of("s", someObject)).IsNotEquivalentTo(CollectiveFingerprint.Of("s", otherObject));
  }

  [Test]
  public async Task CollectiveFingerprint_CountsAValueWithNoText_AsEmptyTextAsync() {
    KeyValuePair<string, object?>[] noText = [new("p", new Texted(null))];
    KeyValuePair<string, object?>[] emptyText = [new("p", new Texted(""))];
    KeyValuePair<string, object?>[] someText = [new("p", new Texted("a"))];

    await Assert.That(CollectiveFingerprint.Of("s", noText)).IsEquivalentTo(CollectiveFingerprint.Of("s", emptyText));
    await Assert.That(CollectiveFingerprint.Of("s", noText)).IsNotEquivalentTo(CollectiveFingerprint.Of("s", someText));
  }

  [Test]
  public async Task CollectiveFingerprint_WithNoSqlOrNoParameters_ThrowsAsync() {
    await Assert.That(() => CollectiveFingerprint.Of(null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => CollectiveFingerprint.Of("s", null!)).Throws<ArgumentNullException>();
  }

  // A bound value of a type that is neither formattable nor a sequence, with the text the test gives it.
  private sealed class Texted(string? text) {
    public override string? ToString() => text;
  }
}
