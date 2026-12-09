// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Lifecycle;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// The local erasure cascade (#2980): it finds the streams through the locator, invalidates their snapshots first, and per
/// perspective with rows for them purges ephemeral streams' rows, rebuilds a model with a plaintext member under an erased
/// key, clears the hashes of a ciphertext model's hashed lookups, and leaves a model the erasure does not reach alone. A
/// rebuild that fails throws, so the erasure is cascaded again.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectErasureCascade.cs</code-under-test>
public class SubjectErasureCascadeTests {
  private const string SERVICE = "erasure-cascade-tests";
  private const string PLAIN_PERSPECTIVE = "Tests.PlainProfilePerspective";
  private const string SEALED_PERSPECTIVE = "Tests.SealedProfilePerspective";
  private const string FINANCE_PERSPECTIVE = "Tests.LedgerPerspective";
  private const string UNPROTECTED_PERSPECTIVE = "Tests.RegionPerspective";
  private const string OTHER_SERVICE_PERSPECTIVE = "Tests.ElsewherePerspective";
  private const string PLAIN_TABLE = "wh_per_erasure_plain_profile";
  private const string SEALED_TABLE = "wh_per_erasure_sealed_profile";
  private const string FINANCE_TABLE = "wh_per_erasure_ledger";
  private const string UNPROTECTED_TABLE = "wh_per_erasure_region";

  internal sealed record PlainProfile(Guid Id, string? Email);
  internal sealed record SealedProfile(Guid Id, string? Email);
  internal sealed record Ledger(Guid Id, int Balance);
  internal sealed record Region(Guid Id, string Name);

  private static readonly Guid _alice = Guid.CreateVersion7();
  private static readonly SubjectKeyRef _aliceContact = new(_alice, DataClass.PersonalData, "Contact");
  private static readonly Guid _streamA = Guid.CreateVersion7();
  private static readonly Guid _streamB = Guid.CreateVersion7();
  private static readonly Guid _ephemeral = Guid.CreateVersion7();

  static SubjectErasureCascadeTests() {
    ProtectedTypes.RegisterDocument(typeof(PlainProfile), static p => [((PlainProfile)p).Id], ["Id"],
      [new ProtectedMember("Email", DataClass.PersonalData, "Contact", 0) { Storage = ProtectedStorage.Plaintext }]);
    ProtectedTypes.RegisterDocument(typeof(SealedProfile), static p => [((SealedProfile)p).Id], ["Id"],
      [new ProtectedMember("Email", DataClass.PersonalData, "Contact", 0) { Indexed = true }]);
    ProtectedTypes.RegisterDocument(typeof(Ledger), static p => [((Ledger)p).Id], ["Id"],
      [new ProtectedMember("Balance", DataClass.Financial, null, 0) { Storage = ProtectedStorage.Plaintext, Indexed = true }]);
    PerspectiveDocumentModels.Register(PLAIN_TABLE, typeof(PlainProfile));
    PerspectiveDocumentModels.Register(SEALED_TABLE, typeof(SealedProfile));
    PerspectiveDocumentModels.Register(FINANCE_TABLE, typeof(Ledger));
    PerspectiveDocumentModels.Register(UNPROTECTED_TABLE, typeof(Region));
    PerspectiveRegistryPayloads.Register(SERVICE, $$"""
      [{"ClrTypeName":"PlainProfile","TableName":"{{PLAIN_TABLE}}","PerspectiveName":"{{PLAIN_PERSPECTIVE}}"},
       {"ClrTypeName":"SealedProfile","TableName":"{{SEALED_TABLE}}","PerspectiveName":"{{SEALED_PERSPECTIVE}}"},
       {"ClrTypeName":"SealedProfile","TableName":"{{SEALED_TABLE}}","PerspectiveName":"{{SEALED_PERSPECTIVE}}"},
       {"ClrTypeName":"Ledger","TableName":"{{FINANCE_TABLE}}","PerspectiveName":"{{FINANCE_PERSPECTIVE}}"},
       {"ClrTypeName":"Region","TableName":"{{UNPROTECTED_TABLE}}","PerspectiveName":"{{UNPROTECTED_PERSPECTIVE}}"},
       {"ClrTypeName":"Region","TableName":"wh_per_erasure_unmapped","PerspectiveName":"Tests.UnmappedPerspective"},
       {"ClrTypeName":"Region","TableName":"{{UNPROTECTED_TABLE}}","PerspectiveName":"{{OTHER_SERVICE_PERSPECTIVE}}"}]
      """);
  }

