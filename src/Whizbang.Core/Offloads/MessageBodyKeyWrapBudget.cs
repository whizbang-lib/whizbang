// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Health;

namespace Whizbang.Core.Offloads;

/// <summary>SCAFFOLD</summary>
public sealed class MessageBodyKeyWrapBudget(MessageBodyOffloadOptions options) {
  /// <summary>SCAFFOLD</summary>
  public double WarningFraction { get; } = options.KeyWrapBudgetWarningFraction;

  /// <summary>SCAFFOLD</summary>
  public void RecordWrap(IMessageBodyKeyWrapper wrapper) => _ = wrapper;

  /// <summary>SCAFFOLD</summary>
  public IReadOnlyList<MessageBodyKeyWrapUsage> Snapshot() => [];
}

/// <summary>SCAFFOLD</summary>
public sealed record MessageBodyKeyWrapUsage(string WrapAlgorithm, string KeyId, long Wraps, long Limit);

/// <summary>SCAFFOLD</summary>
public sealed class MessageBodyKeyWrapBudgetHealthSource(MessageBodyKeyWrapBudget budget) : IWhizbangHealthSource {
  /// <inheritdoc />
  public string Component => "";

  /// <inheritdoc />
  public ValueTask<ComponentHealth> ReportAsync(CancellationToken cancellationToken) {
    _ = budget;
    return ValueTask.FromResult(new ComponentHealth(ComponentState.Operational));
  }
}
