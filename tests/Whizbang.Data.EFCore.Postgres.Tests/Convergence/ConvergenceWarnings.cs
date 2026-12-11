// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;

namespace Whizbang.Data.EFCore.Postgres.Tests.Convergence;

/// <summary>
/// A warning the engine logs every cycle by design, and the reason it is not a loop without progress. An entry names the
/// logging category and a fragment of the message, and its reason must say why repeating is expected; the guard test keeps
/// every reason non-empty.
/// </summary>
/// <param name="Category">The logging category's simple name (the logger's type).</param>
/// <param name="Fragment">Text the message contains.</param>
/// <param name="Reason">Why the warning repeats without progress, and where the message says so.</param>
internal sealed record AllowedRepeatingWarning(string Category, string Fragment, string Reason);

/// <summary>
/// The repeated-warning detector (#3010, #3015): a warning (or worse) the engine logs in two or more cycles in which the pair
/// made no progress is a liveness finding, as a repeated write is: something is wrong, the engine says so, and it says so
/// again without anything changing. A warning repeated beside progress is not one: the work it warns about is moving. Two
/// lines are the same warning when they come from the same category and read the same once ids and numbers are masked, so
/// a counter that climbs each cycle is still one warning. Only the warnings in <see cref="Allowlist"/> are exempt, each
/// with the reason it repeats by design.
/// </summary>
internal static partial class ConvergenceWarnings {
  /// <summary>
  /// The warnings that repeat without progress by design. Empty: no warning the engine logs today says that repeating is
  /// expected, so every repetition is a finding until one is shown to be by design here, with its reason.
  /// </summary>
  public static IReadOnlyList<AllowedRepeatingWarning> Allowlist { get; } = [];

  /// <summary>One repeated warning: its category, the message as first logged, and the cycles it was logged in.</summary>
  internal sealed record Repeated(string Category, string Message, IReadOnlyList<int> Cycles) {
    /// <inheritdoc />
    public override string ToString() =>
      $"warned in {Cycles.Count} cycles without progress ({string.Join(", ", Cycles)}), {Category}: {Message}";
  }

  /// <summary>
  /// The warnings logged in two or more of <paramref name="cyclesWithoutProgress"/>, grouped by category and masked
  /// message, less those <paramref name="allowlist"/> exempts, in the order each was first logged.
  /// </summary>
  public static IReadOnlyList<Repeated> Find(
      IEnumerable<ConvergenceLogEntry> entries, IReadOnlySet<int> cyclesWithoutProgress, IReadOnlyList<AllowedRepeatingWarning> allowlist) =>
    [.. entries
      .Where(e => e.Level >= LogLevel.Warning && cyclesWithoutProgress.Contains(e.Cycle))
      .GroupBy(e => (Category: ShortCategory(e.Category), Key: Mask(e.Message)))
      .Select(g => new Repeated(g.Key.Category, g.First().Message, [.. g.Select(e => e.Cycle).Distinct().Order()]))
      .Where(r => r.Cycles.Count > 1
        && !allowlist.Any(a => a.Category == r.Category && r.Message.Contains(a.Fragment, StringComparison.Ordinal)))];

  /// <summary>A message with its ids and numbers masked, so two lines that differ only in them read the same.</summary>
  public static string Mask(string message) => _numbers().Replace(_guids().Replace(message, "<id>"), "<n>");

  /// <summary>A logging category's simple name: the part after its last dot.</summary>
  public static string ShortCategory(string category) => category[(category.LastIndexOf('.') + 1)..];

  [GeneratedRegex("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}")]
  private static partial Regex _guids();

  [GeneratedRegex("[0-9]+")]
  private static partial Regex _numbers();
}
