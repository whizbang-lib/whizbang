// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode.Fleet;

/// <summary>
/// The fleet-state view kept in this process (#2713): what a service without a database registers. Its view holds what
/// this instance heard: its own events, and the events of the other services whose control-topic messages it received.
/// </summary>
/// <docs>operations/operating-mode/system-commands-and-events#fleet-state</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/Fleet/OperatingFleetStateTests.cs</tests>
public sealed class InMemoryOperatingFleetStore : IOperatingFleetStore {
  private readonly Lock _lock = new();
  private readonly Dictionary<(string Service, Guid Instance), OperatingFleetInstance> _instances = [];
  private readonly Dictionary<Guid, OperatingFleetRequest> _requests = [];

  /// <inheritdoc />
  public Task RecordAsync(IOperatingModeEvent operatingModeEvent, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(operatingModeEvent);
    lock (_lock) {
      switch (operatingModeEvent) {
        case OperatingModeChanged changed:
          _recordChanged(changed);
          break;
        case OperatingModeChangeRequested requested:
          // Every service reports the same request; an answer heard first keeps its place.
          _requests[requested.RequestId] = new OperatingFleetRequest(requested.RequestId, requested.FleetSequence,
            requested.TargetMode, requested.Services, _requests.GetValueOrDefault(requested.RequestId)?.Answers ?? []);
          break;
        case OperatingModeChangeRejected rejected:
          _answer(rejected.RequestId, new OperatingFleetAnswer(rejected.Service, rejected.Instance, Rejected: true));
          break;
        default:
          // A fence event changes nothing in the view.
          break;
      }
    }
    return Task.CompletedTask;
  }

  /// <inheritdoc />
  public Task<IReadOnlyList<OperatingFleetInstance>> ReadInstancesAsync(CancellationToken cancellationToken) {
    lock (_lock) {
      return Task.FromResult<IReadOnlyList<OperatingFleetInstance>>([.. _instances.Values
        .OrderBy(i => i.Service, StringComparer.OrdinalIgnoreCase).ThenBy(i => i.InstanceId)]);
    }
  }

  /// <inheritdoc />
  public Task<OperatingFleetRequest?> ReadRequestAsync(Guid requestId, CancellationToken cancellationToken) {
    lock (_lock) {
      return Task.FromResult(_requests.GetValueOrDefault(requestId));
    }
  }

  private void _recordChanged(OperatingModeChanged changed) {
    var key = (changed.Service.ToLowerInvariant(), changed.Instance);
    var existing = _instances.GetValueOrDefault(key);
    if (existing is null || existing.ReportedAt <= changed.OccurredAt) {
      var since = existing is not null && string.Equals(existing.Mode, changed.To, StringComparison.Ordinal) ? existing.Since : changed.OccurredAt;
      _instances[key] = new OperatingFleetInstance(changed.Service, changed.Instance, changed.To, changed.Source, since,
        changed.RequestId, Math.Max(changed.FleetSequence, existing?.FleetSequence ?? 0), changed.OccurredAt);
    }
    if (changed.RequestId is { } requestId) {
      _answer(requestId, new OperatingFleetAnswer(changed.Service, changed.Instance, Rejected: false));
    }
  }

  private void _answer(Guid requestId, OperatingFleetAnswer answer) {
    if (_requests.TryGetValue(requestId, out var request)) {
      if (!request.Answers.Contains(answer)) {
        _requests[requestId] = request with { Answers = [.. request.Answers, answer] };
      }
      return;
    }
    // An answer heard before its request: kept under an unknown request until the request is heard.
    _requests[requestId] = new OperatingFleetRequest(requestId, long.MaxValue, string.Empty, null, [answer]);
  }
}
