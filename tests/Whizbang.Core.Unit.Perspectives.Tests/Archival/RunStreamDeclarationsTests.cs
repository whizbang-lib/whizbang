// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Archival;

/// <summary>
/// Run streams (#2765): a stream type whose streams are runs, open until a retained closed claim exists, registered by the
/// framework that owns the run (a saga run). Its own events must always land, so it appends to an archived stream with
/// <see cref="AppendToArchivedPolicy.AutoRestore"/> unless configuration says otherwise, and its open streams are never
/// picked by a whole-stream end-of-life trigger.
/// </summary>
/// <docs>fundamentals/events/archive-store#run-streams</docs>
/// <code-under-test>src/Whizbang.Core/Archival/RunStreamDeclarations.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Archival/ArchiveOptionsBinder.cs</code-under-test>
public class RunStreamDeclarationsTests {
  private static IConfiguration _config(params (string Key, string Value)[] values) =>
    new ConfigurationBuilder().AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value))).Build();

  [Test]
  public async Task Register_KeepsEveryDistinctPrefixOfAStreamType_OrderedByTypeThenPrefix_AndRefusesNullOrBlankAsync() {
    const string key = "Whizbang.Tests.RunRegisteredTwice";

    RunStreamDeclarations.Register(new RunStreamDeclaration(key, "run-closed:Second:"));
    RunStreamDeclarations.Register(new RunStreamDeclaration(key, "run-closed:First:"));
    RunStreamDeclarations.Register(new RunStreamDeclaration(key, "run-closed:Second:"));

    var all = RunStreamDeclarations.All();
    await Assert.That(all.Where(d => d.StreamType == key).Select(d => d.ClosedClaimKeyPrefix))
      .IsEquivalentTo(["run-closed:First:", "run-closed:Second:"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("several sagas can share one initiated event, so one run stream type, each with its own closed claim (#2772)");
    await Assert.That(all).IsEquivalentTo(
      all.OrderBy(d => d.StreamType, StringComparer.Ordinal).ThenBy(d => d.ClosedClaimKeyPrefix, StringComparer.Ordinal),
      TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the order is deterministic whatever order the assemblies load in");
    await Assert.That(() => RunStreamDeclarations.Register(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => RunStreamDeclarations.Register(new RunStreamDeclaration(" ", "run-closed:X:"))).Throws<ArgumentException>()
      .Because("a blank stream type names no stream the ledger records");
    await Assert.That(() => RunStreamDeclarations.Register(new RunStreamDeclaration("Whizbang.Tests.RunBlankPrefix", "")))
      .Throws<ArgumentException>().Because("a blank prefix would make every claim keyed by a stream id read as closed");
  }

  [Test]
  public async Task RegisterEvents_KeepsEachEventOnce_InADeterministicOrder_AndRefusesNullOrBlankAsync() {
    const string run = "Whizbang.Tests.EventsRun";
    var completed = new RunStreamEvent(run, run + "Completed");
    var started = new RunStreamEvent(run, run + "AStarted");
    var ending = new RunStreamEvent(run, run + "Completed", IsSuffix: true);

    RunStreamDeclarations.RegisterEvents(ending, completed, started);
    RunStreamDeclarations.RegisterEvents(completed);

    await Assert.That(RunStreamDeclarations.Events().Where(e => e.StreamType == run))
      .IsEquivalentTo([started, completed, ending], TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(() => RunStreamDeclarations.RegisterEvents((IReadOnlyList<RunStreamEvent>)null!)).Throws<ArgumentNullException>();
    await Assert.That(() => RunStreamDeclarations.RegisterEvents(new RunStreamEvent(run, run + "First"), null!)).Throws<ArgumentNullException>();
    await Assert.That(() => RunStreamDeclarations.RegisterEvents(new RunStreamEvent(null, " ", IsSuffix: true))).Throws<ArgumentException>()
      .Because("a blank ending would make every stream a run");
    await Assert.That(RunStreamDeclarations.Events().Any(e => e.EventType == run + "First")).IsFalse().Because("a refused call registers nothing");
  }

  [Test]
  public async Task ApplyRuns_ARunTypeSharedBySeveralRuns_CarriesEachPrefixOnce_OrderedByPrefixAsync() {
    var options = new StreamLifecycleOptions();
    options.Types["Shop.SagaInitiatedEvent"] = new StreamTypeLifecycleOptions { IdleTtl = TimeSpan.FromDays(30) };

    ArchiveOptionsBinder.ApplyRuns([
      new RunStreamDeclaration("Shop.SagaInitiatedEvent", "saga-closed:Refund:"),
      new RunStreamDeclaration("Shop.SagaInitiatedEvent", "saga-closed:Checkout:"),
    ], options);
    ArchiveOptionsBinder.ApplyRuns([new RunStreamDeclaration("Shop.SagaInitiatedEvent", "saga-closed:Refund:")], options);

    await Assert.That(options.Types["Shop.SagaInitiatedEvent"].ClosedClaimKeyPrefixes)
      .IsEquivalentTo(["saga-closed:Checkout:", "saga-closed:Refund:"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("a run of either saga is closed once that saga's closed claim exists for it (#2772)");
    await Assert.That(options.EndOfLifePolicies().Single().ClosedClaimKeyPrefixes)
      .IsEquivalentTo(["saga-closed:Checkout:", "saga-closed:Refund:"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("the candidate query is given every prefix of the type");
  }

  [Test]
  public async Task EndOfLifePolicies_AreEqualByValue_IncludingTheirClosedClaimPrefixesAsync() {
    var policy = new StreamEndOfLifePolicy("Shop.Run", TimeSpan.FromDays(1), null, null, null, StreamLifecycleAction.Archive) {
      ClosedClaimKeyPrefixes = ["saga-closed:A:", "saga-closed:B:"],
    };
    var same = policy with { ClosedClaimKeyPrefixes = ["saga-closed:A:", "saga-closed:B:"] };
    var otherPrefixes = policy with { ClosedClaimKeyPrefixes = ["saga-closed:A:"] };
    var otherTrigger = same with { IdleTtl = TimeSpan.FromDays(2) };

    await Assert.That(same).IsEqualTo(policy).Because("two policies with the same prefixes are the same policy");
    await Assert.That(same.GetHashCode()).IsEqualTo(policy.GetHashCode());
    await Assert.That(otherPrefixes).IsNotEqualTo(policy);
    await Assert.That(otherTrigger).IsNotEqualTo(policy).Because("the record's own members still count");
    StreamEndOfLifePolicy? none = null;
    var self = policy;
    await Assert.That(policy.Equals(none)).IsFalse();
    await Assert.That(policy.Equals(self)).IsTrue();
    await Assert.That(new StreamEndOfLifePolicy("Shop.Plain", null, null, 1, null, StreamLifecycleAction.Archive).ClosedClaimKeyPrefixes)
      .IsEmpty().Because("a stream type that is not a run has no closed claim to wait for");
  }

  [Test]
  public async Task ApplyRuns_DefaultsAppendToArchivedToAutoRestore_AndConfigurationStillWinsAsync() {
    var options = new StreamLifecycleOptions();
    var runs = new[] {
      new RunStreamDeclaration("Shop.CheckoutSaga+InitiatedEvent", "saga-closed:Checkout:"),
      new RunStreamDeclaration("Shop.RefundSaga+InitiatedEvent", "saga-closed:Refund:"),
    };

    ArchiveOptionsBinder.ApplyRuns(runs, options);
    ArchiveOptionsBinder.Bind(_config(("Whizbang:StreamLifecycle:Types:Shop.RefundSaga+InitiatedEvent:AppendToArchived", "Refuse")), options);

    await Assert.That(options.Types["Shop.CheckoutSaga+InitiatedEvent"].AppendToArchived).IsEqualTo(AppendToArchivedPolicy.AutoRestore)
      .Because("a run's own events must always land: an archived run stream restores itself, with nothing configured");
    await Assert.That(options.Types["Shop.CheckoutSaga+InitiatedEvent"].ClosedClaimKeyPrefixes).IsEquivalentTo(["saga-closed:Checkout:"]);
    await Assert.That(options.Types["Shop.RefundSaga+InitiatedEvent"].AppendToArchived).IsEqualTo(AppendToArchivedPolicy.Refuse)
      .Because("an explicit AppendToArchived in configuration wins over the run's default");
    await Assert.That(options.AppendToArchivedPolicies()).Contains(
      new StreamTypePolicy("Shop.CheckoutSaga+InitiatedEvent", AppendToArchivedPolicy.AutoRestore))
      .Because("the write paths read the stored policy, so the run's default is synced like a configured one");
  }

  [Test]
  public async Task ApplyRuns_KeepsTheTriggersTheTypeDeclares_AndItsPolicyCarriesTheClosedClaimPrefixAsync() {
    var options = new StreamLifecycleOptions();
    ArchiveOptionsBinder.Apply([new StreamEndOfLifeDeclaration("Shop.CheckoutSaga+InitiatedEvent", "30.00:00:00", null, 0, 0, StreamLifecycleAction.Archive)],
      options);

    ArchiveOptionsBinder.ApplyRuns([new RunStreamDeclaration("Shop.CheckoutSaga+InitiatedEvent", "saga-closed:Checkout:")], options);
    ArchiveOptionsBinder.Bind(_config(("Whizbang:StreamLifecycle:Types:Shop.Plain:IdleTtl", "1.00:00:00")), options);

    var policies = options.EndOfLifePolicies();
    var run = policies.Single(p => p.StreamType == "Shop.CheckoutSaga+InitiatedEvent");
    await Assert.That(run.IdleTtl).IsEqualTo(TimeSpan.FromDays(30)).Because("the run's declaration adds to the type's settings, it replaces none");
    await Assert.That(run.ClosedClaimKeyPrefixes).IsEquivalentTo(["saga-closed:Checkout:"])
      .Because("the candidate query picks a run stream for a whole-stream trigger only once its closed claim exists");
    await Assert.That(policies.Single(p => p.StreamType == "Shop.Plain").ClosedClaimKeyPrefixes).IsEmpty()
      .Because("a stream type that is not a run has no closed claim to wait for");
  }

  // ===== #3355: the events that end a run, or open it again =====

  [Test]
  public async Task RegisterEnding_KeepsEachEventOnce_Ordered_AndRefusesNullOrBlankAsync() {
    const string type = "Whizbang.Tests.RunWithEndings";

    RunStreamDeclarations.RegisterEnding(new RunEndingEvent(type, "Shop.Reset, Shop", Reopens: true));
    RunStreamDeclarations.RegisterEnding(new RunEndingEvent(type, "Shop.Completed, Shop"));
    RunStreamDeclarations.RegisterEnding(new RunEndingEvent(type, "Shop.Completed, Shop"));

    await Assert.That(RunStreamDeclarations.Endings().Where(e => e.StreamType == type)).IsEquivalentTo(
      [new RunEndingEvent(type, "Shop.Completed, Shop"), new RunEndingEvent(type, "Shop.Reset, Shop", Reopens: true)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(() => RunStreamDeclarations.RegisterEnding(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => RunStreamDeclarations.RegisterEnding(new RunEndingEvent(" ", "Shop.Completed, Shop"))).Throws<ArgumentException>();
    await Assert.That(() => RunStreamDeclarations.RegisterEnding(new RunEndingEvent(type, ""))).Throws<ArgumentException>();
  }

  [Test]
  public async Task ApplyRunEndings_GivesEachRunTypeItsEndings_AndItsPolicyCarriesThemAsync() {
    var options = new StreamLifecycleOptions();
    foreach (var type in new[] { "Shop.Run", "Shop.Plain" }) {
      options.Types[type] = new StreamTypeLifecycleOptions { IdleTtl = TimeSpan.FromDays(30) };
    }
    var ending = new RunEndingEvent("Shop.Run", "Shop.Completed, Shop");
    ArchiveOptionsBinder.ApplyRuns([new RunStreamDeclaration("Shop.Run", "saga-closed:Run:")], options);

    ArchiveOptionsBinder.ApplyRunEndings(
      [ending, new RunEndingEvent("Shop.Plain", "Shop.Completed, Shop"), new RunEndingEvent("Shop.Unlisted", "Shop.Completed, Shop")], options);

    var policies = options.EndOfLifePolicies();
    await Assert.That(policies.Single(p => p.StreamType == "Shop.Run").RunEndings).IsEquivalentTo([ending]);
    await Assert.That(policies.Single(p => p.StreamType == "Shop.Plain").RunEndings).IsEmpty()
      .Because("a type that is no run is ended by its triggers alone");
    await Assert.That(options.Types.ContainsKey("Shop.Unlisted")).IsFalse();
  }

  [Test]
  public async Task Policies_WithOtherRunEndings_AreNotEqualAsync() {
    var policy = new StreamEndOfLifePolicy("Shop.Run", TimeSpan.FromDays(1), null, null, null, StreamLifecycleAction.Archive) {
      RunEndings = [new RunEndingEvent("Shop.Run", "Shop.Completed, Shop")],
    };
    var same = policy with { RunEndings = [new RunEndingEvent("Shop.Run", "Shop.Completed, Shop")] };

    await Assert.That(same).IsEqualTo(policy);
    await Assert.That(same.GetHashCode()).IsEqualTo(policy.GetHashCode());
    await Assert.That(policy with { RunEndings = [] }).IsNotEqualTo(policy);
  }

  [Test]
  public async Task Registration_StartsFromTheRegisteredRuns_EvenWithNoConfigurationAsync() {
    const string type = "Whizbang.Tests.RegisteredRun+InitiatedEvent";
    RunStreamDeclarations.Register(new RunStreamDeclaration(type, "saga-closed:RegisteredRun:"));
    RunStreamDeclarations.RegisterEnding(new RunEndingEvent(type, "Whizbang.Tests.RegisteredRunCompleted, Whizbang.Tests"));
    var services = new ServiceCollection();
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value;

    await Assert.That(options.Types[type].AppendToArchived).IsEqualTo(AppendToArchivedPolicy.AutoRestore);
    await Assert.That(options.Types[type].ClosedClaimKeyPrefixes).IsEquivalentTo(["saga-closed:RegisteredRun:"]);
    await Assert.That(options.Types[type].RunEndings.Select(e => e.EventType)).IsEquivalentTo(["Whizbang.Tests.RegisteredRunCompleted, Whizbang.Tests"]);
  }
}
