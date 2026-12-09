// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>The event that creates a row.</summary>
public sealed record OriginOrderCreated : IEvent {
  [StreamId]
  public Guid Id { get; init; }
  public string Value { get; init; } = string.Empty;
}

/// <summary>An update of a field of the row.</summary>
public sealed record OriginOrderUpdated : IEvent {
  [StreamId]
  public Guid Id { get; init; }
  public string Value { get; init; } = string.Empty;
}

public sealed record OriginOrderModel {
  [StreamId]
  public Guid Id { get; init; }
  public bool Created { get; init; }
  public string Value { get; init; } = string.Empty;
}

/// <summary>A read model that ignores an update for a stream with no row.</summary>
public sealed class OriginOrderPerspective :
    IPerspectiveFor<OriginOrderModel, OriginOrderCreated>,
    IPerspectiveFor<OriginOrderModel, OriginOrderUpdated> {
  public OriginOrderModel Apply(OriginOrderModel currentData, OriginOrderCreated @event) =>
    new() { Id = @event.Id, Created = true, Value = @event.Value };

  public OriginOrderModel Apply(OriginOrderModel currentData, OriginOrderUpdated @event) =>
    currentData.Created ? currentData with { Value = @event.Value } : null!;  // no row yet: the update is dropped
}

/// <summary>
/// #2994, through a real runner: a received stream whose creating event (origin version 1) was stamped with a higher
/// commit sequence than a later update (version 49), stored with the update first. A rewind folds it by the stream order
/// rule in force, which the runner asks its host's <see cref="IStreamOrderRuleSource"/> for once per replay. By rule 2 the
/// creating event is folded first and the row ends with the update's value; by rule 1, the rule of an earlier release, the
/// update is folded first and dropped.
/// </summary>
/// <docs>fundamentals/event-store/origin-version-order</docs>
public class OriginVersionOrderRewindTests {
  private const string RUNNER = "Whizbang.Core.Unit.Perspectives.Tests.Generated.OriginOrderPerspectiveRunner";
  private const string OVERWRITE_RUNNER = "Whizbang.Core.Unit.Perspectives.Tests.Generated.OverwritePermissionsPerspectiveRunner";
  private const string FOLDED_RUNNER = "Whizbang.Core.Unit.Perspectives.Tests.Generated.FoldedPermissionsPerspectiveRunner";
  private static readonly Guid _origin = Guid.Parse("0199a000-0000-7000-8000-00000000000a");

  private sealed class FixedRule(StreamOrderRule rule) : IStreamOrderRuleSource {
    public int Asked { get; private set; }

    public ValueTask<StreamOrderRule> CurrentAsync(CancellationToken cancellationToken = default) {
      Asked++;
      return ValueTask.FromResult(rule);
    }
  }

  private static ServiceProvider _services(IStreamOrderRuleSource? rules) {
    var services = new ServiceCollection();
    services.AddLogging();
    services.AddSingleton<OriginOrderPerspective>();
    services.AddSingleton<OverwritePermissionsPerspective>();
    services.AddSingleton<FoldedPermissionsPerspective>();
    if (rules is not null) {
      services.AddSingleton(rules);
    }
    return services.BuildServiceProvider();
  }

  // The reported shape: the update, origin version 49 and the lower commit sequence, stored before the creating event.
  private static async Task<InMemoryEventStore> _retroactivelyStampedStreamAsync(Guid id) {
    var events = new InMemoryEventStore();
    await events.AppendAsync(id, GeneratedRunners.Envelope(
      new OriginOrderUpdated { Id = id, Value = "the update's value" }, _origin, 298_355, sourceStreamVersion: 49));
    await events.AppendAsync(id, GeneratedRunners.Envelope(
      new OriginOrderCreated { Id = id, Value = "the creating value" }, _origin, 306_060, sourceStreamVersion: 1));
    return events;
  }

  [Test]
  public async Task ARewind_OfAStreamWhoseCreatingEventWasStampedAfterItsUpdate_EndsWithTheUpdatesValueAsync() {
    var id = TrackedGuid.New().Value;
    var events = await _retroactivelyStampedStreamAsync(id);
    var rows = new InMemoryRows<OriginOrderModel>();
    // A host that registers no rule source shares its store with no earlier release: the accepted rule, rule 2.
    await using var services = _services(rules: null);
    var runner = GeneratedRunners.Create(RUNNER, services, events, rows, null, null);

    _ = await runner.RewindAndRunAsync(id, nameof(OriginOrderPerspective), TrackedGuid.New().Value, CancellationToken.None);

    await Assert.That(rows.Row(id).Value).IsEqualTo("the update's value")
      .Because("the creating event, origin version 1, is folded before the update at version 49");
  }

