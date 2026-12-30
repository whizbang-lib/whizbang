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

  /// <summary>The deadlines armed by name (#3412): the run, the deadline's name and its time.</summary>
  public List<(Guid SagaStreamId, string Name, DateTimeOffset At)> DeadlinesArmed { get; } = [];

  /// <summary>The deadlines canceled by name (#3412).</summary>
  public List<(Guid SagaStreamId, string Name)> DeadlinesCanceled { get; } = [];

  /// <summary>Set to make a deadline's cancel fail.</summary>
  public Exception? CancelDeadlineFails { get; set; }

  public async Task<bool> ArmDeadlineAsync<TEvent>(
      string claimKey, Guid sagaStreamId, string deadlineName, TEvent deadline, DateTimeOffset at, CancellationToken cancellationToken)
      where TEvent : IEvent {
    if (!await PublishOnceAsync(claimKey, deadline, at, cancellationToken)) {
      return false;
    }
    lock (_lock) {
      DeadlinesArmed.Add((sagaStreamId, deadlineName, at));
    }
    return true;
  }

  /// <summary>Runs as a deadline's cancel begins.</summary>
  public Action? BeforeCancelDeadline { get; set; }

  public Task<bool> CancelDeadlineAsync(Guid sagaStreamId, string deadlineName, CancellationToken cancellationToken) {
    BeforeCancelDeadline?.Invoke();
    if (CancelDeadlineFails is { } failure) {
      return Task.FromException<bool>(failure);
    }
    lock (_lock) {
      DeadlinesCanceled.Add((sagaStreamId, deadlineName));
    }
    return Task.FromResult(true);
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

  // ── Runs in a tenant ───────────────────────────────────────────────────

  private readonly AsyncLocal<string?> _tenant = new();

  /// <summary>The tenant each published event was published in, as <see cref="RunInTenantAsync{TResult}"/> set it.</summary>
  public Dictionary<IEvent, string?> PublishedInTenant { get; } = [];

  public async Task<TResult> RunInTenantAsync<TResult>(string? tenantId, Func<CancellationToken, Task<TResult>> work, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(work);
    var outer = _tenant.Value;
    _tenant.Value = tenantId;
    try {
      return await work(cancellationToken);
    } finally {
      _tenant.Value = outer;
    }
  }

  // ── The closed-run scan, read from the claim table as the Postgres function reads it ──

  /// <summary>
  /// The closing event of each run, by run id: its tenant and entity, what the scan reads beside the closed claim. A run
  /// with none here reads as having no tenant and the empty entity.
  /// </summary>
  public Dictionary<Guid, (string? TenantId, Guid EntityId)> ClosingEvents { get; } = [];

  /// <summary>When set, the emitter stands in for one with no reclaimer: the scan cannot tell.</summary>
  public bool CannotScan { get; init; }

  /// <summary>When set, the scan throws it.</summary>
  public Exception? ScanFails { get; set; }

  /// <summary>Every scan's arguments, in order.</summary>
  public List<(string? After, int Window)> Scans { get; } = [];

  public Task<ClosedRunScan?> ScanClosedRunsAsync(string? after, int window, CancellationToken cancellationToken) {
    lock (_lock) {
      Scans.Add((after, window));
    }
    if (ScanFails is { } fails) {
      return Task.FromException<ClosedRunScan?>(fails);
    }
    if (CannotScan) {
      return Task.FromResult<ClosedRunScan?>(null);
    }
    const string closed = "saga-closed:";
    var read = Claims.Rows
      .Where(r => r.Key.StartsWith(closed, StringComparison.Ordinal) && (after is null || string.CompareOrdinal(r.Key, after) > 0))
      .OrderBy(r => r.Key, StringComparer.Ordinal)
      .Take(window)
      .ToList();
    var unarmed = new List<UnarmedClosedRun>();
    foreach (var row in read) {
      var rest = row.Key[closed.Length..];
      var split = rest.LastIndexOf(':');
      if (split <= 0 || !Guid.TryParse(rest[(split + 1)..], out var runId) || Claims.IsHeld("saga-reclaim:" + rest)) {
        continue;
      }
      var (tenant, entity) = ClosingEvents.TryGetValue(runId, out var closing) ? closing : (null, Guid.Empty);
      unarmed.Add(new UnarmedClosedRun(rest[..split], runId, row.ClaimedAt, tenant, entity));
    }
    return Task.FromResult<ClosedRunScan?>(new ClosedRunScan(unarmed, read.Count < window ? null : read[^1].Key));
  }

  /// <summary>The runs whose reclaim trigger dead-lettered for good, held or permanently failed (#3077).</summary>
  public HashSet<Guid> DeadLetteredTriggers { get; } = [];

  /// <summary>Every release's saga names, in order (#3077).</summary>
  public List<IReadOnlyCollection<string>> Releases { get; } = [];

  /// <summary>When set, the release throws it.</summary>
  public Exception? ReleaseFails { get; set; }

  /// <summary>
  /// Releases the reclaim claim of each closed run of a named saga whose trigger dead-lettered, as the driver does, and
  /// names it with its closing event's tenant and entity; a run released is no longer dead-lettered.
  /// </summary>
  public Task<IReadOnlyList<UnarmedClosedRun>?> ReleaseDeadLetteredReclaimsAsync(
      IReadOnlyCollection<string> sagaNames, int limit, int maxRearms, CancellationToken cancellationToken) {
    lock (_lock) {
      Releases.Add([.. sagaNames]);
    }
    if (ReleaseFails is { } fails) {
      return Task.FromException<IReadOnlyList<UnarmedClosedRun>?>(fails);
    }
    if (CannotScan) {
      return Task.FromResult<IReadOnlyList<UnarmedClosedRun>?>(null);
    }
    var released = new List<UnarmedClosedRun>();
    foreach (var saga in sagaNames) {
      foreach (var runId in DeadLetteredTriggers.ToList()) {
        var reclaimKey = $"saga-reclaim:{saga}:{runId}";
        var closed = Claims.Rows.FirstOrDefault(r => r.Key == $"saga-closed:{saga}:{runId}");
        if (closed is null || !Claims.IsHeld(reclaimKey) || released.Count >= limit) {
          continue;
        }
        _ = Claims.ReleaseAsync(reclaimKey, cancellationToken);
        DeadLetteredTriggers.Remove(runId);
        var (tenant, entity) = ClosingEvents.TryGetValue(runId, out var closing) ? closing : (null, Guid.Empty);
        released.Add(new UnarmedClosedRun(saga, runId, closed.ClaimedAt, tenant, entity));
      }
    }
    return Task.FromResult<IReadOnlyList<UnarmedClosedRun>?>(released);
  }

  private void _record(IEvent eventData) {
    if (FailPublishing is { } failing && failing.IsInstanceOfType(eventData)) {
      throw new InvalidOperationException($"publishing {failing.Name} fails");
    }
    lock (_lock) {
      _published.Add(eventData);
      PublishedInTenant[eventData] = _tenant.Value;
    }
  }
}