  private static SubjectErasure _erasure(params SubjectKeyRef[] removed) =>
    new(7, SubjectKeySelector.ForSubject(_alice), removed, DateTimeOffset.UnixEpoch);

  private sealed record Rig(SubjectErasureCascade Cascade, Rows Rows, Rebuilder Rebuilder);

  private static Rig _rig(Dictionary<string, Guid[]>? rowsByTable = null, RebuildResult? rebuild = null, Guid[]? stateBased = null,
      bool withRegistry = true) {
    var rows = new Rows(rowsByTable ?? new() {
      [PLAIN_TABLE] = [_streamA, _ephemeral],
      [SEALED_TABLE] = [_streamA, _streamB],
      [FINANCE_TABLE] = [_streamA],
      [UNPROTECTED_TABLE] = [_streamA],
    });
    var rebuilder = new Rebuilder(rebuild);
    var services = new ServiceCollection();
    if (withRegistry) {
      services.AddSingleton<IPerspectiveRunnerRegistry>(new Registry(
        PLAIN_PERSPECTIVE, SEALED_PERSPECTIVE, FINANCE_PERSPECTIVE, UNPROTECTED_PERSPECTIVE, "Tests.UnmappedPerspective"));
    }
    services.AddSingleton<IPerspectiveRebuilder>(rebuilder);
    services.AddSingleton<IWorkCoordinator>(new StateBasedCoordinator(stateBased ?? [_ephemeral]));
    var provider = services.BuildServiceProvider();
    var locator = new FakeStreamLocator(new() { [_alice] = [_streamA, _streamB, _ephemeral] });
    var cascade = new SubjectErasureCascade(locator, rows, provider.GetRequiredService<IServiceScopeFactory>(),
      ProtectedStorage.Ciphertext, null);
    return new Rig(cascade, rows, rebuilder);
  }

  [Test]
  public async Task AnErasure_InvalidatesSnapshotsFirst_ThenPurgesRebuildsAndClearsPerPerspectiveAsync() {
    var rig = _rig();

    var outcome = await rig.Cascade.CascadeAsync(_erasure(_aliceContact));

    await Assert.That(rig.Rows.Calls[0]).IsEqualTo($"snapshots:{string.Join(',', new[] { _streamA, _streamB, _ephemeral }.Order())}");
    await Assert.That(rig.Rows.Calls).Contains($"purge:{PLAIN_TABLE}:{_ephemeral}");
    await Assert.That(rig.Rebuilder.Rebuilt).IsEquivalentTo([(PLAIN_PERSPECTIVE, $"{_streamA}", RebuildTrigger.Erasure)]);
    await Assert.That(rig.Rows.Calls).Contains($"hashes:{SEALED_TABLE}:{_aliceContact}:{_streamA},{_streamB}");
    await Assert.That(rig.Rows.Calls.Count(c => c.StartsWith("hashes:", StringComparison.Ordinal))).IsEqualTo(1)
      .Because("a perspective named twice in the registry is visited once, and the ledger's key was not erased");
    await Assert.That(outcome).IsEqualTo(new SubjectErasureOutcome(3, 1, 1, 2, 3));
  }

