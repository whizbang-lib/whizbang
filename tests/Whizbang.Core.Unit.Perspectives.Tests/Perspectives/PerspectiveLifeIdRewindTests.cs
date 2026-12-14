// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The life a rewind writes on a record (#3028): a rewind from a snapshot continues the stored record's life, or, when the
/// record is gone, starts one at the first event it applies; an overwrite-only rewind (#1869) keeps the stored record's
/// life, or starts one at the event it applies when it creates the record.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
public class PerspectiveLifeIdRewindTests {
  private const string OVERWRITE_RUNNER = "Whizbang.Core.Unit.Perspectives.Tests.Generated.OverwritePermissionsPerspectiveRunner";
  private const string FOLDED_RUNNER = "Whizbang.Core.Unit.Perspectives.Tests.Generated.FoldedPermissionsPerspectiveRunner";

  [Test]
  public async Task AnOverwriteOnlyRewind_OfAStoredRecord_KeepsItsLifeAsync() {
    var userId = TrackedGuid.New().Value;
    var life = Guid.CreateVersion7();
    var harness = new Harness(OVERWRITE_RUNNER);
    harness.Rows.Seed(userId, new PermissionSetModel { UserId = userId, Revision = 1 }, life);
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });

    await harness.RewindAsync(userId, nameof(OverwritePermissionsPerspective));

    await Assert.That(harness.Rows.LifeOf(userId)).IsEqualTo(life.ToString("D"));
  }

  [Test]
  public async Task AnOverwriteOnlyRewind_ThatCreatesTheRecord_StartsItsLifeAtTheEventItAppliesAsync() {
    var userId = TrackedGuid.New().Value;
    var harness = new Harness(OVERWRITE_RUNNER);
    await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 1, Permissions = "read" });
    var last = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 2, Permissions = "write" });

    await harness.RewindAsync(userId, nameof(OverwritePermissionsPerspective));

    await Assert.That(harness.Rows.LifeOf(userId)).IsEqualTo(last.ToString("D"));
  }

  // Both snapshot cases hold the first event and rewind for the second, so the store places the snapshot before the late
  // event in the replay's order (ReplayFloor) and the replay starts from it. A full replay would start the life at the
  // first event instead, which neither expects.
  [Test]
  public async Task ARewindFromASnapshot_ContinuesTheStoredRecordsLifeAsync() {
    var userId = TrackedGuid.New().Value;
    var life = Guid.CreateVersion7();
    var snapshots = new PermissionsSnapshot(userId);
    var harness = new Harness(FOLDED_RUNNER, snapshots);
    harness.Rows.Seed(userId, new PermissionSetModel { UserId = userId, Revision = 6 }, life);
    var first = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 5, Permissions = "read" });
    var late = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 6, Permissions = "write" });
    snapshots.HeldThrough(first, version: 1);

    await harness.RewindAsync(userId, nameof(FoldedPermissionsPerspective), late);

    await Assert.That(harness.Rows.LifeOf(userId)).IsEqualTo(life.ToString("D"))
      .Because("the replay continues the stored record from the snapshot, so it keeps that record's life");
  }

  [Test]
  public async Task ARewindFromASnapshot_OfARecordNoLongerStored_StartsItsLifeAtTheFirstEventItAppliesAsync() {
    var userId = TrackedGuid.New().Value;
    var snapshots = new PermissionsSnapshot(userId);
    var harness = new Harness(FOLDED_RUNNER, snapshots);
    var first = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 5, Permissions = "read" });
    var late = await harness.AppendAsync(userId, new PermissionsSet { UserId = userId, Revision = 6, Permissions = "write" });
    snapshots.HeldThrough(first, version: 1);

    await harness.RewindAsync(userId, nameof(FoldedPermissionsPerspective), late);

    await Assert.That(harness.Rows.LifeOf(userId)).IsEqualTo(late.ToString("D"))
      .Because("no record is stored to continue, so the life starts at the first event the replay applies after the snapshot");
  }

  // -------------------------------------------------------------------------------------------

  private sealed class Harness {
    public InMemoryEventStore Events { get; } = new();
    public MetadataRows Rows { get; } = new();
    public IPerspectiveRunner Runner { get; }

    public Harness(string runnerTypeName, IPerspectiveSnapshotStore? snapshots = null) {
      var services = new ServiceCollection();
      services.AddLogging();
      services.AddSingleton<OverwritePermissionsPerspective>();
      services.AddSingleton<FoldedPermissionsPerspective>();
      Runner = GeneratedRunners.Create(
        runnerTypeName, services.BuildServiceProvider(), Events, Rows, snapshots,
        snapshots is null ? null : Options.Create(new PerspectiveSnapshotOptions { Enabled = false }));
    }

    public async Task<Guid> AppendAsync(Guid userId, IEvent payload) {
      var envelope = GeneratedRunners.Envelope(payload);
      await Events.AppendAsync(userId, envelope);
      return envelope.MessageId.Value;
    }

    public Task<PerspectiveCursorCompletion> RewindAsync(Guid userId, string perspectiveName) =>
      Runner.RewindAndRunAsync(userId, perspectiveName, TrackedGuid.New().Value, CancellationToken.None);

    public Task<PerspectiveCursorCompletion> RewindAsync(Guid userId, string perspectiveName, Guid lateEventId) =>
      Runner.RewindAndRunAsync(userId, perspectiveName, lateEventId, CancellationToken.None);
  }

  /// <summary>Rows in memory with their version and metadata, as a store that tracks versions keeps them.</summary>
  private sealed class MetadataRows : IPerspectiveStore<PermissionSetModel> {
    private readonly Dictionary<Guid, (PermissionSetModel Model, PerspectiveMetadata? Metadata, uint Version)> _rows = [];

    public string? LifeOf(Guid streamId) => _rows[streamId].Metadata?.LifeId;

    public void Seed(Guid streamId, PermissionSetModel model, Guid life) =>
      _rows[streamId] = (model, new PerspectiveMetadata { EventId = Guid.CreateVersion7().ToString("D"), LifeId = life.ToString("D") }, 1);

    public Task<PerspectiveApplyRead> ReadForApplyAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult(_rows.TryGetValue(streamId, out var row)
        ? new PerspectiveApplyRead(PerspectiveRowVersion.Of(row.Version), row.Metadata)
        : new PerspectiveApplyRead(PerspectiveRowVersion.Absent, null));

    public Task<PerspectiveMetadata?> GetMetadataByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult(_rows.TryGetValue(streamId, out var row) ? row.Metadata : null);

    public Task<PermissionSetModel?> GetByStreamIdAsync(Guid streamId, CancellationToken cancellationToken = default) =>
      Task.FromResult(_rows.TryGetValue(streamId, out var row) ? row.Model : null);

    public Task UpsertAsync(Guid streamId, PermissionSetModel model, CancellationToken cancellationToken = default) =>
      _write(streamId, model, null);

    public Task UpsertAsync(
        Guid streamId, PermissionSetModel model, PerspectiveScope scope, bool forceUpdateScope,
        PerspectiveMetadata metadata, CancellationToken cancellationToken = default) =>
      _write(streamId, model, metadata);

    public Task UpsertAsync(
        Guid streamId, PermissionSetModel model, PerspectiveScope scope, bool forceUpdateScope,
        PerspectiveMetadata metadata, PerspectiveRowVersion expectedVersion, CancellationToken cancellationToken = default) =>
      _write(streamId, model, metadata);

    private Task _write(Guid streamId, PermissionSetModel model, PerspectiveMetadata? metadata) {
      var version = _rows.TryGetValue(streamId, out var row) ? row.Version + 1 : 1;
      _rows[streamId] = (model, metadata, version);
      return Task.CompletedTask;
    }

    public Task UpsertWithPhysicalFieldsAsync(Guid streamId, PermissionSetModel model, IDictionary<string, object?> physicalFieldValues,
        PerspectiveScope? scope = null, CancellationToken cancellationToken = default) =>
      UpsertAsync(streamId, model, cancellationToken);

    public Task<PermissionSetModel?> GetByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default)
        where TPartitionKey : notnull =>
      Task.FromResult<PermissionSetModel?>(null);

    public Task UpsertByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, PermissionSetModel model, CancellationToken cancellationToken = default)
        where TPartitionKey : notnull =>
      Task.CompletedTask;

    public Task FlushAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public Task PurgeAsync(Guid streamId, CancellationToken cancellationToken = default) {
      _rows.Remove(streamId);
      return Task.CompletedTask;
    }

    public Task PurgeByPartitionKeyAsync<TPartitionKey>(TPartitionKey partitionKey, CancellationToken cancellationToken = default)
        where TPartitionKey : notnull =>
      Task.CompletedTask;
  }

  /// <summary>One snapshot of the stream, holding its events through the one the test names.</summary>
  private sealed class PermissionsSnapshot(Guid userId) : IPerspectiveSnapshotStore {
    private Guid _snapshotEventId;
    private int _version;

    public void HeldThrough(Guid eventId, int version) {
      _snapshotEventId = eventId;
      _version = version;
    }

    private JsonDocument _data() {
      var info = (System.Text.Json.Serialization.Metadata.JsonTypeInfo<PermissionSetModel>)
        Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions().GetTypeInfo(typeof(PermissionSetModel));
      using var doc = JsonSerializer.SerializeToDocument(new PermissionSetModel { UserId = userId, Revision = 5 }, info);
      return SnapshotEnvelope.Wrap(doc.RootElement, Whizbang.Core.Serialization.SerializationVersion.CURRENT);
    }

    public Task CreateSnapshotAsync(Guid streamId, string perspectiveName, Guid snapshotEventId, JsonDocument snapshotData, CancellationToken ct = default) =>
      Task.CompletedTask;

    public Task<(Guid SnapshotEventId, JsonDocument SnapshotData)?> GetLatestSnapshotAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) =>
      Task.FromResult<(Guid, JsonDocument)?>((_snapshotEventId, _data()));

    public Task<(Guid SnapshotEventId, JsonDocument SnapshotData)?> GetLatestSnapshotBeforeAsync(Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) =>
      GetLatestSnapshotAsync(streamId, perspectiveName, ct);

    public Task<(Guid SnapshotEventId, int? SnapshotVersion, JsonDocument SnapshotData)?> GetLatestSnapshotBeforeEventInStreamOrderAsync(
        Guid streamId, string perspectiveName, Guid beforeEventId, CancellationToken ct = default) =>
      Task.FromResult<(Guid, int?, JsonDocument)?>((_snapshotEventId, _version, _data()));

    public Task<bool> HasAnySnapshotAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) =>
      Task.FromResult(true);

    public Task PruneOldSnapshotsAsync(Guid streamId, string perspectiveName, int keepCount, CancellationToken ct = default) =>
      Task.CompletedTask;

    public Task DeleteAllSnapshotsAsync(Guid streamId, string perspectiveName, CancellationToken ct = default) =>
      Task.CompletedTask;
  }
}
