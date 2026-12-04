// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.Globalization;
using Whizbang.Core.Health;

namespace Whizbang.Core.Offloads;

/// <summary>
/// Counts the data keys each key encryption key has wrapped in this process, against the key's
/// <see cref="IMessageBodyKeyWrapper.WrapLimit"/> (#2792). A local AES-GCM key wraps with random 96-bit nonces, and NIST
/// SP 800-38D caps that at 2^32 wraps per key; nothing else would tell an operator the key is due for rotation.
/// </summary>
/// <remarks>
/// <para>
/// The count is this process's since it started: every replica counts its own wraps, and a restart starts again from
/// zero. The fleet's total is therefore larger, which is why the health warning fires at a small fraction of the limit
/// (<see cref="MessageBodyOffloadOptions.KeyWrapBudgetWarningFraction"/>, 1/64 by default) and why the documented
/// rotation interval, not this count, is the control: rotate a key encryption key well before the fleet seals 2^31
/// bodies under it.
/// </para>
/// <para>
/// Registered once by the offload and cipher registrations; every built-in cipher they create counts into it. One
/// increment per seal or re-wrap, lock-free, no allocation after a key's first wrap.
/// </para>
/// </remarks>
/// <param name="options">The offload options; the warning fraction is read once.</param>
/// <docs>fundamentals/security/cryptography#wrap-budget</docs>
/// <tests>tests/Whizbang.Core.Tests/Offloads/MessageBodyKeyringTests.cs</tests>
public sealed class MessageBodyKeyWrapBudget(MessageBodyOffloadOptions options) {
  private readonly ConcurrentDictionary<(string WrapAlgorithm, string KeyId), Counter> _counters = new();

  /// <summary>The fraction of a key's limit one process may use before the health warning fires.</summary>
  public double WarningFraction { get; } = options.KeyWrapBudgetWarningFraction;

  /// <summary>Counts one wrap under the wrapper's current key; a wrapper with no limit is not counted.</summary>
  /// <param name="wrapper">The wrapper that wrapped the data key.</param>
  public void RecordWrap(IMessageBodyKeyWrapper wrapper) {
    ArgumentNullException.ThrowIfNull(wrapper);
    if (wrapper.WrapLimit is not { } limit) {
      return;
    }
    var counter = _counters.GetOrAdd((wrapper.WrapAlgorithm, wrapper.KeyId), static (_, l) => new Counter(l), limit);
    Interlocked.Increment(ref counter.Wraps);
  }

  /// <summary>Each counted key with its wraps so far and its limit.</summary>
  public IReadOnlyList<MessageBodyKeyWrapUsage> Snapshot() =>
    [.. _counters.Select(static entry => new MessageBodyKeyWrapUsage(
      entry.Key.WrapAlgorithm, entry.Key.KeyId, Interlocked.Read(ref entry.Value.Wraps), entry.Value.Limit))];

  private sealed class Counter(long limit) {
    public long Wraps;
    public long Limit { get; } = limit;
  }
}

/// <summary>One key encryption key's wraps in this process, against its limit.</summary>
/// <param name="WrapAlgorithm">The wrap scheme.</param>
/// <param name="KeyId">The key's id, as claims record it.</param>
/// <param name="Wraps">Data keys this process has wrapped under the key since it started.</param>
/// <param name="Limit">The most wraps the key may make (<see cref="IMessageBodyKeyWrapper.WrapLimit"/>).</param>
/// <docs>fundamentals/security/cryptography#wrap-budget</docs>
public sealed record MessageBodyKeyWrapUsage(string WrapAlgorithm, string KeyId, long Wraps, long Limit);

/// <summary>
/// Reports the <c>"offload-key-budget"</c> component as <see cref="ComponentState.Degraded"/>, never faulted (bodies
/// still seal), once any key encryption key has wrapped
/// <see cref="MessageBodyOffloadOptions.KeyWrapBudgetWarningFraction"/> of its limit in this process: the signal to
/// rotate it.
/// </summary>
/// <param name="budget">The shared wrap counts.</param>
/// <docs>fundamentals/security/cryptography#wrap-budget</docs>
/// <tests>tests/Whizbang.Core.Tests/Offloads/MessageBodyKeyringTests.cs:Health_BelowTheWarningFraction_IsOperational_AtIt_DegradedNamingTheKeyAsync</tests>
public sealed class MessageBodyKeyWrapBudgetHealthSource(MessageBodyKeyWrapBudget budget) : IWhizbangHealthSource {
  /// <inheritdoc />
  public string Component => "offload-key-budget";

  /// <inheritdoc />
  public ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken) {
    var due = budget.Snapshot().Where(usage => usage.Wraps >= usage.Limit * budget.WarningFraction).ToList();
    if (due.Count == 0) {
      return ValueTask.FromResult(new ComponentHealth(ComponentState.Operational));
    }
    var detail = "rotate the key encryption key: "
      + string.Join("; ", due.Select(static usage => string.Create(CultureInfo.InvariantCulture,
          $"'{usage.KeyId}' ({usage.WrapAlgorithm}) has wrapped {usage.Wraps} data keys in this process, of a limit of {usage.Limit} across every process that seals under it")));
    return ValueTask.FromResult(new ComponentHealth(ComponentState.Degraded, detail));
  }
}
