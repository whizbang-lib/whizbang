// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Serialization;
using Whizbang.Core.Temporal;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// Scheduled erasure (#3009): an erasure of a subject, of one of its classes or of one purpose is a keyed one-shot
/// schedule on the temporal engine whose occurrence names the target; scheduling the same target again moves it, it can
/// be listed, rescheduled and canceled while it is pending, and the occurrence erases through the on-demand selector with
/// its origin recorded.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectErasureScheduler.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/DataProtection/ScheduledSubjectErasure.cs</code-under-test>
public class SubjectErasureSchedulerTests {
  private static readonly DateTimeOffset _now = new(2026, 12, 9, 12, 0, 0, TimeSpan.Zero);
  private static readonly DateTimeOffset _due = _now.AddDays(30);
  private static readonly Guid _alice = Guid.CreateVersion7();
  private static readonly Guid _bob = Guid.CreateVersion7();
  private static readonly Guid _operator = Guid.CreateVersion7();

  private static (SubjectErasureScheduler Scheduler, FakeSchedules Schedules) _scheduler() {
    var schedules = new FakeSchedules();
    return (new SubjectErasureScheduler(schedules, schedules, new FakeTimeProvider(_now)), schedules);
  }

  [Test]
  public async Task SchedulingASubject_CreatesOneKeyedOneShot_WhoseOccurrenceNamesTheSubjectAsync() {
    var (scheduler, schedules) = _scheduler();

    var pending = await scheduler.ScheduleSubjectAsync(_alice, _due, _operator);

    var definition = schedules.Created.Single();
    await Assert.That(pending).IsEqualTo(new PendingSubjectErasure(definition.ScheduleId!.Value, _alice, null, null, _due));
    await Assert.That(definition.Kind).IsEqualTo(RecurrenceKind.OneShot);
    await Assert.That(definition.StartAt).IsEqualTo(_due);
    await Assert.That(definition.AuthorityPrincipalId).IsEqualTo(_operator);
    await Assert.That(definition.StreamId).IsEqualTo(SubjectErasureSchedule.ControlStreamId);
    await Assert.That(definition.EventType).IsEqualTo(TypeNameFormatter.Format(typeof(ScheduledSubjectErasure)));
    await Assert.That(definition.Key).IsEqualTo(SubjectErasureSchedule.KeyOf(new ScheduledSubjectErasure(_alice, null, null)));
    await Assert.That(definition.ScheduleId).IsEqualTo(SubjectErasureSchedule.IdOf(new ScheduledSubjectErasure(_alice, null, null)));
    await Assert.That(_payloadOf(definition)).IsEqualTo(new ScheduledSubjectErasure(_alice, null, null));
  }

  [Test]
  public async Task SchedulingTheSameTargetAgain_MovesIt_AndEachLevelIsATargetOfItsOwnAsync() {
    var (scheduler, _) = _scheduler();

    var first = await scheduler.ScheduleSubjectAsync(_alice, _due, _operator);
    var moved = await scheduler.ScheduleSubjectAsync(_alice, _due.AddDays(1), _operator);
    var byClass = await scheduler.ScheduleSubjectClassAsync(_alice, DataClass.PersonalData, _due, _operator);
    var byPurpose = await scheduler.ScheduleSubjectPurposeAsync(_alice, DataClass.PersonalData, "Marketing", _due, _operator);
    var other = await scheduler.ScheduleSubjectAsync(_bob, _due, _operator);

    await Assert.That(moved.Id).IsEqualTo(first.Id).Because("one pending erasure per target: scheduling again moves it");
    await Assert.That(moved.DueAt).IsEqualTo(_due.AddDays(1));
    await Assert.That(new[] { first.Id, byClass.Id, byPurpose.Id, other.Id }.Distinct().Count()).IsEqualTo(4);
    await Assert.That(byClass).IsEqualTo(new PendingSubjectErasure(byClass.Id, _alice, DataClass.PersonalData, null, _due));
    await Assert.That(byPurpose).IsEqualTo(new PendingSubjectErasure(byPurpose.Id, _alice, DataClass.PersonalData, "Marketing", _due));
    await Assert.That((await scheduler.ListAsync()).Count).IsEqualTo(4);
    await Assert.That((await scheduler.ListAsync(_bob)).Select(p => p.Id)).IsEquivalentTo([other.Id]);
  }

