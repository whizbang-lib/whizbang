// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.Extensions.Options;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Health;

/// <summary>
/// What the last dead letter recovery scan found waiting for a version this service doesn't have (#3375): the recovery worker
/// writes it, and the health source reads it, so a probe never asks the database.
/// </summary>
/// <docs>operations/dead-letter-queue/recovery#a-later-version-waits-for-the-build-that-has-it</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/WaitingForAVersionHealthSourceTests.cs</tests>
public sealed class WaitingForAVersionState {
  private MessagesWaitingForAVersion? _waiting;

  /// <summary>What waits, or null when nothing does or no scan ran yet.</summary>
  public MessagesWaitingForAVersion? Waiting {
    get => Volatile.Read(ref _waiting);
    set => Volatile.Write(ref _waiting, value);
  }
}

/// <summary>
/// The <c>"message-versions"</c> managed-resource health source (#3375): messages that wait for a version this service doesn't
/// have yet.
/// </summary>
/// <remarks>
/// Degraded, never faulted, and only once the oldest has waited longer than
/// <see cref="DeadLetterRecoveryOptions.WaitingForAVersionWarningMinutes"/>. Until then it is what a service deployed after its
/// senders has by design, and is only said in the detail.
/// </remarks>
/// <docs>operations/dead-letter-queue/recovery#a-later-version-waits-for-the-build-that-has-it</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Health/WaitingForAVersionHealthSourceTests.cs</tests>
public sealed class WaitingForAVersionHealthSource : IWhizbangHealthSource {
  private readonly WaitingForAVersionState _state;
  private readonly int _warningMinutes;
  private readonly TimeProvider _timeProvider;

  /// <summary>Creates the source over what the recovery worker found.</summary>
  /// <param name="state">What the last scan found.</param>
  /// <param name="options">The recovery options, with the time a message can wait.</param>
  /// <param name="timeProvider">The clock; the system's when null.</param>
  public WaitingForAVersionHealthSource(WaitingForAVersionState state, IOptions<DeadLetterRecoveryOptions> options, TimeProvider? timeProvider = null) {
    ArgumentNullException.ThrowIfNull(state);
    ArgumentNullException.ThrowIfNull(options);
    _state = state;
    _warningMinutes = options.Value.WaitingForAVersionWarningMinutes;
    _timeProvider = timeProvider ?? TimeProvider.System;
  }

  /// <inheritdoc />
  public string Component => "message-versions";

  /// <inheritdoc />
  public ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken) {
    if (_state.Waiting is not { } waiting) {
      return ValueTask.FromResult(new ComponentHealth(ComponentState.Operational));
    }
    var isLong = _warningMinutes > 0 && _timeProvider.GetUtcNow() - waiting.Oldest >= TimeSpan.FromMinutes(_warningMinutes);
    return ValueTask.FromResult(new ComponentHealth(
      isLong ? ComponentState.Degraded : ComponentState.Operational,
      string.Create(CultureInfo.InvariantCulture,
        $"{waiting.Count} message(s) wait for a version this service doesn't have, the oldest ({waiting.OldestMessage}) since "
        + $"{waiting.Oldest.UtcDateTime:u}. They are handled when a build of this service that has the version starts")));
  }
}
