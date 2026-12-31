// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text;
using Whizbang.Core.Commands.System;
using Whizbang.Core.Messaging;
using Whizbang.Core.OperatingMode.Fleet;
using Whizbang.Core.SystemEvents;
using Whizbang.Core.Temporal;
using Whizbang.Core.Validation;

namespace Whizbang.Core.Tests.Validation;

/// <summary>
/// The framework's own ids that are not UUIDv7 by design (#2528), each pinned by its exact value, so a change to one is
/// a decision someone makes, and each listed with the reason no path that reads id time order sees it. The guard that a
/// new minting site cannot appear without an entry is <c>FrameworkNonTimeOrderedIdsSourceGuardTests</c>.
/// </summary>
[Category("Validation")]
[Category("GuidOrdering")]
public class FrameworkNonTimeOrderedIdsTests {
  private static readonly Guid _source = Guid.Parse("01890a5d-ac96-774b-bcce-b302099a8057");

  private static NonTimeOrderedId _entry(string site) =>
    FrameworkNonTimeOrderedIds.All.Single(e => e.Site == site);

  [Test]
  public async Task IntegrityDeliveryId_IsAVersion8IdOfTypeAndPayload_NotAMessageIdAsync() {
    var id = IntegrityDeliveryId.For("integrity.test", Encoding.UTF8.GetBytes("{\"a\":1}"));

    await Assert.That(id).IsEqualTo(Guid.Parse("de8baec0-c503-8b28-af86-c5c05749e5b9"));
    await Assert.That(id.Version).IsEqualTo(8);
    var entry = _entry("src/Whizbang.Core/Messaging/IntegrityDeliveryId.cs:For");
    await Assert.That(entry.Version).IsEqualTo(8);
    await Assert.That(entry.Use).IsEqualTo(NonTimeOrderedIdUse.NotAMessageId);
  }

  [Test]
  public async Task AuditRecordId_IsTheVersion5IdOfTheAuditedEvent_APayloadFieldAsync() {
    var id = AuditLedger.RecordIdFor(_source);

    await Assert.That(id).IsEqualTo(Guid.Parse("bc5df503-1c88-5e49-9b89-6fb2cf0ab56e"));
    await Assert.That(id.Version).IsEqualTo(5);
    await Assert.That(_entry("src/Whizbang.Core/SystemEvents/AuditLedger.cs:RecordIdFor").Use).IsEqualTo(NonTimeOrderedIdUse.NotAMessageId);
  }

  [Test]
  public async Task ChunkRequestId_IsTheVersion5IdOfTheChunk_APayloadFieldAsync() {
    var id = RebuildPerspectiveCommand.ChunkRequestId(_source, 2);

    await Assert.That(id).IsEqualTo(Guid.Parse("0171772a-cf9d-5ff9-a38e-c5230bc33f92"));
    await Assert.That(id.Version).IsEqualTo(5);
    await Assert.That(_entry("src/Whizbang.Core/Commands/System/SystemCommands.cs:ChunkRequestId").Use)
      .IsEqualTo(NonTimeOrderedIdUse.NotAMessageId);
  }

  [Test]
  public async Task DeadlineScheduleId_IsARawHashOfSagaAndDeadline_AScheduleIdAsync() {
    var id = new SagaDeadlineScheduler(new UnusedScheduleManager()).DeadlineScheduleId(_source, "payment-timeout");

    await Assert.That(id).IsEqualTo(Guid.Parse("086cb41c-5837-7836-6a87-e346a9150db7"));
    await Assert.That(_entry("src/Whizbang.Core/Temporal/SagaDeadlineScheduler.cs:DeadlineScheduleId").Use)
      .IsEqualTo(NonTimeOrderedIdUse.NotAMessageId);
  }

  /// <summary>
  /// No entry is a message id: every non-v7 id the framework mints is something other than an event or message id, so
  /// the entry points need no exemption and refuse every non-v7 id they are handed.
  /// </summary>
  [Test]
  public async Task NoEntry_IsAnEventOrMessageIdAsync() {
    await Assert.That(FrameworkNonTimeOrderedIds.All.Select(e => e.Use).Distinct())
      .IsEquivalentTo([NonTimeOrderedIdUse.NotAMessageId, NonTimeOrderedIdUse.StreamId, NonTimeOrderedIdUse.HashKey]);
    await Assert.That(FrameworkNonTimeOrderedIds.All.All(e => e.Reason.Length > 20)).IsTrue()
      .Because("every entry says why its id is safe");
    await Assert.That(FrameworkNonTimeOrderedIds.All.Select(e => e.Site).Distinct().Count()).IsEqualTo(FrameworkNonTimeOrderedIds.All.Count);
  }