  [Test]
  public async Task AnErasureOfAnotherSlice_LeavesTheProfilesAlone_AndRebuildsWhatItReachesAsync() {
    var rig = _rig(stateBased: []);

    var outcome = await rig.Cascade.CascadeAsync(_erasure(new SubjectKeyRef(_alice, DataClass.Financial)));

    await Assert.That(rig.Rebuilder.Rebuilt).IsEquivalentTo([(FINANCE_PERSPECTIVE, $"{_streamA}", RebuildTrigger.Erasure)])
      .Because("the plaintext member is rebuilt, which also rewrites its hash");
    await Assert.That(rig.Rows.Calls.Any(c => c.StartsWith("purge:", StringComparison.Ordinal) || c.StartsWith("hashes:", StringComparison.Ordinal)))
      .IsFalse();
    await Assert.That(outcome).IsEqualTo(new SubjectErasureOutcome(3, 1, 0, 0, 3));
  }

  [Test]
  public async Task AnErasureWhoseSubjectsNameNoStream_DoesNothingAsync() {
    var rig = _rig();

    var outcome = await rig.Cascade.CascadeAsync(new SubjectErasure(
      8, SubjectKeySelector.ForSubject(Guid.Empty), [new SubjectKeyRef(Guid.CreateVersion7(), DataClass.Health)], DateTimeOffset.UnixEpoch));

    await Assert.That(outcome).IsEqualTo(SubjectErasureOutcome.None);
    await Assert.That(rig.Rows.Calls).IsEmpty();
  }

  [Test]
  public async Task AStreamOnlyEphemeral_IsPurged_AndNotRebuiltAsync() {
    var rig = _rig(rowsByTable: new() { [PLAIN_TABLE] = [_ephemeral] });

    var outcome = await rig.Cascade.CascadeAsync(_erasure(_aliceContact));

    await Assert.That(rig.Rebuilder.Rebuilt).IsEmpty();
    await Assert.That(outcome.RowsPurged).IsEqualTo(1);
  }

  [Test]
  public async Task AFailedRebuild_Throws_SoTheErasureIsCascadedAgainAsync() {
    var rig = _rig(rebuild: new RebuildResult(PLAIN_PERSPECTIVE, 0, 0, TimeSpan.Zero, false, "a stream failed"));

    var thrown = await Assert.That(async () => await rig.Cascade.CascadeAsync(_erasure(_aliceContact)))
      .Throws<SubjectErasureCascadeException>();

    await Assert.That(thrown!.Message).Contains(PLAIN_PERSPECTIVE).And.Contains("a stream failed");
  }

  [Test]
  public async Task WithNoRegistry_EveryRegisteredPerspectiveIsVisited_OncePerTableAsync() {
    var targets = SubjectErasureCascade.Targets(null);
    var scoped = SubjectErasureCascade.Targets(new Registry(PLAIN_PERSPECTIVE));

    await Assert.That(targets.Count(t => t.PerspectiveName == SEALED_PERSPECTIVE)).IsEqualTo(1);
    await Assert.That(targets.Any(t => t.PerspectiveName == OTHER_SERVICE_PERSPECTIVE)).IsTrue();
    await Assert.That(targets.Any(t => t.PerspectiveName == "Tests.UnmappedPerspective")).IsFalse()
      .Because("a table no model is registered for is not a document this process stores");
    await Assert.That(scoped.Select(t => t.PerspectiveName)).IsEquivalentTo([PLAIN_PERSPECTIVE]);
    await Assert.That(scoped[0].Model).IsEqualTo(typeof(PlainProfile));
    await Assert.That(scoped[0].Table).IsEqualTo(PLAIN_TABLE);
  }

