// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Dispatch;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;
using Whizbang.Core.Temporal;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Temporal;

/// <summary>
/// #3412: an occurrence says whose authority it runs under, and the pre-fire hook is told. A schedule that runs as the
/// system for all tenants names no principal; its occurrences carry <c>runAs: 1</c> in their metadata.
/// </summary>
/// <docs>fundamentals/temporal/pre-fire-hook</docs>
/// <code-under-test>src/Whizbang.Core/Temporal/ScheduleOccurrencePublishGate.cs</code-under-test>
public class ScheduleOccurrenceRunAsReadTests {
  private static readonly Guid _schedule = Guid.Parse("11111111-1111-1111-1111-111111111111");
  private static readonly Guid _authority = Guid.Parse("22222222-2222-2222-2222-222222222222");

  private sealed class SeeingHook : IScheduleFireHook {
    public ScheduleFireContext? Seen { get; private set; }

    public ValueTask<FireDecision> OnBeforeFireAsync(ScheduleFireContext context, CancellationToken cancellationToken = default) {
      Seen = context;
      return ValueTask.FromResult(FireDecision.Proceed());
    }
  }

  private static ScheduleFireContext _read(string metadata) {
    var read = ScheduleOccurrencePublishGate.TryReadOccurrence(metadata, TrackedGuid.New().Value, "PaymentTimedOut", out var context);
    return read ? context : throw new InvalidOperationException("The metadata was not read as an occurrence's.");
  }

  [Test]
  public async Task AnOccurrence_ThatSaysItRunsAsTheSystem_IsReadAsOne_WithNoPrincipalAsync() {
    var system = _read($$"""{"scheduleId":"{{_schedule}}","occurrence":1,"authorityPrincipalId":null,"authorityClaims":null,"runAs":1}""");

    await Assert.That(system.RunAs).IsEqualTo(ScheduleRunAs.SystemForAllTenants);
    await Assert.That(system.AuthorityPrincipalId).IsEqualTo(Guid.Empty).Because("the system is not a principal with an id");
    await Assert.That(system.AuthorityClaimsJson).IsNull();
  }

  [Test]
  public async Task AnOccurrence_WithNoRunAs_OrOneThisReleaseDoesNotKnow_RunsAsItsPrincipalAsync() {
    var absent = _read($$"""{"scheduleId":"{{_schedule}}","occurrence":1,"authorityPrincipalId":"{{_authority}}"}""");
    var principal = _read($$"""{"scheduleId":"{{_schedule}}","authorityPrincipalId":"{{_authority}}","runAs":0}""");
    var unknown = _read($$"""{"scheduleId":"{{_schedule}}","authorityPrincipalId":"{{_authority}}","runAs":7}""");
    var notANumber = _read($$"""{"scheduleId":"{{_schedule}}","authorityPrincipalId":"{{_authority}}","runAs":"system"}""");
    var notAnInteger = _read($$"""{"scheduleId":"{{_schedule}}","authorityPrincipalId":"{{_authority}}","runAs":1.5}""");

    foreach (var read in new[] { absent, principal, unknown, notANumber, notAnInteger }) {
      await Assert.That(read.RunAs).IsEqualTo(ScheduleRunAs.Principal)
        .Because("only the value this release writes for the system is read as the system; anything else is the schedule's principal");
      await Assert.That(read.AuthorityPrincipalId).IsEqualTo(_authority);
    }
  }

  [Test]
  public async Task TheHook_IsToldAnOccurrenceRunsAsTheSystemAsync() {
    var hook = new SeeingHook();
    var services = new ServiceCollection();
    services.AddSingleton<IScheduleFireHook>(hook);
    await using var provider = services.BuildServiceProvider();
    var gate = new ScheduleOccurrencePublishGate(provider.GetRequiredService<IServiceScopeFactory>(), NullLogger<ScheduleOccurrencePublishGate>.Instance);
    var id = TrackedGuid.New().Value;
    var work = new OutboxWork {
      MessageId = id,
      Envelope = new MessageEnvelope<JsonElement> {
        MessageId = MessageId.From(id),
        DispatchContext = new MessageDispatchContext { Mode = DispatchModes.Local, Source = MessageSource.Local },
        Hops = [],
        Payload = JsonElement.Parse("{}"),
      },
      EnvelopeType = "env",
      MessageType = "PaymentTimedOut",
      Attempts = 0,
      Status = MessageProcessingStatus.Stored,
      Flags = WorkBatchOptions.None,
      MetadataJson = $$"""{"scheduleId":"{{_schedule}}","occurrence":3,"authorityPrincipalId":null,"authorityClaims":null,"runAs":1}""",
    };

    var decision = await gate.EvaluateAsync(work);

    await Assert.That(decision).IsEqualTo(OccurrencePublishDecision.Proceed);
    await Assert.That(hook.Seen!.Value.RunAs).IsEqualTo(ScheduleRunAs.SystemForAllTenants)
      .Because("the hook decides about a system occurrence knowing it is one");
    await Assert.That(hook.Seen!.Value.ScheduleId).IsEqualTo(_schedule);
    await Assert.That(hook.Seen!.Value.OccurrenceNumber).IsEqualTo(3L);
  }
}
