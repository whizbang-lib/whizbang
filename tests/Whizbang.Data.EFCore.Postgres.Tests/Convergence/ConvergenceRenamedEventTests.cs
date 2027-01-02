// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Observability;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// The whole engine over a consumed event that was renamed after a history of it was stored. The consumer's earlier
/// release took the new name for a new type: it compared nothing under the former one, so its seal moved past an event it
/// never received. This release audits the event under every name it had, which finds what is missing above the seal, and
/// asks once more for the history under the former name, which finds what is missing below it.
/// </summary>
/// <docs>resilience/integrity-convergence-harness</docs>
/// <code-under-test>src/Whizbang.Core/Messaging/ConsumedMessageTypes.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Workers/SubscriptionExpansionWorker.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/IntegrityDomainOwnership.cs</code-under-test>
[Category("Integration")]
[Category("Shard15")]
[NotInParallel("IntegrityManifestGates")]   // the manifest receptors' per-process gates are shared state
public class ConvergenceRenamedEventTests : EFCoreTestBase {
  private const long WIDTH = 10;
  private const int HEAD_BEFORE = 25;
  private const int HEAD_AFTER = 45;
  private const string MOVED = "Legacy.Entries.EntryNoted, Legacy.Entries";
  private static readonly string _current = ConvergenceEmit.TypeOf<EntryRenamed>();
  private static readonly string _renamedInPlace = _current.Replace(nameof(EntryRenamed), "EntryNoted", StringComparison.Ordinal);

  public static IEnumerable<string> FormerNames() => [_renamedInPlace, MOVED];

