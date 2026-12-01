// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Diagnostics;

/// <summary>
/// A diagnostic Whizbang reports at run time, in a log line, rather than at build time. It takes its id from the same
/// registry as the build diagnostics (<c>diagnostic-ids.txt</c>), and the registry check reads every construction of
/// this type the way it reads a <c>DiagnosticDescriptor</c>, so a runtime id cannot collide with a build one.
/// </summary>
/// <param name="Id">The id, <c>WHIZ</c> and three digits.</param>
/// <param name="Title">One line saying what it reports.</param>
/// <docs>operations/operating-mode/observability</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeDiagnosticsTests.cs</tests>
public readonly record struct WhizbangRuntimeDiagnostic(string Id, string Title) {
  /// <summary>The id and title, for a log line: <c>WHIZ704: title</c>.</summary>
  /// <returns>The rendered diagnostic.</returns>
  public override string ToString() => Id + ": " + Title;
}