  [Test]
  public async Task Arguments_AreCheckedAsync() {
    var rows = new Rows([]);
    var locator = new FakeStreamLocator([]);
    var scopes = new ServiceCollection().BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

    await Assert.That(() => new SubjectErasureCascade(null!, rows, scopes, ProtectedStorage.Ciphertext, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new SubjectErasureCascade(locator, null!, scopes, ProtectedStorage.Ciphertext, null)).Throws<ArgumentNullException>();
    await Assert.That(() => new SubjectErasureCascade(locator, rows, null!, ProtectedStorage.Ciphertext, null)).Throws<ArgumentNullException>();
    var cascade = new SubjectErasureCascade(locator, rows, scopes, ProtectedStorage.Ciphertext, null);
    await Assert.That(async () => await cascade.CascadeAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(new SubjectErasureCascadeException().Message).IsNotEmpty();
    await Assert.That(new SubjectErasureCascadeException("why", new InvalidOperationException()).InnerException).IsTypeOf<InvalidOperationException>();
  }

  /// <summary>The service's rows: which streams each table has, and every call in order.</summary>
  private sealed class Rows(Dictionary<string, Guid[]> rowsByTable) : ISubjectErasureRows {
    public List<string> Calls { get; } = [];

    public ValueTask<IReadOnlyList<Guid>> RowsAmongAsync(string table, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<IReadOnlyList<Guid>>([.. (rowsByTable.GetValueOrDefault(table) ?? []).Where(streams.Contains)]);

    public ValueTask<int> PurgeRowsAsync(string table, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default) {
      Calls.Add($"purge:{table}:{string.Join(',', streams)}");
      return ValueTask.FromResult(streams.Count);
    }

    public ValueTask<int> ClearIndexHashesAsync(string table, IReadOnlyCollection<SubjectKeyRef> keys, IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default) {
      Calls.Add($"hashes:{table}:{string.Join(',', keys)}:{string.Join(',', streams)}");
      return ValueTask.FromResult(streams.Count);
    }

    public ValueTask<int> InvalidateSnapshotsAsync(IReadOnlyCollection<Guid> streams, CancellationToken cancellationToken = default) {
      Calls.Add($"snapshots:{string.Join(',', streams)}");
      return ValueTask.FromResult(streams.Count);
    }
  }

  /// <summary>Records each rebuild of named streams and answers with the given result, or success.</summary>
  private sealed class Rebuilder(RebuildResult? result) : IPerspectiveRebuilder {
    public List<(string Perspective, string Streams, RebuildTrigger Trigger)> Rebuilt { get; } = [];

    public Task<RebuildResult> RebuildStreamsAsync(string perspectiveName, IEnumerable<Guid> streamIds, RebuildOrigin origin, CancellationToken ct = default) {
      Rebuilt.Add((perspectiveName, string.Join(',', streamIds), origin.Trigger));
      return Task.FromResult(result ?? new RebuildResult(perspectiveName, 1, 1, TimeSpan.Zero, true, null));
    }

    public Task<RebuildResult> RebuildStreamsAsync(string perspectiveName, IEnumerable<Guid> streamIds, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<RebuildResult> RebuildBlueGreenAsync(string perspectiveName, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<RebuildResult> RebuildInPlaceAsync(string perspectiveName, CancellationToken ct = default) => throw new NotSupportedException();
    public Task<RebuildStatus?> GetRebuildStatusAsync(string perspectiveName, CancellationToken ct = default) => throw new NotSupportedException();
  }

  private sealed class Registry(params string[] perspectives) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() =>
      [.. perspectives.Select(p => new PerspectiveRegistrationInfo(p, "global::" + p, "global::Model", []))];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors { get; } = new HashSet<LifecycleStage>();
    public IReadOnlyList<Type> GetEventTypes() => [];
  }

  /// <summary>A coordinator that reports the given streams as state-based (ephemeral).</summary>
  private sealed class StateBasedCoordinator(Guid[] stateBased) : Whizbang.Core.Tests.Workers.NoOpWorkCoordinator, IWorkCoordinator {
    public Task<IReadOnlyCollection<Guid>> GetStateBasedStreamIdsAsync(IReadOnlyList<Guid> streamIds, CancellationToken cancellationToken = default) =>
      Task.FromResult<IReadOnlyCollection<Guid>>([.. streamIds.Where(stateBased.Contains)]);
  }
}
