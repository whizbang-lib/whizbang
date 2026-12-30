// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3412: the context an occurrence carries when it leaves the outbox drain. One that runs as the system carries the
/// system's context for all tenants, the context a publish made with <c>AsSystem().ForAllTenants()</c> carries. One with
/// a destination is sent over the transport, so its hop also names its stream, which is where a receiver reads the
/// stream of a message from.
/// </summary>
/// <docs>fundamentals/temporal/temporal-engine#the-principal-an-occurrence-runs-as</docs>
/// <code-under-test>src/Whizbang.Core/Workers/OccurrenceRunAs.cs</code-under-test>
public class OccurrenceRunAsTests {
  private static OutboxWork _occurrence(string metadata, string? destination = null, Guid? stream = null) {
    var id = (Guid)TrackedGuid.New();
    return new OutboxWork {
      MessageId = id,
      Destination = destination,
      StreamId = stream,
      MessageType = "PaymentTimedOut",
      EnvelopeType = "env",
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        Payload = JsonElement.Parse("{}"),
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = [],
      },
      Attempts = 1,
      Status = MessageProcessingStatus.Stored,
      MetadataJson = metadata,
    };
  }

  private static string _systemMetadata() =>
    $$"""{"scheduleId": "{{(Guid)TrackedGuid.New()}}", "occurrence": 1, "authorityPrincipalId": null, "authorityClaims": null, "runAs": 1}""";

  private static string _principalMetadata(Guid principal) =>
    $$"""{"scheduleId": "{{(Guid)TrackedGuid.New()}}", "occurrence": 1, "authorityPrincipalId": "{{principal}}"}""";

  private static string _noPrincipalMetadata() =>
    $$"""{"scheduleId": "{{(Guid)TrackedGuid.New()}}", "occurrence": 1, "authorityPrincipalId": null}""";

  [Test]
  public async Task ASystemOccurrence_RunsAsTheSystemForAllTenants_WhateverItsScheduleScopeNamesAsync() {
    var local = _occurrence(_systemMetadata());
    var withATenantInItsScope = _occurrence(_systemMetadata());

    OccurrenceRunAs.Apply(local, null);
    OccurrenceRunAs.Apply(withATenantInItsScope, """{"TenantId": "tenant-7"}""");

    foreach (var work in new[] { local, withATenantInItsScope }) {
      var scope = work.Envelope.GetCurrentScope()!.Scope;
      await Assert.That(scope.UserId).IsEqualTo("SYSTEM").Because("the principal a publish made as the system carries");
      await Assert.That(scope.TenantId).IsEqualTo(TenantConstants.AllTenants)
        .Because("the system's occurrence is for all tenants: its schedule's scope does not narrow it");
    }
  }

  [Test]
  public async Task ASystemOccurrence_CarriesTheScopeAPublishMadeAsTheSystemForAllTenantsCarriesAsync() {
    var work = _occurrence(_systemMetadata());

    OccurrenceRunAs.Apply(work, null);

    var asPublished = ScopeDelta.FromPerspectiveScope(new PerspectiveScope { UserId = "SYSTEM", TenantId = TenantConstants.AllTenants })!;
    var carried = work.Envelope.Hops.Single().Scope!;
    await Assert.That(JsonSerializer.Serialize(carried.Values![ScopeProp.Scope]))
      .IsEqualTo(JsonSerializer.Serialize(asPublished.Values![ScopeProp.Scope]))
      .Because("a receiver's security policy sees the same scope either way");
    await Assert.That(carried.Collections).IsNull().Because("the system carries no claims");
  }

  [Test]
  public async Task AnAddressedOccurrence_NamesItsStreamOnItsHop_WithItsPrincipalsScopeAsync() {
    var principal = (Guid)TrackedGuid.New();
    var stream = (Guid)TrackedGuid.New();
    var work = _occurrence(_principalMetadata(principal), destination: "a-topic", stream: stream);

    OccurrenceRunAs.Apply(work, """{"TenantId": "tenant-7"}""");

    await Assert.That(work.Envelope.Hops.Count).IsEqualTo(1);
    await Assert.That(StreamIdentity.Of(work.Envelope)).IsEqualTo(stream)
      .Because("a receiver stores the message on the stream its first hop names, the schedule's");
    await Assert.That(work.Envelope.GetCurrentScope()!.Scope.UserId).IsEqualTo(principal.ToString());
    await Assert.That(work.Envelope.GetCurrentScope()!.Scope.TenantId).IsEqualTo("tenant-7");
  }

  [Test]
  public async Task AnAddressedOccurrence_WithNoPrincipal_StillNamesItsStream_AndCarriesNoScopeAsync() {
    var stream = (Guid)TrackedGuid.New();
    var work = _occurrence(_noPrincipalMetadata(), destination: "a-topic", stream: stream);

    OccurrenceRunAs.Apply(work, """{"TenantId": "tenant-7"}""");

    await Assert.That(StreamIdentity.Of(work.Envelope)).IsEqualTo(stream);
    await Assert.That(work.Envelope.GetCurrentScope()).IsNull()
      .Because("a schedule stored with no principal runs as no one, addressed or not");
  }

  [Test]
  public async Task AnAddressedOccurrence_WithNoStream_NamesNoneAsync() {
    var work = _occurrence(_systemMetadata(), destination: "a-topic", stream: null);

    OccurrenceRunAs.Apply(work, null);

    await Assert.That(StreamIdentity.FromHops(work.Envelope).HasValue).IsFalse();
    await Assert.That(work.Envelope.GetCurrentScope()!.Scope.UserId).IsEqualTo("SYSTEM");
  }

  [Test]
  public async Task AnOccurrenceDeliveredHere_NamesNoStreamOnItsHop_AndOneWithNoPrincipalGetsNoHopAsync() {
    var principal = (Guid)TrackedGuid.New();
    var withPrincipal = _occurrence(_principalMetadata(principal), destination: null, stream: (Guid)TrackedGuid.New());
    var emptyDestination = _occurrence(_principalMetadata(principal), destination: "", stream: (Guid)TrackedGuid.New());
    var noPrincipal = _occurrence(_noPrincipalMetadata(), destination: null, stream: (Guid)TrackedGuid.New());

    OccurrenceRunAs.Apply(withPrincipal, null);
    OccurrenceRunAs.Apply(emptyDestination, null);
    OccurrenceRunAs.Apply(noPrincipal, null);

    await Assert.That(withPrincipal.Envelope.Hops.Single().Metadata).IsNull()
      .Because("an occurrence delivered by the drain is as it was before: its hop carries its scope and nothing else");
    await Assert.That(emptyDestination.Envelope.Hops.Single().Metadata).IsNull();
    await Assert.That(noPrincipal.Envelope.Hops).IsEmpty();
  }
}
