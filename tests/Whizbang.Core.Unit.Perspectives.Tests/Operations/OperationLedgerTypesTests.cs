// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Core;
using Whizbang.Core.Operations;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Operations;

/// <summary>
/// The operations ledger's public types (#2724): the stand-in a host with no data layer gets, how a rebuild's result is
/// kept as an outcome and a final state, how a rebuild's operation id is derived, and the retention setting.
/// </summary>
/// <docs>fundamentals/perspectives/rebuild#operations-ledger</docs>
public class OperationLedgerTypesTests {
  private static readonly Guid _request = Guid.Parse("019a2724-0000-7000-8000-000000000001");

  [Test]
  public async Task NullOperationLedger_IsNotConfigured_AndKnowsNoOperationAsync() {
    IOperationLedger ledger = NullOperationLedger.Instance;

    await Assert.That(ledger.IsConfigured).IsFalse();
    await Assert.That(await ledger.ReadOperationAsync(_request, CancellationToken.None)).IsNull();
    await Assert.That(await ledger.ReadLastStreamRebuildAsync("Test.Balance", _request, CancellationToken.None)).IsNull();
    await Assert.That(NullOperationLedger.Instance).IsAssignableTo<INullDefault>();
  }

  [Test]
  public async Task IOperationLedger_ARealLedger_IsConfiguredByDefaultAsync() {
    IOperationLedger ledger = new AnyLedger();

    await Assert.That(ledger.IsConfigured).IsTrue();
  }

  [Test]
  public async Task OperationOutcome_From_CarriesTheRebuildsCountsAsync() {
    var result = new RebuildResult("Test.Balance", 9, 40, TimeSpan.Zero, false, "two failed") {
      StreamsAlreadyCorrect = 3,
      StreamsRefused = 1,
      StreamsPurged = 2,
      StreamsWriteRefused = 4,
      StreamsSkipped = 5,
      StreamsFailed = 6,
    };

    var outcome = OperationOutcome.From(result);

    await Assert.That(outcome).IsEqualTo(new OperationOutcome(Rebuilt: 9, AlreadyCorrect: 3, Refused: 1, Purged: 2,
      WriteRefused: 4, Skipped: 5, Failed: 6));
    await Assert.That(() => OperationOutcome.From(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task OperationOutcome_StateOf_ReadsSuccessRefusalAndFailureAsync() {
    var succeeded = new RebuildResult("P", 1, 1, TimeSpan.Zero, true, null);
    var refused = new RebuildResult("P", 0, 0, TimeSpan.Zero, false, "refused") { StreamsRefused = 1 };
    var writeRefused = new RebuildResult("P", 0, 0, TimeSpan.Zero, false, "refused") { StreamsWriteRefused = 1 };
    var refusedAndFailed = new RebuildResult("P", 0, 0, TimeSpan.Zero, false, "both") { StreamsRefused = 1, StreamsFailed = 1 };
    var failed = new RebuildResult("P", 0, 0, TimeSpan.Zero, false, "no runner");

    await Assert.That(OperationOutcome.StateOf(succeeded)).IsEqualTo(OperationState.Succeeded);
    await Assert.That(OperationOutcome.StateOf(refused)).IsEqualTo(OperationState.Refused);
    await Assert.That(OperationOutcome.StateOf(writeRefused)).IsEqualTo(OperationState.Refused);
    await Assert.That(OperationOutcome.StateOf(refusedAndFailed)).IsEqualTo(OperationState.Failed)
      .Because("a stream that failed outweighs one that was refused: the failure is what an operator must look at");
    await Assert.That(OperationOutcome.StateOf(failed)).IsEqualTo(OperationState.Failed);
    await Assert.That(() => OperationOutcome.StateOf(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task OperationIds_ForRebuild_IsStablePerRequestAndPerspectiveAsync() {
    var first = OperationIds.ForRebuild(_request, "Test.Balance");

    await Assert.That(first).IsNotEqualTo(Guid.Empty);
    await Assert.That(OperationIds.ForRebuild(_request, "Test.Balance")).IsEqualTo(first)
      .Because("a redelivered request finds the operation it recorded the first time");
    await Assert.That(OperationIds.ForRebuild(_request, "Test.Inventory")).IsNotEqualTo(first);
    await Assert.That(OperationIds.ForRebuild(Guid.Parse("019a2724-0000-7000-8000-000000000002"), "Test.Balance")).IsNotEqualTo(first);
    await Assert.That(() => OperationIds.ForRebuild(_request, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task OperationLedgerOptions_Validate_RefusesANonPositiveRetentionAsync() {
    await Assert.That(new OperationLedgerOptions().FinishedRetention).IsEqualTo(TimeSpan.FromDays(7));
    new OperationLedgerOptions().Validate();

    var zero = new OperationLedgerOptions { FinishedRetention = TimeSpan.Zero };
    await Assert.That(zero.Validate).Throws<InvalidOperationException>()
      .WithMessageContaining("Whizbang:Operations:FinishedRetention");
  }

  [Test]
  public async Task TheRetention_IsBoundFromConfiguration_AndDefaultsToSevenDaysAsync() {
    static OperationLedgerOptions _bind(Dictionary<string, string?> values) {
      var services = new ServiceCollection();
      services.AddSingleton<IConfiguration>(new ConfigurationBuilder().AddInMemoryCollection(values).Build());
      services.TryAddWhizbangDefaults();
      using var sp = services.BuildServiceProvider();
      return sp.GetRequiredService<IOptions<OperationLedgerOptions>>().Value;
    }

    await Assert.That(_bind([]).FinishedRetention).IsEqualTo(TimeSpan.FromDays(7));
    await Assert.That(_bind(new() { ["Whizbang:Operations:FinishedRetention"] = "2.00:00:00" }).FinishedRetention)
      .IsEqualTo(TimeSpan.FromDays(2));
  }

  [Test]
  public async Task TheDefaults_RegisterTheStandIn_WhichADataLayerReplacesAsync() {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    await using var sp = services.BuildServiceProvider();

    await Assert.That(sp.GetRequiredService<IOperationLedger>()).IsSameReferenceAs(NullOperationLedger.Instance);
  }

  private sealed class AnyLedger : IOperationLedger {
    public Task<OperationRecord?> ReadOperationAsync(Guid operationId, CancellationToken cancellationToken) =>
      Task.FromResult<OperationRecord?>(null);

    public Task<StreamRebuildRecord?> ReadLastStreamRebuildAsync(string perspectiveName, Guid streamId, CancellationToken cancellationToken) =>
      Task.FromResult<StreamRebuildRecord?>(null);
  }
}
