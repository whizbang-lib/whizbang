// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.OperatingMode;
using static Whizbang.Core.OperatingMode.OperatingModes;

// Expected values are written inline, next to the assertion they belong to.
#pragma warning disable CA1861

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2901: Whizbang:EnvironmentFence:AutoRebindFrom rebinds a restored copy automatically when the environment it was
/// restored from and the environment it now runs in are both listed, and never when the copy sits on its source's
/// broker.
/// </summary>
[Category("OperatingMode")]
public class EnvironmentFenceAutoRebindTests {
  private static readonly Guid _sourceBinding = Guid.Parse("11111111-1111-4111-8111-111111111111");
  private static readonly Guid _otherBinding = Guid.Parse("22222222-2222-4222-8222-222222222222");

  /// <summary>A database bound at dev/main, now running as dev/slot1.</summary>
  private static FakeBindingStore _restoredFrom(string? recordedEnvironment) => new() {
    Binding = new EnvironmentBinding(_sourceBinding,
      new EnvironmentIdentity("pg-dev.example", "app_main", "bus.example", recordedEnvironment), DateTimeOffset.UnixEpoch, "first"),
    Host = "pg-dev.example",
    Database = "app_slot1",
  };

  private static TestOptionsMonitor _options(params string[] autoRebindFrom) {
    var options = TestOptionsMonitor.Of();
    foreach (var id in autoRebindFrom) {
      options.CurrentValue.Fence.AutoRebindFrom.Add(id);
    }
    return options;
  }

  [Test]
  public async Task RestoredFromAListedEnvironment_IntoAListedEnvironment_RebindsOnce_AuditedAsync() {
    var bindings = _restoredFrom("dev");
    var store = new FakeOperatingStateStore();
    var engine = Engines.Build(_options("sand", "dev", "qa"), store, Engines.Fence(bindings, null, "dev"));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(NORMAL);
    await Assert.That(state.Fence!.Verdict).IsEqualTo(EnvironmentFenceVerdict.Match);
    var rebind = bindings.Rebinds.Single();
    await Assert.That(rebind.Binding.BoundBy).IsEqualTo("configuration");
    await Assert.That(rebind.Binding.Identity.DatabaseName).IsEqualTo("app_slot1");
    await Assert.That(rebind.Reason).Contains("AutoRebindFrom").And.Contains("'dev'");
    await Assert.That(store.History).Contains("Fence:Isolated->Normal:configuration");
  }

  [Test]
  public async Task RestoredFromAnUnlistedEnvironment_StaysIsolatedAsync() {
    var bindings = _restoredFrom("prod");
    var engine = Engines.Build(_options("sand", "dev", "qa"), fence: Engines.Fence(bindings, null, "dev"));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(ISOLATED);
    await Assert.That(bindings.Rebinds).IsEmpty();
  }

  [Test]
  public async Task RestoredIntoAnUnlistedEnvironment_StaysIsolatedAsync() {
    var bindings = _restoredFrom("dev");
    var engine = Engines.Build(_options("sand", "dev", "qa"), fence: Engines.Fence(bindings, null, "stag"));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(ISOLATED);
    await Assert.That(bindings.Rebinds).IsEmpty();
  }

  [Test]
  public async Task RestoredCopyWithNoRecordedEnvironment_StaysIsolatedAsync() {
    var bindings = _restoredFrom(null);
    var engine = Engines.Build(_options("dev"), fence: Engines.Fence(bindings, null, "dev"));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(ISOLATED);
    await Assert.That(bindings.Rebinds).IsEmpty();
  }

  [Test]
  public async Task NoListConfigured_StaysIsolatedAsync() {
    var bindings = _restoredFrom("dev");
    var engine = Engines.Build(_options(), fence: Engines.Fence(bindings, null, "dev"));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(ISOLATED);
    await Assert.That(bindings.Rebinds).IsEmpty();
  }

  [Test]
  public async Task MatchingIsOrdinalAndTrimmed_ACaseDifferenceIsNotListedAsync() {
    var bindings = _restoredFrom("Dev");
    var engine = Engines.Build(_options(" dev "), fence: Engines.Fence(bindings, null, "dev"));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(ISOLATED);
    await Assert.That(bindings.Rebinds).IsEmpty();
  }

  [Test]
  public async Task CopyOnItsSourcesBroker_StaysIsolated_LeavesTheMarker_AndSaysWhyAsync() {
    var bindings = _restoredFrom("dev");
    var marker = new FakeBrokerMarker { Marker = _sourceBinding };
    var logger = new FakeLogger<OperatingStateEngine>();
    var engine = Engines.Build(_options("dev"), fence: Engines.Fence(bindings, marker, "dev"), logger: logger);

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(ISOLATED);
    await Assert.That(bindings.Rebinds).IsEmpty();
    await Assert.That(marker.Writes).IsEmpty();
    await Assert.That(marker.Marker).IsEqualTo(_sourceBinding);
    await Assert.That(logger.Collector.GetSnapshot().Any(r => r.Message.Contains("WHIZ712"))).IsTrue();
  }

