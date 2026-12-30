// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Events.System;

namespace Whizbang.Core.Tests.Events.System;

/// <summary>
/// #3356: every event type this package declares and stores durably, each with the reason it is. An operational event nobody
/// rebuilds from is stored for good unless it is ephemeral, and one was, unnoticed, at six figures of rows per service. So a
/// new framework event fails here until its author either makes it ephemeral (<see cref="IEphemeralSystemEvent"/> for an
/// operational record in a stream of its own) or says here why it is kept.
/// </summary>
/// <docs>fundamentals/events/ephemeral-events#framework-system-events</docs>
[Category("Core")]
[Category("Ephemeral")]
public class DurableFrameworkEventsTests {
  private const string AUDIT = "an audit record: kept until its own retention or an operator removes it";
  private const string SECURITY = "a security record: who was allowed or refused what, kept as evidence";
  private const string OPERATING_MODE = "the record of who changed a service's operating mode, when and why; one stream per service, written on a change";
  private const string MIGRATION = "the record of what each start changed in the schema; written by a start, not by load";
  private const string APPLICATION_STREAM = "written into the application's own stream, which never holds ephemeral and durable events together (WHIZ133)";
  private const string WIRE = "a message between services: a batch or a request, not a record a service keeps for itself";
  private const string REPORT = "an integrity finding against another service, kept until an operator has acted on it; like the coverage gap report it is "
    + "in a stream of its own, so whether it should age out too is a decision still to be made";

  private const string STORAGE = "what happened to an object of the application's storage: a fact its handlers and perspectives fold, on a stream of that object's own";

  private static readonly Dictionary<string, string> _durable = new(StringComparer.Ordinal) {
    ["Whizbang.Core.Addressing.AddressedDeliveryHello"] = WIRE,
    ["Whizbang.Core.Addressing.AddressedDeliveryHere"] = WIRE,
    ["Whizbang.Core.Addressing.AddressedDeliveryKeepSet"] = WIRE,
    ["Whizbang.Core.Addressing.AddressedDeliveryRetired"] = WIRE,
    ["Whizbang.Core.Addressing.AddressedDeliveryRetirementApplied"] = WIRE,
    ["Whizbang.Core.Events.System.MigrationBatchCompleted"] = MIGRATION,
    ["Whizbang.Core.Events.System.MigrationBatchStarted"] = MIGRATION,
    ["Whizbang.Core.Events.System.MigrationItemCompleted"] = MIGRATION,
    ["Whizbang.Core.Events.System.MigrationItemFailed"] = MIGRATION,
    ["Whizbang.Core.Events.System.MigrationItemStarted"] = MIGRATION,
    ["Whizbang.Core.Events.System.MultiStreamCommandCompleted"] = "the outcome of a run the application asked for, one per run, which it may read later",
    ["Whizbang.Core.Events.System.StreamRewindCompleted"] = APPLICATION_STREAM,
    ["Whizbang.Core.Events.System.StreamRewindStarted"] = APPLICATION_STREAM,
    ["Whizbang.Core.Locks.LockForceReleased"] = AUDIT,
    ["Whizbang.Core.Messaging.IntegrityDivergenceDetected"] = REPORT,
    ["Whizbang.Core.Messaging.IntegrityGapDetected"] = REPORT,
    ["Whizbang.Core.OperatingMode.Fleet.EnvironmentRebound"] = OPERATING_MODE,
    ["Whizbang.Core.OperatingMode.Fleet.EnvironmentRestoreDetected"] = OPERATING_MODE,
    ["Whizbang.Core.OperatingMode.Fleet.OperatingModeChangeRejected"] = OPERATING_MODE,
    ["Whizbang.Core.OperatingMode.Fleet.OperatingModeChangeRequested"] = OPERATING_MODE,
    ["Whizbang.Core.OperatingMode.Fleet.OperatingModeChanged"] = OPERATING_MODE,
    ["Whizbang.Core.Perspectives.Compacted"] = "the origin a compacted stream now starts from: its state is rebuilt from it",
    ["Whizbang.Core.StorageChanges.StorageContainerCreated"] = STORAGE,
    ["Whizbang.Core.StorageChanges.StorageContainerDeleted"] = STORAGE,
    ["Whizbang.Core.StorageChanges.StorageObjectContentUpdated"] = STORAGE,
    ["Whizbang.Core.StorageChanges.StorageObjectCreated"] = STORAGE,
    ["Whizbang.Core.StorageChanges.StorageObjectDeleted"] = STORAGE,
    ["Whizbang.Core.StorageChanges.StorageObjectPropertiesChanged"] = STORAGE,
    ["Whizbang.Core.StorageChanges.StorageObjectRenamed"] = STORAGE,
    ["Whizbang.Core.StorageChanges.StorageObjectWritten"] = STORAGE,
    ["Whizbang.Core.SystemEvents.CommandAudited"] = AUDIT,
    ["Whizbang.Core.SystemEvents.EventAudited"] = AUDIT,
    ["Whizbang.Core.SystemEvents.PerspectiveIndexAdvised"] = "advice to the author of a perspective, at most one per finding, which a host routes",
    ["Whizbang.Core.SystemEvents.PerspectiveScanAdvised"] = "advice to the author of a perspective, at most one per finding, which a host routes",
    ["Whizbang.Core.SystemEvents.Security.AccessDenied"] = SECURITY,
    ["Whizbang.Core.SystemEvents.Security.AccessGranted"] = SECURITY,
    ["Whizbang.Core.SystemEvents.Security.PermissionChanged"] = SECURITY,
    ["Whizbang.Core.SystemEvents.Security.ScopeContextEstablished"] = SECURITY,
  };

  [Test]
  public async Task EveryEventTypeStoredDurably_IsListedWithItsReasonAsync() {
    var durable = new Whizbang.Core.Generated.GeneratedMessageTypeCatalog().GetAll()
      .Where(e => e is { Kind: "event", Ephemeral: null }).Select(e => e.ClrTypeName).ToHashSet(StringComparer.Ordinal);

    await Assert.That(durable.Count).IsGreaterThan(0).Because("the control: the catalog names durable events");
    await Assert.That(durable.Except(_durable.Keys).Order(StringComparer.Ordinal)).IsEmpty()
      .Because("a durable event is kept for good: make a new operational event an IEphemeralSystemEvent, or give the reason it is kept here");
    await Assert.That(_durable.Keys.Except(durable).Order(StringComparer.Ordinal)).IsEmpty()
      .Because("an entry whose type is gone, renamed or ephemeral now is out of date");
    await Assert.That(_durable.Values.Any(string.IsNullOrWhiteSpace)).IsFalse();
  }
}
