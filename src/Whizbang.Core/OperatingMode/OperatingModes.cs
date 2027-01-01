// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// The built-in operating modes (#2712). A mode is a named set of capability outcomes: code reads a capability
/// (<see cref="IOperatingState.Can"/>), never the mode name. Mode names compare without regard to case. A name that is
/// none of these is a custom mode: it starts from <see cref="ISOLATED"/>'s outcomes and loosens only through
/// configuration (<c>Whizbang:OperatingModes:&lt;Mode&gt;:Capabilities:&lt;capability&gt;</c>), so a misspelled mode
/// fails closed rather than open.
/// </summary>
/// <docs>operations/operating-mode/modes-and-capabilities</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeMatrixTests.cs</tests>
public static class OperatingModes {
  /// <summary>Everything is allowed: the instance runs as it always has. The default when nothing is configured.</summary>
  public const string NORMAL = "Normal";

  /// <summary>
  /// The instance runs fully inside its own bubble and nothing leaves it: a disaster-recovery drill, production data in
  /// a lower environment. Messaging runs only on a broker the environment fence has bound to this environment (and
  /// that is not a protected namespace); otherwise it is held. Schedules are held; external effects are suppressed.
  /// </summary>
  public const string ISOLATED = "Isolated";

  /// <summary>Maintenance: reads are served, new commands are refused, schedules are held, and messaging runs.</summary>
  public const string READ_ONLY = "ReadOnly";

  /// <summary>Reserved for a warm-standby region: every framework capability is held and commands are refused.</summary>
  public const string STANDBY = "Standby";

  /// <summary>
  /// The instance cannot reach its datastore (#2988): it pulls nothing from the transport, refuses new work and keeps
  /// probing. It enters and leaves this mode by itself; no configuration and no request can select it.
  /// </summary>
  /// <docs>operations/operating-mode/disconnected</docs>
  public const string DISCONNECTED = "Disconnected";

  /// <summary>The built-in modes, in their order of restriction (least first).</summary>
  public static IReadOnlyList<string> BuiltIn { get; } = [NORMAL, READ_ONLY, ISOLATED, DISCONNECTED, STANDBY];

  /// <summary>
  /// The built-in spelling of <paramref name="mode"/> when it names a built-in mode in any case; the trimmed name
  /// otherwise; <see cref="NORMAL"/> when it is null or blank (a missing setting means Normal).
  /// </summary>
  /// <param name="mode">A configured or requested mode name.</param>
  /// <returns>The canonical name.</returns>
  public static string Canonicalize(string? mode) {
    if (string.IsNullOrWhiteSpace(mode)) {
      return NORMAL;
    }
    var trimmed = mode.Trim();
    return BuiltIn.FirstOrDefault(builtIn => string.Equals(builtIn, trimmed, StringComparison.OrdinalIgnoreCase)) ?? trimmed;
  }

  /// <summary>
  /// How restrictive a mode is, for naming the effective mode when several sources impose one: Normal 0, ReadOnly 10,
  /// Isolated and every custom mode 20, Disconnected 25, Standby 30.
  /// </summary>
  /// <param name="mode">A canonical mode name.</param>
  /// <returns>The rank.</returns>
  public static int RankOf(string mode) => Canonicalize(mode) switch {
    NORMAL => 0,
    READ_ONLY => 10,
    DISCONNECTED => 25,
    STANDBY => 30,
    _ => 20,
  };
}
