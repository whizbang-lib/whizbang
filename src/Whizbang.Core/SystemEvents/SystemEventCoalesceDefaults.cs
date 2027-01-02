// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;
using Whizbang.Core.Minting;
using Whizbang.Core.Tags;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.SystemEvents;

/// <summary>
/// Translates the audit-ship knobs on <see cref="SystemEventOptions"/> into the built-in
/// <c>Coalesce(SystemTags.AUDIT)</c> binding: with audit enabled and
/// <see cref="SystemEventOptions.AuditShipSlideSeconds"/> &gt; 0, the sys-audit group ships via
/// the generic coalesce machinery, folded into <see cref="AuditEventsComposite"/>. Registered
/// with add-if-absent semantics ("registered FIRST"), so a host
/// <c>options.Tags.Coalesce(SystemTags.AUDIT, ...)</c> binding replaces it entirely regardless
/// of registration order. Slide = 0 registers nothing — no group, no floor, today's immediate
/// per-event shipping.
/// </summary>
/// <docs>fundamentals/security/audit-logging#audit-shipping</docs>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/SystemEvents/AuditCoalesceRebaseTests.cs:Apply_AuditEnabled_RegistersTheBuiltInBindingFromTheKnobsAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/SystemEvents/AuditCoalesceRebaseTests.cs:Apply_SlideZero_RegistersNothingAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/SystemEvents/AuditCoalesceRebaseTests.cs:Apply_HostBindingForSysAudit_AlwaysWinsAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/SystemEvents/AuditCoalesceRebaseTests.cs:Apply_BuiltInBinding_FoldsWithTheLeastUrgentMemberAsync</tests>
/// <tests>tests/Whizbang.Core.Unit.Dispatcher.Tests/SystemEvents/AuditCoalesceRebaseTests.cs:AuditComposite_WithOneBelowBandMember_StaysInTheIdleBandAsync</tests>
public static class SystemEventCoalesceDefaults {
  /// <summary>
  /// Applies the built-in audit coalesce binding to <paramref name="tagOptions"/> when
  /// <paramref name="systemEventOptions"/> has audit enabled with a non-zero slide. Idempotent
  /// and add-if-absent: a host binding for the same tag always survives.
  /// </summary>
  /// <param name="tagOptions">The tag options to receive the built-in binding.</param>
  /// <param name="systemEventOptions">The system event options carrying the audit-ship knobs; null = nothing to apply.</param>
  public static void Apply(TagOptions tagOptions, SystemEventOptions? systemEventOptions) {
    ArgumentNullException.ThrowIfNull(tagOptions);
    if (systemEventOptions is not { AuditEnabled: true } || systemEventOptions.AuditShipSlideSeconds <= 0) {
      return;
    }

    tagOptions.UseCoalesceBindingDefault(SystemTags.AUDIT, new CoalescePolicyOptions {
      SlideSeconds = systemEventOptions.AuditShipSlideSeconds,
      MaxDelaySeconds = systemEventOptions.AuditShipMaxDelaySeconds,
      MaxBatchCount = systemEventOptions.AuditShipMaxBatchCount,
      Atomicity = FanoutAtomicity.Independent,
      // Stated, not inherited. The general default takes the MOST urgent member's number so a bundle
      // is never scheduled behind something a caller waits on; nobody waits on an audit record, so
      // under that default one below-band member would carry the whole batch out of the idle band.
      PriorityFold = CompositePriorityFold.LeastUrgent,
      // The audit group folds into its proven carrier (identity preservation + raw carry,
      // fan-out locked by CompositeInboxFanoutTests) instead of the generic composite.
      CompositeFactory = BuildAuditComposite
    });
  }

  /// <summary>
  /// The audit group's composite factory: <see cref="AuditEventsComposite"/> raw-carrying each
  /// folded single's stored payload, wire type name, and ORIGINAL message id.
  /// </summary>
  /// <param name="batch">The fold batch.</param>
  /// <returns>The built audit composite.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/StreamResolutionParityTests.cs:StoredStream_IsTheStreamTheProducerStoredItOnAsync</tests>
  public static CompositeEventBase BuildAuditComposite(CoalesceFoldBatch batch) {
    ArgumentNullException.ThrowIfNull(batch);
    // The ledger (#1485): records of one tenant share one stream, and a fold never mixes tenants, so a bundle of
    // them inherits it. A bundle whose singles do not share a stream (a host override, an older record) gets a
    // stream of its own, as before.
    var streams = batch.Singles.Select(m => m.StreamId ?? Guid.Empty).Distinct().ToList();
    return new AuditEventsComposite {
      StreamId = streams is [var shared] && shared != Guid.Empty ? shared : TrackedGuid.New(),
      Atomicity = batch.Atomicity,
      InnerPayloads = [.. batch.Singles.Select(m => m.Envelope.Payload)],
      InnerTypeNames = [.. batch.Singles.Select(m => m.MessageType)],
      InnerEventIds = [.. batch.Singles.Select(m => m.MessageId)],
      // #596: each record's OWN stream rides the wire, so the receiver's expansion restores per-record
      // identity instead of collapsing every child onto one stream. A record's own stream is its id, not the
      // ledger it travels on: the receiver keys each stored row by the stream its child lands on, so
      // restoring children onto the shared ledger would fold a tenant's whole trail into one row.
      InnerStreamIds = [.. batch.Singles.Select(_recordStreamOf)],
      // #3372: the version each record's payload was written as.
      InnerContracts = Observability.MessageContractStamp.ListOf(batch.Singles.Select(m => m.Envelope.Contract))
    };
  }

  private static Guid _recordStreamOf(OutboxMessage single) {
    var payload = single.Envelope.Payload;
    return payload.ValueKind == System.Text.Json.JsonValueKind.Object
        && payload.TryGetProperty(nameof(EventAudited.Id), out var id)
        && id.ValueKind == System.Text.Json.JsonValueKind.String
        && id.TryGetGuid(out var recordId)
      ? recordId
      : single.StreamId ?? Guid.Empty;
  }
}
