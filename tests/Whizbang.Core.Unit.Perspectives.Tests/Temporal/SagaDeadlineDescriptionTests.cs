// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Temporal;

namespace Whizbang.Core.Tests.Temporal;

/// <summary>
/// #3412: a deadline armed from a <see cref="SagaDeadline"/> is the same keyed one-shot on the saga's stream as one armed
/// with the principal-only form, and carries what that form cannot say: where its event is sent and that it runs as the
/// system. Uses a recording <see cref="IScheduleManager"/> (no database).
/// </summary>
/// <docs>fundamentals/temporal/saga-deadlines</docs>
/// <code-under-test>src/Whizbang.Core/Temporal/SagaDeadlineScheduler.cs</code-under-test>
public class SagaDeadlineDescriptionTests {
  private sealed class RecordingManager : IScheduleManager {
    public ScheduleDefinition? Created { get; private set; }

    public Task<ScheduleHandle> CreateAsync(ScheduleDefinition definition, CancellationToken cancellationToken = default) {
      Created = definition;
      return Task.FromResult(new ScheduleHandle(definition.ScheduleId!.Value, definition.StartAt!.Value, true));
    }
    public Task<bool> CancelByKeyAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> CancelAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> PauseAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<bool> ResumeAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<Guid?> TriggerNowAsync(Guid scheduleId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<ScheduleUpdateResult?> UpdateAsync(
      Guid scheduleId, ScheduleUpdate update, long? expectedVersion = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }

  private static readonly Guid _saga = Guid.Parse("11111111-2222-3333-4444-555555555555");
  private static readonly DateTimeOffset _at = new(2026, 07, 20, 09, 00, 00, TimeSpan.Zero);

  private static SagaDeadline _deadline() => new() {
    SagaStreamId = _saga,
    Name = "abandon",
    At = _at,
    EventType = "RunTimedOut",
    EventDataJson = """{"run": 7}""",
    RunAs = ScheduleRunAs.SystemForAllTenants,
    ScopeJson = """{"TenantId": "tenant-7"}""",
    Destination = "saga-events",
    Target = "service-a",
  };

  [Test]
  public async Task SetDeadline_FromADescription_CarriesItsAddressAndRunAs_OnTheKeyedOneShotAsync() {
    var manager = new RecordingManager();
    var scheduler = new SagaDeadlineScheduler(manager);

    var handle = await scheduler.SetDeadlineAsync(_deadline());

    var stored = manager.Created!;
    await Assert.That(handle.ScheduleId).IsEqualTo(scheduler.DeadlineScheduleId(_saga, "abandon"));
    await Assert.That(stored.ScheduleId).IsEqualTo(scheduler.DeadlineScheduleId(_saga, "abandon"))
      .Because("the same saga and name are the same schedule, so arming it again moves it");
    await Assert.That(stored.Key).IsEqualTo($"saga:{_saga:N}:abandon");
    await Assert.That(stored.StreamId).IsEqualTo(_saga);
    await Assert.That(stored.Kind).IsEqualTo(RecurrenceKind.OneShot);
    await Assert.That(stored.StartAt).IsEqualTo(_at);
    await Assert.That(stored.EventType).IsEqualTo("RunTimedOut");
    await Assert.That(stored.EventDataJson).IsEqualTo("""{"run": 7}""");
    await Assert.That(stored.RunAs).IsEqualTo(ScheduleRunAs.SystemForAllTenants);
    await Assert.That(stored.AuthorityPrincipalId).IsEqualTo(Guid.Empty).Because("the system names no principal");
    await Assert.That(stored.AuthorityClaimsJson).IsNull();
    await Assert.That(stored.ScopeJson).IsEqualTo("""{"TenantId": "tenant-7"}""");
    await Assert.That(stored.Destination).IsEqualTo("saga-events");
    await Assert.That(stored.Target).IsEqualTo("service-a");
  }

  [Test]
  public async Task SetDeadline_FromADescriptionThatNamesAPrincipal_CarriesItAndItsClaimsAsync() {
    var manager = new RecordingManager();
    var principal = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

    _ = await new SagaDeadlineScheduler(manager).SetDeadlineAsync(_deadline() with {
      RunAs = ScheduleRunAs.Principal,
      AuthorityPrincipalId = principal,
      AuthorityClaimsJson = """{"role": "ops"}""",
      Destination = null,
      Target = null,
    });

    await Assert.That(manager.Created!.RunAs).IsEqualTo(ScheduleRunAs.Principal);
    await Assert.That(manager.Created!.AuthorityPrincipalId).IsEqualTo(principal);
    await Assert.That(manager.Created!.AuthorityClaimsJson).IsEqualTo("""{"role": "ops"}""");
    await Assert.That(manager.Created!.Destination).IsNull();
    await Assert.That(manager.Created!.Target).IsNull();
  }

  [Test]
  public async Task SetDeadline_FromNoDescription_OrOneWithNoNameOrEventType_ThrowsAsync() {
    var scheduler = new SagaDeadlineScheduler(new RecordingManager());

    await Assert.That(async () => await scheduler.SetDeadlineAsync(null!)).Throws<ArgumentNullException>();
    await Assert.That(async () => await scheduler.SetDeadlineAsync(_deadline() with { Name = " " })).Throws<ArgumentException>();
    await Assert.That(async () => await scheduler.SetDeadlineAsync(_deadline() with { EventType = "" })).Throws<ArgumentException>();
  }
}