  [Test]
  public async Task AClassNameHoldingTheKeysSeparator_NeverSharesAKeyWithAnotherTargetAsync() {
    var one = SubjectErasureSchedule.KeyOf(new ScheduledSubjectErasure(_alice, "a:b", "c"));
    var other = SubjectErasureSchedule.KeyOf(new ScheduledSubjectErasure(_alice, "a", "b:c"));

    await Assert.That(one).IsNotEqualTo(other);
    await Assert.That(one).StartsWith(SubjectErasureSchedule.KeyPrefixOf(_alice));
    await Assert.That(SubjectErasureSchedule.KeyPrefixOf(_alice)).StartsWith(SubjectErasureSchedule.KeyPrefixOf(null));
  }

  [Test]
  public async Task TheOccurrence_ErasesThroughTheOnDemandSelectorOfItsLevel_RecordedAsScheduledAsync() {
    var subject = new ScheduledSubjectErasure(_alice, null, null).ToSelector();
    var byClass = new ScheduledSubjectErasure(_alice, DataClass.Financial, null).ToSelector();
    var byPurpose = new ScheduledSubjectErasure(_alice, DataClass.PersonalData, "Marketing").ToSelector();

    await Assert.That(subject.Level).IsEqualTo(SubjectErasureLevel.Subject);
    await Assert.That(byClass.Level).IsEqualTo(SubjectErasureLevel.Class);
    await Assert.That(byPurpose.Level).IsEqualTo(SubjectErasureLevel.Purpose);
    await Assert.That(new[] { subject, byClass, byPurpose }.All(s => s.Origin == SubjectErasureOrigin.Scheduled)).IsTrue();
    await Assert.That(byPurpose.Matches(new SubjectKeyRef(_alice, DataClass.PersonalData, "Marketing"))).IsTrue();
    await Assert.That(byPurpose.Matches(new SubjectKeyRef(_alice, DataClass.PersonalData))).IsFalse();
    await Assert.That(byClass.Matches(new SubjectKeyRef(_alice, DataClass.PersonalData))).IsFalse();
  }

  [Test]
  public async Task ATimeThatHasPassed_AnEmptyClassOrPurpose_AndNoAuthority_AreRefusedAsync() {
    var (scheduler, schedules) = _scheduler();

    await Assert.That(async () => await scheduler.ScheduleSubjectAsync(_alice, _now, _operator)).Throws<ArgumentOutOfRangeException>();
    await Assert.That(async () => await scheduler.ScheduleSubjectAsync(_alice, _due, Guid.Empty)).Throws<ArgumentException>();
    await Assert.That(async () => await scheduler.ScheduleSubjectClassAsync(_alice, "", _due, _operator)).Throws<ArgumentException>();
    await Assert.That(async () => await scheduler.ScheduleSubjectPurposeAsync(_alice, "", "Marketing", _due, _operator)).Throws<ArgumentException>();
    await Assert.That(async () => await scheduler.ScheduleSubjectPurposeAsync(_alice, DataClass.PersonalData, "", _due, _operator))
      .Throws<ArgumentException>();
    await Assert.That(schedules.Created).IsEmpty();
  }

  [Test]
  public async Task Rescheduling_MovesAPendingErasureToTheNewTime_KeepingItsTargetAsync() {
    var (scheduler, schedules) = _scheduler();
    var pending = await scheduler.ScheduleSubjectClassAsync(_alice, DataClass.PersonalData, _due, _operator);

    var moved = await scheduler.RescheduleAsync(pending.Id, _due.AddDays(7));

    var (id, update) = schedules.Updated.Single();
    await Assert.That(moved).IsEqualTo(pending with { DueAt = _due.AddDays(7) });
    await Assert.That(id).IsEqualTo(pending.Id);
    await Assert.That(update.Kind).IsEqualTo(RecurrenceKind.OneShot);
    await Assert.That(update.StartAt).IsEqualTo(_due.AddDays(7));
    await Assert.That(JsonSerializer.Deserialize(update.EventDataJson!, _info())).IsEqualTo(new ScheduledSubjectErasure(_alice, DataClass.PersonalData, null))
      .Because("an update rewrites the occurrence's payload, so the target is sent again");
    await Assert.That((await scheduler.ListAsync()).Single().DueAt).IsEqualTo(_due.AddDays(7));
  }