  /// <summary>
  /// The perspective row id both stores derive from a partition key is persisted row identity, not a throwaway hash: both
  /// entries say so in the same words, so a future algorithm change is planned as the versioned migration it is (#2797).
  /// </summary>
  [Test]
  public async Task PerspectiveRowIds_ArePersistedIdentity_DescribedOnceForBothStoresAsync() {
    var efCore = _entry("src/Whizbang.Data.EFCore.Postgres/EFCorePostgresPerspectiveStore.cs:_convertPartitionKeyToGuid");
    var dapper = _entry("src/Whizbang.Data.Dapper.Postgres/DapperPostgresPerspectiveStore.cs:_convertPartitionKeyToGuid");

    await Assert.That(efCore.Use).IsEqualTo(NonTimeOrderedIdUse.NotAMessageId)
      .Because("a HashKey is never stored as an identity, and this id is the row's identity");
    await Assert.That(dapper.Use).IsEqualTo(NonTimeOrderedIdUse.NotAMessageId);
    await Assert.That(efCore.Reason).IsEqualTo(dapper.Reason);
    await Assert.That(efCore.Reason).Contains("versioned migration");
  }

  [Test]
  public async Task OperatingModeEventStream_IsTheVersion5IdOfTheService_AStreamIdAsync() {
    var id = OperatingModeEventStreams.For("Orders");

    await Assert.That(id).IsEqualTo(Guid.Parse("211f0904-0b91-5958-9cf3-f900efd6c6cf"));
    await Assert.That(id.Version).IsEqualTo(5);
    await Assert.That(_entry("src/Whizbang.Core/OperatingMode/Fleet/OperatingModeEvents.cs:For").Use)
      .IsEqualTo(NonTimeOrderedIdUse.StreamId);
  }

  [Test]
  public async Task LockEventStreams_IsAV5OfTheKey_AndListedAsAStreamIdAsync() {
    var id = Whizbang.Core.Locks.LockEventStreams.For("family-activation", "tenant-1", "F1");

    await Assert.That(id).IsEqualTo(Guid.Parse("71f3ae8c-b5ed-55bc-85f1-2aa29ccc9a8c"));
    await Assert.That(id.Version).IsEqualTo(5);
    await Assert.That(Whizbang.Core.Locks.LockEventStreams.For("family-activation", "tenant-1", "F2")).IsNotEqualTo(id);
    await Assert.That(_entry("src/Whizbang.Core/Locks/LockEvents.cs:For").Use).IsEqualTo(NonTimeOrderedIdUse.StreamId);
  }

  [Test]
  public async Task StorageChangeStreams_IsAV5OfTheLocation_AndListedAsAStreamIdAsync() {
    var location = new Whizbang.Core.StorageChanges.StorageObjectLocation("azure-blob", "account1", "uploads", "a/b.txt");
    var id = Whizbang.Core.StorageChanges.StorageChangeStreams.For(location);

    await Assert.That(id).IsEqualTo(Guid.Parse("6814a8eb-d76b-5184-9e85-1d1ac2a70055"));
    await Assert.That(id.Version).IsEqualTo(5);
    await Assert.That(Whizbang.Core.StorageChanges.StorageChangeStreams.For(location with { })).IsEqualTo(id)
      .Because("every instance appends an object's changes to the same stream");
    await Assert.That(_entry("src/Whizbang.Core/StorageChanges/StorageObjectLocation.cs:For").Use).IsEqualTo(NonTimeOrderedIdUse.StreamId);
  }

  [Test]
  public async Task AddressedDeliveryStream_IsAV5OfTheServiceName_AndListedAsAStreamIdAsync() {
    var id = Whizbang.Core.Addressing.AddressedDeliveryControlTopic.StreamFor("Orders");

    await Assert.That(id.Version).IsEqualTo(5);
    await Assert.That(Whizbang.Core.Addressing.AddressedDeliveryControlTopic.StreamFor("orders")).IsEqualTo(id)
      .Because("every instance of a service names its handshake session the same way");
    await Assert.That(_entry("src/Whizbang.Core/Addressing/AddressedDeliveryHandshake.cs:StreamFor").Use)
      .IsEqualTo(NonTimeOrderedIdUse.StreamId);
  }

  private sealed class UnusedScheduleManager : IScheduleManager {
    public Task<ScheduleHandle> CreateAsync(ScheduleDefinition definition, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<bool> PauseAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<bool> ResumeAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<bool> CancelAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<IReadOnlyList<ScheduleSummary>> FindByEventTypeAsync(Guid pinnedId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<bool> CancelByKeyAsync(string key, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<Guid?> TriggerNowAsync(Guid scheduleId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<ScheduleUpdateResult?> UpdateAsync(
        Guid scheduleId, ScheduleUpdate update, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
  }
}
