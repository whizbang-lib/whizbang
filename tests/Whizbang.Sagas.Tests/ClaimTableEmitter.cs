// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Messaging;
using Whizbang.Sagas.Services;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// A saga emitter over a <see cref="ClaimTable"/>, as <see cref="DispatcherSagaEventEmitter"/> is over the
/// claim table: every once-only publish claims there first, under the holder it names, and claims can be
/// read, read for their holder and released. Records what was published, in order.
/// </summary>
internal sealed class ClaimTableEmitter(ClaimTable claims) : ISagaEventEmitter {

  private readonly Lock _lock = new();
  private readonly List<IEvent> _published = [];
  private readonly List<IReadOnlyCollection<string>> _claimReads = [];

  /// <summary>The claim table the emitter claims in.</summary>
  public ClaimTable Claims { get; } = claims;

  /// <summary>When set, the emitter stands in for a store that cannot read a claim's holder back.</summary>
  public bool CannotReadHolders { get; init; }

  /// <summary>When set, publishing an event of this type fails.</summary>
  public Type? FailPublishing { get; set; }

  /// <summary>Every event published, in order.</summary>
  public IReadOnlyList<IEvent> Published {
    get {
      lock (_lock) {
        return [.. _published];
      }
    }
  }

  /// <summary>Every <see cref="FindClaimedAsync"/> call's keys, in order.</summary>
  public IReadOnlyList<IReadOnlyCollection<string>> ClaimReads {
    get {
      lock (_lock) {
        return [.. _claimReads];
      }
    }
  }

  /// <summary>The scheduled time of each published event that had one.</summary>
  public Dictionary<IEvent, DateTimeOffset> Scheduled { get; } = [];

  public Task PublishAsync<TEvent>(TEvent eventData) where TEvent : IEvent {
    _record(eventData);
    return Task.CompletedTask;
  }

  public Task PublishAsync<TEvent>(TEvent eventData, DateTimeOffset? scheduledFor) where TEvent : IEvent {
    _record(eventData);
    if (scheduledFor is { } at) {
      lock (_lock) {
        Scheduled[eventData] = at;
      }
    }
    return Task.CompletedTask;
  }

  /// <summary>Runs before each once-only publish takes its claim: where a test lets another instance win the key first.</summary>
  public Func<string, Task>? BeforeClaimAsync { get; set; }

  public Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, CancellationToken cancellationToken) where TEvent : IEvent
    => PublishOnceAsync(claimKey, eventData, Guid.CreateVersion7(), cancellationToken);

  public async Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, Guid holderId, CancellationToken cancellationToken)
      where TEvent : IEvent {
    if (BeforeClaimAsync is { } before) {
      await before(claimKey);
    }
    if (!await Claims.TryClaimAsync(claimKey, holderId, cancellationToken)) {
      return false;
    }
    try {
      _record(eventData);
    } catch {
      // As the dispatcher does outside a transaction: a failed publish gives its claim back.
      await Claims.ReleaseAsync(claimKey, cancellationToken);
      throw;
    }
    return true;
  }

  public async Task<bool> PublishOnceAsync<TEvent>(string claimKey, TEvent eventData, DateTimeOffset scheduledFor, CancellationToken cancellationToken)
      where TEvent : IEvent {
    if (!await PublishOnceAsync(claimKey, eventData, cancellationToken)) {
      return false;
    }
    lock (_lock) {
      Scheduled[eventData] = scheduledFor;
    }
    return true;
  }

  public Task<bool> PublishOnceInTenantAsync<TEvent>(string? tenantId, string claimKey, TEvent eventData, CancellationToken cancellationToken)
      where TEvent : IEvent
    => PublishOnceAsync(claimKey, eventData, cancellationToken);

  public async Task<IReadOnlySet<string>> FindClaimedAsync(IReadOnlyCollection<string> claimKeys, CancellationToken cancellationToken) {
    lock (_lock) {
      _claimReads.Add([.. claimKeys]);
    }
    return (await Claims.FindClaimedAsync(claimKeys, cancellationToken))!;
  }

  public Task<Guid?> GetClaimHolderAsync(string claimKey, CancellationToken cancellationToken)
    => CannotReadHolders ? Task.FromResult<Guid?>(null) : Claims.GetClaimedByAsync(claimKey, cancellationToken);

  public Task<bool> ReleaseClaimAsync(string claimKey, CancellationToken cancellationToken)
    => Claims.ReleaseAsync(claimKey, cancellationToken);

  /// <summary>Answers each reclaim call; when unset the emitter has no reclaimer and answers null, as with no driver.</summary>
  public Func<ClosedRunReclaimRequest, ClosedRunReclaimResult>? Reclaimer { get; set; }

  /// <summary>Every reclaim call, in order.</summary>
  public List<ClosedRunReclaimRequest> ReclaimRequests { get; } = [];

  public Task<ClosedRunReclaimResult?> ReclaimClosedRunAsync(ClosedRunReclaimRequest request, CancellationToken cancellationToken) {
    lock (_lock) {
      ReclaimRequests.Add(request);
    }
    return Task.FromResult(Reclaimer?.Invoke(request));
  }

  private void _record(IEvent eventData) {
    if (FailPublishing is { } failing && failing.IsInstanceOfType(eventData)) {
      throw new InvalidOperationException($"publishing {failing.Name} fails");
    }
    lock (_lock) {
      _published.Add(eventData);
    }
  }
}