  [Test]
  public async Task Rescheduling_AnErasureThatIsNotPending_OrFiredMeanwhile_AnswersNothingAsync() {
    var (scheduler, schedules) = _scheduler();
    var pending = await scheduler.ScheduleSubjectAsync(_alice, _due, _operator);

    var unknown = await scheduler.RescheduleAsync(Guid.CreateVersion7(), _due.AddDays(7));
    schedules.FiresBeforeTheNextUpdate = true;
    var firedMeanwhile = await scheduler.RescheduleAsync(pending.Id, _due.AddDays(7));

    await Assert.That(unknown).IsNull();
    await Assert.That(firedMeanwhile).IsNull().Because("the engine refuses to update a schedule that already fired");
    await Assert.That(async () => await scheduler.RescheduleAsync(pending.Id, _now.AddSeconds(-1))).Throws<ArgumentOutOfRangeException>();
  }

  [Test]
  public async Task Canceling_EndsAPendingErasure_AndNeverTouchesAnotherSchedule_OrOneAlreadyGoneAsync() {
    var (scheduler, schedules) = _scheduler();
    var pending = await scheduler.ScheduleSubjectAsync(_alice, _due, _operator);
    var foreign = (await schedules.CreateAsync(new ScheduleDefinition {
      EventType = "Some.Other.Occurrence, Some.Assembly",
      AuthorityPrincipalId = _operator,
      StartAt = _due,
    })).ScheduleId;

    var canceledForeign = await scheduler.CancelAsync(foreign);
    var canceled = await scheduler.CancelAsync(pending.Id);
    var canceledAgain = await scheduler.CancelAsync(pending.Id);

    await Assert.That(canceledForeign).IsFalse().Because("only a scheduled erasure is canceled here");
    await Assert.That(canceled).IsTrue();
    await Assert.That(canceledAgain).IsFalse();
    await Assert.That(schedules.Canceled).IsEquivalentTo([pending.Id]);
    await Assert.That(await scheduler.ListAsync()).IsEmpty();
  }

  [Test]
  public async Task WithNoTemporalEngine_EveryOperationSaysWhatIsMissingAsync() {
    var schedules = new FakeSchedules();
    var noManager = new SubjectErasureScheduler(null, schedules, new FakeTimeProvider(_now));
    var noCatalog = new SubjectErasureScheduler(schedules, null, timeProvider: null);

    await Assert.That(async () => await noManager.ScheduleSubjectAsync(_alice, _due, _operator)).Throws<InvalidOperationException>();
    await Assert.That(async () => await noCatalog.ListAsync()).Throws<InvalidOperationException>();
    await Assert.That(async () => await noCatalog.RescheduleAsync(_alice, DateTimeOffset.MaxValue)).Throws<InvalidOperationException>();
    await Assert.That(async () => await noCatalog.CancelAsync(_alice)).Throws<InvalidOperationException>();
  }

