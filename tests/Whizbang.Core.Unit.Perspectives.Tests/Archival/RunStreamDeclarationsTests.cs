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
  public async Task Register_KeepsTheFirstDeclarationOfAStreamType_OrderedByType_AndRefusesNullOrBlankAsync() {
    const string key = "Whizbang.Tests.RunRegisteredTwice";

    RunStreamDeclarations.Register(new RunStreamDeclaration(key, "run-closed:First:"));
    RunStreamDeclarations.Register(new RunStreamDeclaration(key, "run-closed:Second:"));

    var all = RunStreamDeclarations.All();
    await Assert.That(all.Single(d => d.StreamType == key).ClosedClaimKeyPrefix).IsEqualTo("run-closed:First:");
    await Assert.That(all.Select(d => d.StreamType)).IsEquivalentTo(all.Select(d => d.StreamType).Order(StringComparer.Ordinal),
      TUnit.Assertions.Enums.CollectionOrdering.Matching);
    await Assert.That(() => RunStreamDeclarations.Register(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => RunStreamDeclarations.Register(new RunStreamDeclaration(" ", "run-closed:X:"))).Throws<ArgumentException>()
      .Because("a blank stream type names no stream the ledger records");
    await Assert.That(() => RunStreamDeclarations.Register(new RunStreamDeclaration("Whizbang.Tests.RunBlankPrefix", "")))
      .Throws<ArgumentException>().Because("a blank prefix would make every claim keyed by a stream id read as closed");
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
    await Assert.That(options.Types["Shop.CheckoutSaga+InitiatedEvent"].ClosedClaimKeyPrefix).IsEqualTo("saga-closed:Checkout:");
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
    await Assert.That(run.ClosedClaimKeyPrefix).IsEqualTo("saga-closed:Checkout:")
      .Because("the candidate query picks a run stream for a whole-stream trigger only once its closed claim exists");
    await Assert.That(policies.Single(p => p.StreamType == "Shop.Plain").ClosedClaimKeyPrefix).IsNull()
      .Because("a stream type that is not a run has no closed claim to wait for");
  }

  [Test]
  public async Task Registration_StartsFromTheRegisteredRuns_EvenWithNoConfigurationAsync() {
    const string type = "Whizbang.Tests.RegisteredRun+InitiatedEvent";
    RunStreamDeclarations.Register(new RunStreamDeclaration(type, "saga-closed:RegisteredRun:"));
    var services = new ServiceCollection();
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();

    var options = provider.GetRequiredService<IOptions<StreamLifecycleOptions>>().Value;

    await Assert.That(options.Types[type].AppendToArchived).IsEqualTo(AppendToArchivedPolicy.AutoRestore);
    await Assert.That(options.Types[type].ClosedClaimKeyPrefix).IsEqualTo("saga-closed:RegisteredRun:");
  }
}
