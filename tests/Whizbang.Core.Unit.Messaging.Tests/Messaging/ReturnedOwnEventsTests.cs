// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// The receive boundary's rule for this service's own event delivered back under another service's name (#3246). An origin
/// stored copies of its own events as received from a consumer that answered with them: composite children under ids only
/// the consumer derived, and plain events under the origin's own ids after the origin had removed its copies. Neither id is
/// in the origin's store to compare with, so the rule reads the type's namespace and the origin the event arrives under.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Messaging/ReturnedOwnEvents.cs</code-under-test>
[Category("Unit")]
public class ReturnedOwnEventsTests {
  private static readonly Guid _local = Guid.Parse("0a000000-0000-7000-8000-000000000001");
  private static readonly Guid _consumer = Guid.Parse("0b000000-0000-7000-8000-000000000002");
  private static readonly string[] _owned = ["App.Contracts.Sessions"];
  private const string SESSION_ENDED = "App.Contracts.Sessions.SessionEnded, App.Contracts";
  private const string NOTE_ADDED = "App.Contracts.Notes.NoteAdded, App.Contracts";

  [Test]
  public async Task IsOwnType_ATypeOfAnOwnedNamespace_InEveryFormTheFrameworkWrites_IsOwnAsync() {
    await Assert.That(ReturnedOwnEvents.IsOwnType(SESSION_ENDED, _owned)).IsTrue().Because("the wire and stored form");
    await Assert.That(ReturnedOwnEvents.IsOwnType("App.Contracts.Sessions.SessionEnded", _owned)).IsTrue()
      .Because("the form with no assembly");
    await Assert.That(ReturnedOwnEvents.IsOwnType(
        "Whizbang.Core.Observability.MessageEnvelope`1[[App.Contracts.Sessions.SessionEnded, App.Contracts]], Whizbang.Core", _owned))
      .IsTrue().Because("the envelope type the transport names: the payload's namespace decides, never the envelope's");
    await Assert.That(ReturnedOwnEvents.IsOwnType("App.Contracts.Sessions.Tabs.TabClosed, App.Contracts", _owned)).IsTrue()
      .Because("ownership is hierarchical: an owned domain owns its child namespaces");
  }

  [Test]
  public async Task IsOwnType_ATypeOfAnotherNamespace_OrNoName_IsNotOwnAsync() {
    await Assert.That(ReturnedOwnEvents.IsOwnType(NOTE_ADDED, _owned)).IsFalse();
    await Assert.That(ReturnedOwnEvents.IsOwnType("App.Contracts.SessionsArchive.Moved, App.Contracts", _owned)).IsFalse()
      .Because("a sibling sharing the prefix without a dot boundary is another namespace");
    await Assert.That(ReturnedOwnEvents.IsOwnType(null, _owned)).IsFalse();
    await Assert.That(ReturnedOwnEvents.IsOwnType("", _owned)).IsFalse();
    await Assert.That(ReturnedOwnEvents.IsOwnType(SESSION_ENDED, [])).IsFalse().Because("a service that owns nothing writes nothing of its own");
    await Assert.That(() => ReturnedOwnEvents.IsOwnType(SESSION_ENDED, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task IsReturned_AnOwnEventUnderAnotherOrigin_IsRefusedAsync() {
    await Assert.That(ReturnedOwnEvents.IsReturned(SESSION_ENDED, _consumer, _local, _owned)).IsTrue()
      .Because("only this service writes its own types, so one attributed to the consumer is this service's, delivered back");
  }

  [Test]
  public async Task IsReturned_AnOwnEventAttributedToThisService_IsNotRefusedAsync() {
    await Assert.That(ReturnedOwnEvents.IsReturned(SESSION_ENDED, _local, _local, _owned)).IsFalse()
      .Because("a loopback, or a scheduled publish delivered back to be handled here, names this service as its origin");
    await Assert.That(ReturnedOwnEvents.IsReturned(SESSION_ENDED, Guid.Empty, _local, _owned)).IsFalse()
      .Because("an event with no origin is filed in this service's own lane, as the receive chain files it");
  }

  [Test]
  public async Task IsReturned_AnotherServicesEvent_OrAnUnknownLocalId_IsNotRefusedAsync() {
    await Assert.That(ReturnedOwnEvents.IsReturned(NOTE_ADDED, _consumer, _local, _owned)).IsFalse()
      .Because("the consumer's own events are what it sends");
    await Assert.That(ReturnedOwnEvents.IsReturned(SESSION_ENDED, _consumer, Guid.Empty, _owned)).IsFalse()
      .Because("without this service's own id a loopback cannot be told from another origin, so nothing is refused");
    await Assert.That(ReturnedOwnEvents.IsReturned(SESSION_ENDED, _consumer, _local, [])).IsFalse();
    await Assert.That(() => ReturnedOwnEvents.IsReturned(SESSION_ENDED, _consumer, _local, null!)).Throws<ArgumentNullException>();
  }
}