  [Test]
  public async Task UnreadableMarker_StaysIsolated_AndSaysWhyAsync() {
    var bindings = _restoredFrom("dev");
    var marker = new FakeBrokerMarker { Unverifiable = true };
    var logger = new FakeLogger<OperatingStateEngine>();
    var engine = Engines.Build(_options("dev"), fence: Engines.Fence(bindings, marker, "dev"), logger: logger);

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(ISOLATED);
    await Assert.That(bindings.Rebinds).IsEmpty();
    await Assert.That(logger.Collector.GetSnapshot().Any(r => r.Message.Contains("WHIZ712"))).IsTrue();
  }

  [Test]
  public async Task CopyOnItsOwnUnmarkedBroker_RebindsAndClaimsItAsync() {
    var bindings = _restoredFrom("dev");
    var marker = new FakeBrokerMarker();
    var engine = Engines.Build(_options("dev"), fence: Engines.Fence(bindings, marker, "dev"));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(NORMAL);
    var rebound = bindings.Rebinds.Single().Binding.BindingId;
    await Assert.That(marker.Marker).IsEqualTo(rebound);
    await Assert.That(state.Fence!.BrokerFenced).IsTrue();
  }

  [Test]
  public async Task CopyOnABrokerMarkedByAnEarlierBindingOfItsOwn_RebindsAndReclaimsItAsync() {
    // The slot was bound before; its database was then replaced by a restore, so its broker names a binding that no
    // longer exists anywhere the copy can see.
    var bindings = _restoredFrom("dev");
    var marker = new FakeBrokerMarker { Marker = _otherBinding };
    var engine = Engines.Build(_options("dev"), fence: Engines.Fence(bindings, marker, "dev"));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(NORMAL);
    await Assert.That(marker.Marker).IsEqualTo(bindings.Rebinds.Single().Binding.BindingId);
  }

  [Test]
  public async Task ForeignBrokerInTheDatabasesOwnPlace_IsNotARestore_AndIsNotReboundAsync() {
    var bindings = new FakeBindingStore {
      Binding = new EnvironmentBinding(_sourceBinding,
        new EnvironmentIdentity("db.example", "app", "bus.example", "dev"), DateTimeOffset.UnixEpoch, "first"),
    };
    var marker = new FakeBrokerMarker { Marker = _otherBinding };
    var engine = Engines.Build(_options("dev"), fence: Engines.Fence(bindings, marker, "dev"));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Fence!.Verdict).IsEqualTo(EnvironmentFenceVerdict.ForeignBroker);
    await Assert.That(bindings.Rebinds).IsEmpty();
  }

  [Test]
  public async Task RefuseStart_WithAListedRestore_StartsRebound_InsteadOfRefusingAsync() {
    var bindings = _restoredFrom("dev");
    var options = _options("dev");
    options.CurrentValue.Fence.OnRestoreDetected = RestoreResponse.RefuseStart;
    var engine = Engines.Build(options, fence: Engines.Fence(bindings, null, "dev"));

    var state = await engine.EnsureResolvedAsync();

    await Assert.That(state.Mode).IsEqualTo(NORMAL);
    await Assert.That(bindings.Rebinds).Count().IsEqualTo(1);
  }

  [Test]
  public async Task WithRebindEnvironmentAlsoSet_RebindsOnlyOnceAsync() {
    var bindings = _restoredFrom("dev");
    var options = _options("dev");
    options.CurrentValue.Fence.RebindEnvironment = true;
    var engine = Engines.Build(options, fence: Engines.Fence(bindings, null, "dev"));

    _ = await engine.EnsureResolvedAsync();

    await Assert.That(bindings.Rebinds).Count().IsEqualTo(1);
  }

  [Test]
  public async Task AutoRebindFrom_BindsFromACommaSeparatedValue_OrAListAsync() {
    static OperatingModeOptions bind(Dictionary<string, string?> values) {
      var options = new OperatingModeOptions();
      new ConfigureOperatingModeOptions(new ConfigurationBuilder().AddInMemoryCollection(values).Build()).Configure(options);
      return options;
    }

    var commaSeparated = bind(new() { ["Whizbang:EnvironmentFence:AutoRebindFrom"] = " sand, dev,,qa " });
    var list = bind(new() {
      ["Whizbang:EnvironmentFence:AutoRebindFrom:0"] = "sand",
      ["Whizbang:EnvironmentFence:AutoRebindFrom:1"] = " dev ",
      ["Whizbang:EnvironmentFence:AutoRebindFrom:2"] = "",
    });
    var none = bind([]);

    await Assert.That(commaSeparated.Fence.AutoRebindFrom).IsEquivalentTo(["sand", "dev", "qa"]);
    await Assert.That(list.Fence.AutoRebindFrom).IsEquivalentTo(["sand", "dev"]);
    await Assert.That(none.Fence.AutoRebindFrom).IsEmpty();
  }
}