  [Test]
  public async Task ARewind_WhileTheStoresRuleIsRuleOne_FoldsByCommitSequence_AsAnEarlierReleaseDoesAsync() {
    var id = TrackedGuid.New().Value;
    var events = await _retroactivelyStampedStreamAsync(id);
    var rows = new InMemoryRows<OriginOrderModel>();
    var rules = new FixedRule(StreamOrderRule.SequenceFirst);
    await using var services = _services(rules);
    var runner = GeneratedRunners.Create(RUNNER, services, events, rows, null, null);

    _ = await runner.RewindAndRunAsync(id, nameof(OriginOrderPerspective), TrackedGuid.New().Value, CancellationToken.None);

    await Assert.That(rows.Row(id).Value).IsEqualTo("the creating value")
      .Because("while an instance of an earlier release is live every instance folds as it does: the update first, dropped");
    await Assert.That(rules.Asked).IsGreaterThan(0).Because("the runner asks its host for the rule in force");
  }

  [Test]
  public async Task ARewind_OnceTheStoresRuleIsRuleTwo_FoldsByOriginVersionAsync() {
    var id = TrackedGuid.New().Value;
    var events = await _retroactivelyStampedStreamAsync(id);
    var rows = new InMemoryRows<OriginOrderModel>();
    await using var services = _services(new FixedRule(StreamOrderRule.VersionFirst));
    var runner = GeneratedRunners.Create(RUNNER, services, events, rows, null, null);

    _ = await runner.RewindAndRunAsync(id, nameof(OriginOrderPerspective), TrackedGuid.New().Value, CancellationToken.None);

    await Assert.That(rows.Row(id).Value).IsEqualTo("the update's value");
  }

  [Test]
  [Arguments(StreamOrderRule.SequenceFirst, 1)]
  [Arguments(StreamOrderRule.VersionFirst, 49)]
  public async Task AnOverwriteOnlyRewind_AppliesTheEventLastByTheRuleInForce_AloneAsync(StreamOrderRule rule, int expectedRevision) {
    var userId = TrackedGuid.New().Value;
    var events = new InMemoryEventStore();
    await events.AppendAsync(userId, GeneratedRunners.Envelope(
      new PermissionsSet { UserId = userId, Revision = 49, Permissions = "update" }, _origin, 298_355, sourceStreamVersion: 49));
    await events.AppendAsync(userId, GeneratedRunners.Envelope(
      new PermissionsSet { UserId = userId, Revision = 1, Permissions = "created" }, _origin, 306_060, sourceStreamVersion: 1));
    var rows = new InMemoryRows<PermissionSetModel>();
    var counter = new ApplyCounter();
    await using var services = _services(new FixedRule(rule));
    var runner = GeneratedRunners.Create(OVERWRITE_RUNNER, services, events, rows, null, null);

    ApplyCounter.Current.Value = counter;
    _ = await runner.RewindAndRunAsync(userId, nameof(OverwritePermissionsPerspective), TrackedGuid.New().Value, CancellationToken.None);

    await Assert.That(rows.Row(userId).Revision).IsEqualTo(expectedRevision);
    await Assert.That(counter.Applies).IsEqualTo(1).Because("only the last event in the rule's order is applied");
  }

  [Test]
  public async Task AnOverwriteOnlyRewind_WhoseLastEventTheReadCannotName_FoldsTheStreamInFullAsync() {
    // An event without a version that follows the versioned one by its commit sequence: under rule 2 which event is last
    // depends on the whole stream, so the read names none and the rewind folds every event, as without the marker.
    var userId = TrackedGuid.New().Value;
    async Task<InMemoryEventStore> streamAsync() {
      var events = new InMemoryEventStore();
      await events.AppendAsync(userId, GeneratedRunners.Envelope(
        new PermissionsSet { UserId = userId, Revision = 1, Permissions = "versioned" }, _origin, 10, sourceStreamVersion: 1));
      await events.AppendAsync(userId, GeneratedRunners.Envelope(
        new PermissionsSet { UserId = userId, Revision = 2, Permissions = "unversioned, later" }, _origin, 90));
      return events;
    }
    var (overwriteRows, foldedRows) = (new InMemoryRows<PermissionSetModel>(), new InMemoryRows<PermissionSetModel>());
    var (overwriteCounter, foldedCounter) = (new ApplyCounter(), new ApplyCounter());
    await using var services = _services(new FixedRule(StreamOrderRule.VersionFirst));
    var overwrite = GeneratedRunners.Create(OVERWRITE_RUNNER, services, await streamAsync(), overwriteRows, null, null);
    var folded = GeneratedRunners.Create(FOLDED_RUNNER, services, await streamAsync(), foldedRows, null, null);

    ApplyCounter.Current.Value = overwriteCounter;
    _ = await overwrite.RewindAndRunAsync(userId, nameof(OverwritePermissionsPerspective), TrackedGuid.New().Value, CancellationToken.None);
    ApplyCounter.Current.Value = foldedCounter;
    _ = await folded.RewindAndRunAsync(userId, nameof(FoldedPermissionsPerspective), TrackedGuid.New().Value, CancellationToken.None);

    await Assert.That(overwriteRows.Row(userId)).IsEqualTo(foldedRows.Row(userId));
    await Assert.That(overwriteRows.Row(userId).Revision).IsEqualTo(2);
    await Assert.That(overwriteCounter.Applies).IsEqualTo(foldedCounter.Applies)
      .Because("the rewind fell back to the full fold, which applies every event");
  }
}
