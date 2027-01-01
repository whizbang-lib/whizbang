// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Diagnostics;

namespace Whizbang.Core.OperatingMode;

/// <summary>The runtime diagnostics the operating state reports (#2712).</summary>
/// <docs>operations/operating-mode/observability</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeDiagnosticsTests.cs</tests>
public static class OperatingModeDiagnostics {
  /// <summary>The database runs somewhere other than where it was bound: a restored or moved copy.</summary>
  public static readonly WhizbangRuntimeDiagnostic RestoredCopy =
    new("WHIZ704", "Database restored or moved: the environment fence forced the instance to Isolated");

  /// <summary>The broker carries another environment's marker.</summary>
  public static readonly WhizbangRuntimeDiagnostic ForeignBroker =
    new("WHIZ705", "Broker owned by another environment: the environment fence holds all messaging");

  /// <summary>The configured broker namespace is protected for another environment, or this is a restored copy.</summary>
  public static readonly WhizbangRuntimeDiagnostic ProtectedNamespaceRefused =
    new("WHIZ706", "Protected broker namespace: it belongs to another environment, so the transport does not connect");

  /// <summary>A mode names no mode, names the reserved Standby, or would drop outbox rows.</summary>
  public static readonly WhizbangRuntimeDiagnostic UnknownMode =
    new("WHIZ707", "Unknown or reserved operating mode");

  /// <summary>Code checked a capability nobody declared.</summary>
  public static readonly WhizbangRuntimeDiagnostic UndeclaredCapability =
    new("WHIZ708", "Undeclared operating capability");

  /// <summary>A request tried to loosen past a source it does not own.</summary>
  public static readonly WhizbangRuntimeDiagnostic LoosenRefused =
    new("WHIZ709", "Operating mode request refused: it would loosen past a source it does not own");

  /// <summary>Whizbang:EnvironmentFence:RebindEnvironment is still set after it was used.</summary>
  public static readonly WhizbangRuntimeDiagnostic RebindLeftSet =
    new("WHIZ710", "RebindEnvironment is still set: remove it");

  /// <summary>
  /// A copy restored between two Whizbang:EnvironmentFence:AutoRebindFrom environments was not rebound, because it runs
  /// on its source's broker or on a broker whose marker cannot be read.
  /// </summary>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceAutoRebindTests.cs:CopyOnItsSourcesBroker_StaysIsolated_LeavesTheMarker_AndSaysWhyAsync</tests>
  public static readonly WhizbangRuntimeDiagnostic AutoRebindSkipped =
    new("WHIZ712", "Restored copy not rebound automatically: it shares its source's broker");

  /// <summary>The instance has not reached its datastore for the whole fault window and refuses work (#2988).</summary>
  public static readonly WhizbangRuntimeDiagnostic DatastoreDisconnected =
    new("WHIZ714", "Datastore unreachable: the instance is disconnected");

  /// <summary>The diagnostic for a fence verdict that isolates, or null for one that does not.</summary>
  /// <param name="verdict">The verdict.</param>
  /// <returns>The diagnostic, or null.</returns>
  public static WhizbangRuntimeDiagnostic? For(EnvironmentFenceVerdict verdict) => verdict switch {
    EnvironmentFenceVerdict.RestoredCopy => RestoredCopy,
    EnvironmentFenceVerdict.ForeignBroker => ForeignBroker,
    _ => null,
  };

  /// <summary>A one-line account of a fence result: the diagnostic, what was recorded and where the instance runs now.</summary>
  /// <param name="result">The fence's result.</param>
  /// <returns>The description.</returns>
  public static string Describe(EnvironmentFenceResult result) {
    ArgumentNullException.ThrowIfNull(result);
    var recorded = result.Recorded.Identity;
    var current = result.Current;
    var head = For(result.Verdict)?.ToString() ?? "Environment fence: " + result.Verdict;
    return head + ". Recorded binding " + result.Recorded.BindingId + " at database '" + recorded.DatabaseName + "' on '"
      + recorded.DatabaseHost + "' (environment '" + recorded.EnvironmentId + "'); running at database '"
      + current.DatabaseName + "' on '" + current.DatabaseHost + "' (environment '" + current.EnvironmentId
      + "'), broker '" + current.BrokerNamespace + "' (marker: " + (result.Broker?.ToString() ?? "not checked")
      + "). Leaving it takes an audited RebindEnvironment.";
  }
}
