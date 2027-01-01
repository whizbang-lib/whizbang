// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode;

/// <summary>One source's restriction, as reported.</summary>
/// <param name="Source">The source (Configuration, Runtime, Fence).</param>
/// <param name="Mode">The mode it imposes.</param>
/// <param name="Reason">Why.</param>
/// <param name="Actor">Who.</param>
/// <param name="Since">When.</param>
/// <docs>operations/operating-mode/observability#endpoint</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeObservabilityTests.cs:Report_StatesModeReasonSinceSourcesAndCapabilitiesAsync</tests>
public sealed record OperatingStateSourceReport(string Source, string Mode, string Reason, string Actor, DateTimeOffset Since);

/// <summary>
/// The operating state as a read-only report (#2712): what a banner, a gateway or an operator needs. It names the
/// capabilities a service has, so a surface that serves it decides who may read it.
/// </summary>
/// <param name="Mode">The effective mode.</param>
/// <param name="Reason">Why it holds.</param>
/// <param name="Since">When it last changed.</param>
/// <param name="Resolved">Whether the fence has run and the persisted state has been read.</param>
/// <param name="Sources">Every source's restriction.</param>
/// <param name="Capabilities">Every known capability's outcome.</param>
/// <param name="Fence">The fence's verdict; null when no fence runs or it has not run.</param>
/// <docs>operations/operating-mode/observability#endpoint</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeObservabilityTests.cs:Report_StatesModeReasonSinceSourcesAndCapabilitiesAsync</tests>
public sealed record OperatingStateReport(
    string Mode, string Reason, DateTimeOffset Since, bool Resolved,
    IReadOnlyList<OperatingStateSourceReport> Sources, IReadOnlyDictionary<string, string> Capabilities, string? Fence) {
  /// <summary>The report of <paramref name="state"/>.</summary>
  /// <param name="state">A snapshot of the operating state.</param>
  /// <returns>The report.</returns>
  public static OperatingStateReport Of(OperatingStateSnapshot state) {
    ArgumentNullException.ThrowIfNull(state);
    return new OperatingStateReport(
      state.Mode, state.Reason, state.Since, state.IsResolved,
      [.. state.Impositions.Select(i => new OperatingStateSourceReport(i.Source.ToString(), i.Mode, i.Reason, i.Actor, i.Since))],
      state.Outcomes().ToDictionary(o => o.Key, o => o.Value.ToString(), StringComparer.Ordinal),
      state.Fence?.Verdict.ToString());
  }
}