  [Test]
  public async Task AStoredPayload_ReadsBackAsItsTarget_AndOneThatNamesNoneIsRefusedAsync() {
    var target = new ScheduledSubjectErasure(_alice, DataClass.Health, "Care");

    await Assert.That(SubjectErasureSchedule.TargetOf(SubjectErasureSchedule.PayloadOf(target))).IsEqualTo(target);
    await Assert.That(() => SubjectErasureSchedule.TargetOf("null")).Throws<JsonException>();
    await Assert.That(() => SubjectErasureSchedule.PayloadOf(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => SubjectErasureSchedule.KeyOf(null!)).Throws<ArgumentNullException>();
  }

  private static System.Text.Json.Serialization.Metadata.JsonTypeInfo<ScheduledSubjectErasure> _info() =>
    (System.Text.Json.Serialization.Metadata.JsonTypeInfo<ScheduledSubjectErasure>)JsonContextRegistry.CreateCombinedOptions()
      .GetTypeInfo(typeof(ScheduledSubjectErasure));

  private static ScheduledSubjectErasure? _payloadOf(ScheduleDefinition definition) =>
    JsonSerializer.Deserialize(definition.EventDataJson!, _info());

  /// <summary>
  /// The temporal engine's schedules in memory: create-or-update by key, update and cancel of active schedules only, and
  /// the pending scheduled erasures read back from them, as a storage driver reads them from the schedules table.
  /// </summary>
  private sealed class FakeSchedules : IScheduleManager, IPendingSubjectErasureCatalog {
    private readonly Dictionary<Guid, (ScheduleDefinition Definition, DateTimeOffset NextFireAt, bool Active)> _rows = [];

    public List<ScheduleDefinition> Created { get; } = [];
    public List<(Guid Id, ScheduleUpdate Update)> Updated { get; } = [];
    public List<Guid> Canceled { get; } = [];

    /// <summary>The schedule fires after it is found and before it is updated.</summary>
    public bool FiresBeforeTheNextUpdate { get; set; }

    public Task<ScheduleHandle> CreateAsync(ScheduleDefinition definition, CancellationToken cancellationToken = default) {
      Created.Add(definition);
      var id = definition.ScheduleId ?? Guid.CreateVersion7();
      var created = !_rows.ContainsKey(id);
      _rows[id] = (definition, definition.StartAt!.Value, true);
      return Task.FromResult(new ScheduleHandle(id, definition.StartAt.Value, created));
    }

    public Task<ScheduleUpdateResult?> UpdateAsync(
        Guid scheduleId, ScheduleUpdate update, long? expectedVersion = null, CancellationToken cancellationToken = default) {
      if (FiresBeforeTheNextUpdate) {
        return Task.FromResult<ScheduleUpdateResult?>(null);
      }
      Updated.Add((scheduleId, update));
      var (definition, _, _) = _rows[scheduleId];
      _rows[scheduleId] = (definition with { EventDataJson = update.EventDataJson }, update.StartAt!.Value, true);
      return Task.FromResult<ScheduleUpdateResult?>(new ScheduleUpdateResult(update.StartAt.Value, 1));
    }

    public Task<bool> CancelAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) {
      Canceled.Add(scheduleId);
      var (definition, nextFireAt, active) = _rows[scheduleId];
      _rows[scheduleId] = (definition, nextFireAt, false);
      return Task.FromResult(active);
    }

    public ValueTask<IReadOnlyList<PendingSubjectErasure>> ListAsync(Guid? subject, CancellationToken cancellationToken = default) =>
      ValueTask.FromResult<IReadOnlyList<PendingSubjectErasure>>([.. _rows
        .Where(row => row.Value.Active && row.Value.Definition.Key?.StartsWith(SubjectErasureSchedule.KeyPrefixOf(subject), StringComparison.Ordinal) == true)
        .Select(row => _pending(row.Key, row.Value.Definition, row.Value.NextFireAt))]);

    public async ValueTask<PendingSubjectErasure?> FindAsync(Guid id, CancellationToken cancellationToken = default) =>
      (await ListAsync(null, cancellationToken)).FirstOrDefault(p => p.Id == id);

    private static PendingSubjectErasure _pending(Guid id, ScheduleDefinition definition, DateTimeOffset dueAt) {
      var target = _payloadOf(definition)!;
      return new PendingSubjectErasure(id, target.Subject, target.DataClass, target.Purpose, dueAt);
    }

    public Task<bool> PauseAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<bool> ResumeAsync(Guid scheduleId, long? expectedVersion = null, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<IReadOnlyList<ScheduleSummary>> FindByEventTypeAsync(Guid pinnedId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();
    public Task<bool> CancelByKeyAsync(string key, CancellationToken cancellationToken = default) => throw new NotSupportedException();

    public Task<Guid?> TriggerNowAsync(Guid scheduleId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
  }
}