  [Test]
  [MethodDataSource(nameof(FormerNames))]
  public async Task EventsMissingUnderAFormerName_AboveAndBelowTheSeal_AreRepaired_AndThePairConvergesAsync(string former) {
    JsonContextRegistry.RegisterTypeName(former, typeof(EntryRenamed), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
    var catalog = new ReleasedCatalog(former);
    await using var pair = await ConvergencePair.CreateAsync(
      former == MOVED ? "renamed-to-another-namespace" : "renamed-in-place", ConnectionString, DbContextOptions, [_current],
      o => o.MaxAuditWindowSequences = (int)WIDTH, consumerKeepsOnlyConsumed: true, catalog: catalog);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var stream = TrackedGuid.New().Value;
    TwoServiceEmit entry(int n) => ConvergenceEmit.Of(stream, new EntryRenamed { EntryId = stream, Sequence = n })
      with { Type = n % 2 == 0 ? former : _current };

    // The earlier release: one event under the former name is lost, and the seal moves past it.
    var before = new List<Guid>();
    await EraFixtures.FillToAsync(h, HEAD_BEFORE, entry, before);
    var below = before[4];
    _ = await h.DeliverInBatchesAsync([.. before.Where(id => id != below)], withStreamVersion: true);
    await TwoServiceHarness.ExecuteAsync(h.Consumer,
      """
      INSERT INTO wh_consumed_types (event_type, first_seen_at, backfill_status, backfill_requested_at)
      VALUES (@former, NOW() - INTERVAL '60 days', 0, NULL), (@current, NOW() - INTERVAL '30 days', 2, NOW() - INTERVAL '30 days')
      """, ("former", TypeNameFormatter.GetFullName(former)), ("current", TypeNameFormatter.GetFullName(_current)));
    var earlier = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(await h.SealAsync()).IsGreaterThan(WIDTH)
      .Because($"premise: the earlier release seals past the event it never received\n{earlier.Report}");
    await Assert.That(await h.ConsumerHoldsAsync(below)).IsFalse().Because("premise: and never asks for it");

    // This release, with another lost above the seal.
    var after = new List<Guid>();
    await EraFixtures.FillToAsync(h, HEAD_AFTER, entry, after);
    var above = after[10];
    _ = await h.DeliverInBatchesAsync([.. after.Where(id => id != above)], withStreamVersion: true);
    catalog.Released = true;
    await pair.RestartAsync("origin");
    await pair.RestartAsync("consumer");
    await h.RunConsumerSubscriptionBackfillsAsync();
    var settled = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(await h.ConsumerHoldsAsync(below)).IsTrue().Because($"the former name's history was asked for once more\n{settled.Report}");
    await Assert.That(await h.ConsumerHoldsAsync(above)).IsTrue().Because($"the audit asks under both names\n{settled.Report}");
    await Assert.That(settled.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(settled.Report);
    foreach (var store in new[] { h.Origin, h.Consumer }) {
      await Assert.That(await TwoServiceHarness.CountAsync(store,
        "SELECT count(*) FROM wh_event_store WHERE event_id = ANY(@ids) AND event_type = @former", ("ids", new[] { below, above }), ("former", former)))
        .IsEqualTo(2L).Because($"the {store.Name} keeps a repaired event under the name it was sent with");
    }
  }

  /// <summary>
  /// #3375: the origin renamed the event and was deployed first. The consumer knows the new name only from the message that
  /// taught it, and repairs what it is missing under it while it is still behind. Deployed with the rename, it stays settled.
  /// </summary>
  [Test]
  public async Task EventsMissingUnderANameOnlyTheOriginHas_AreRepairedWhileTheConsumerIsBehind_AndItStaysConvergedOnceDeployedAsync() {
    var renamed = _current.Replace(nameof(EntryRenamed), $"EntryFiled{TrackedGuid.New().Value:N}", StringComparison.Ordinal);
    await using var pair = await ConvergencePair.CreateAsync("renamed-by-the-origin", ConnectionString, DbContextOptions, [_current],
      o => o.MaxAuditWindowSequences = (int)WIDTH, consumerKeepsOnlyConsumed: true, catalog: new ReleasedCatalog("") { Released = false });
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    var stream = TrackedGuid.New().Value;
    TwoServiceEmit entry(int n) => ConvergenceEmit.Of(stream, new EntryRenamed { EntryId = stream, Sequence = n })
      with { Type = n > 15 ? renamed : _current };

    _learnFromAnArrival(renamed, stream);
    var events = new List<Guid>();
    await EraFixtures.FillToAsync(h, HEAD_AFTER, entry, events);
    var missing = events[25];
    _ = await h.DeliverInBatchesAsync([.. events.Where(id => id != missing)], withStreamVersion: true);
    const string HELD_AS_RENAMED = "SELECT count(*) FROM wh_event_store WHERE event_id = @id AND event_type = @type";

    var behind = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(await TwoServiceHarness.CountAsync(h.Consumer, HELD_AS_RENAMED, ("id", missing), ("type", renamed))).IsEqualTo(1L)
      .Because($"the audit asks under a learned name as under any other, and keeps the name it was sent with\n{behind.Report}");
    await Assert.That(behind.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(behind.Report);

    // The deploy that brings the rename: the name is the build's own now.
    JsonContextRegistry.RegisterTypeName(renamed, typeof(EntryRenamed), JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
    await pair.RestartAsync("consumer");
    var deployed = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(deployed.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(deployed.Report);
  }

  /// <summary>
  /// #3375: the first events under the new name are lost before any of them taught the consumer the name. It compares nothing
  /// under a name it doesn't know, so its seal moves past them. Once it knows the name it asks for what was sent under it: when it
  /// learns the name, or else at the deploy that brings it.
  /// </summary>
  [Test]
  [Arguments(false)]
  [Arguments(true)]
  public async Task EventsLostBeforeTheirNewNameWasKnown_AreAskedForOnceItIsKnownAsync(bool asksWhileBehind) {
    var type = asksWhileBehind ? typeof(EntryFiledWhileBehind) : typeof(EntryFiled);
    var renamed = TypeNameFormatter.Format(type);
    var consumed = new List<string> { _current };
    var catalog = new DeployedCatalog(type);
    await using var pair = await ConvergencePair.CreateAsync("lost-before-the-new-name-was-known", ConnectionString, DbContextOptions, consumed,
      o => o.MaxAuditWindowSequences = (int)WIDTH, consumerKeepsOnlyConsumed: true, catalog: catalog);
    var h = pair.Harness;
    await EraFixtures.UseEpochWidthAsync(h, WIDTH);
    await h.RunConsumerSubscriptionBackfillsAsync();
    var stream = TrackedGuid.New().Value;
    TwoServiceEmit entry(int n) => ConvergenceEmit.Of(stream, new EntryRenamed { EntryId = stream, Sequence = n })
      with { Type = n > 15 ? renamed : _current };

    // Everything sent under the new name so far is lost.
    var before = new List<Guid>();
    await EraFixtures.FillToAsync(h, HEAD_BEFORE, entry, before);
    _ = await h.DeliverInBatchesAsync([.. before.Take(15)], withStreamVersion: true);
    var lost = before[17];
    var unaware = await ConvergenceRunner.RunAsync(pair);
    await Assert.That(await h.SealAsync()).IsGreaterThan(18L).Because($"premise: the seal passes what the consumer doesn't know of\n{unaware.Report}");
    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsFalse().Because("premise: and nothing asks for it");

    // One that arrives teaches it the name.
    _learnFromAnArrival(renamed, stream);
    var after = new List<Guid>();
    await EraFixtures.FillToAsync(h, HEAD_AFTER, entry, after);
    _ = await h.DeliverInBatchesAsync(after, withStreamVersion: true);
    if (asksWhileBehind) {
      // The pass the learned name sets off in a running service.
      await h.RunConsumerSubscriptionBackfillsAsync();
      await Assert.That(await h.ConsumerHoldsAsync(lost)).IsTrue().Because("the service doesn't wait for its next start");
    }

    // The deploy that brings the rename.
    JsonContextRegistry.RegisterTypeName(renamed, type, JsonContextRegistry.CreateCombinedOptions().TypeInfoResolver!);
    consumed[0] = renamed;
    catalog.Deployed = true;
    await pair.RestartAsync("consumer");
    await h.RunConsumerSubscriptionBackfillsAsync();
    var settled = await ConvergenceRunner.RunAsync(pair);

    await Assert.That(await h.ConsumerHoldsAsync(lost)).IsTrue().Because(settled.Report);
    await Assert.That(settled.Verdict).IsEqualTo(ConvergenceVerdict.Converges).Because(settled.Report);
  }

  // A bundle with one event under a name the consumer has never seen, which says by its key which message it is.
  private static void _learnFromAnArrival(string name, Guid stream) {
    var bundle = new RedeliveryComposite {
      StreamId = stream,
      InnerPayloads = [JsonElement.Parse("{}")],
      InnerTypeNames = [name],
      InnerEventIds = [TrackedGuid.New().Value],
      InnerContracts = [new MessageContractStamp { Key = TypeNameFormatter.GetFullName(_current), Version = 1 }],
    };
    var source = new MessageEnvelope<JsonElement> {
      MessageId = MessageId.New(),
      Payload = JsonElement.Parse("{}"),
      Hops = [],
      DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Outbox, Source = MessageSource.Inbox },
    };
    using var services = new ServiceCollection().AddSingleton<IEnvelopeSerializer>(new EnvelopeSerializer()).BuildServiceProvider();
    _ = CompositeInboxFanout.TryExpand(bundle, source, services);
  }

  /// <summary>The event as the consumer's build has it: by its first name, and once deployed, by the origin's with the first as a former one.</summary>
  private sealed class DeployedCatalog(Type renamed) : IMessageTypeCatalog {
    public bool Deployed { get; set; }

    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => Deployed
      ? [new(renamed, TypeNameFormatter.FormatClrTypeName(renamed), "event", null) { FormerNames = [_current] }]
      : [new(typeof(EntryRenamed), TypeNameFormatter.FormatClrTypeName(typeof(EntryRenamed)), "event", null)];
  }

  /// <summary>The catalog of both services: it knows the former name once this release is running.</summary>
  private sealed class ReleasedCatalog(string former) : IMessageTypeCatalog {
    public bool Released { get; set; }

    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() =>
      [new(typeof(EntryRenamed), TypeNameFormatter.FormatClrTypeName(typeof(EntryRenamed)), "event", null) { FormerNames = Released ? [former] : [] }];
  }
}
