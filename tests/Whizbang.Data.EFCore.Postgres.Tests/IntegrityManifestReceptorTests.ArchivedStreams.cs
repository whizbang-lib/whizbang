// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// #2722: a re-check heals a per-stream row whose stored whole-stream digest equals the origin's digest of the answered
/// window, even though the row carries a window. A receiver that archived a stream holds the stream's digest (the archive
/// carries it) but not its events, so the fold of the answered window reads short for good; the stored digest of the whole
/// stream equal to the origin's digest of the window means this service holds exactly the events of that window.
/// </summary>
public partial class IntegrityManifestReceptorTests {
  [Test]
  public async Task ManifestReceptor_ARecheckAnswer_HealsAWindowedRowWhoseStoredWholeStreamDigestEqualsTheOriginsAsync() {
    var (coordinator, transport, ledger, receptor, cleared) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    await _reportStaleAsync(ledger, coordinator.OriginId, stream);
    coordinator.ReceivedDigests = [];            // the stream is archived here: the window's fold holds none of its events
    coordinator.UnsettledReceivedDigests = [];
    coordinator.StoredDigests = [_digest(stream, 0x3, 0x3, 2)];   // what the archive carried, kept whole-stream

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(stream, 0x3, 0x3, 2)])) with { Recheck = true });

    await Assert.That(ledger.Count).IsEqualTo(0)
      .Because("this service holds exactly the window's events, so the window has nothing missing");
    await Assert.That(cleared()).IsEqualTo(1L);
    await Assert.That(_redeliveries(transport)).IsEmpty();
  }

  [Test]
  public async Task ManifestReceptor_ARecheckAnswer_KeepsTheRow_WhenTheStoredWholeStreamDigestDiffersAsync() {
    var (coordinator, _, ledger, receptor, cleared) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    await _reportStaleAsync(ledger, coordinator.OriginId, stream);
    coordinator.ReceivedDigests = [];
    coordinator.UnsettledReceivedDigests = [];
    coordinator.StoredDigests = [_digest(stream, 0x1, 0x1, 1)];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(stream, 0x3, 0x3, 2)])) with { Recheck = true });

    await Assert.That(ledger.Count).IsEqualTo(1).Because("a stored digest that differs proves nothing about the window");
    await Assert.That(cleared()).IsEqualTo(0L);
  }

  [Test]
  public async Task ManifestReceptor_ARecheckAnswer_OnAnEngineThatCannotReadStoredDigests_KeepsTheRowAsync() {
    var (coordinator, _, ledger, receptor, _) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    await _reportStaleAsync(ledger, coordinator.OriginId, stream);
    coordinator.ReceivedDigests = [];
    coordinator.UnsettledReceivedDigests = [];
    coordinator.StoredDigests = null;   // the engine cannot say

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(stream, 0x3, 0x3, 2)])) with { Recheck = true });

    await Assert.That(ledger.Count).IsEqualTo(1);
  }

  [Test]
  public async Task ManifestReceptor_ARecheckAnswer_WhenTheStoredDigestAnswerDoesNotLineUp_KeepsTheRowAsync() {
    var (coordinator, _, ledger, receptor, _) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    await _reportStaleAsync(ledger, coordinator.OriginId, stream);
    coordinator.ReceivedDigests = [];
    coordinator.UnsettledReceivedDigests = [];
    coordinator.StoredDigests = [_digest(stream, 0x3, 0x3, 2)];
    coordinator.StoredDigestsAnswerOneShort = true;

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(stream, 0x3, 0x3, 2)])) with { Recheck = true });

    await Assert.That(ledger.Count).IsEqualTo(1).Because("an answer that does not line up with the buckets cannot be trusted per bucket");
  }

  [Test]
  public async Task ManifestReceptor_AnAuditAnswer_DoesNotReadTheStoredWholeStreamDigestAsync() {
    var (coordinator, _, ledger, receptor, _) = _recheckFixture();
    var stream = TrackedGuid.New().Value;
    await _reportStaleAsync(ledger, coordinator.OriginId, stream);
    coordinator.ReceivedDigests = [];
    coordinator.StoredDigests = [_digest(stream, 0x3, 0x3, 2)];

    await receptor.HandleAsync(_windowed(_manifest(coordinator, [_digest(stream, 0x3, 0x3, 2)])));

    await Assert.That(coordinator.StoredDigestAsks).IsEqualTo(0)
      .Because("only a re-check reads it: the audit's own compare decides as before");
    await Assert.That(ledger.Count).IsEqualTo(1);
  }
}
