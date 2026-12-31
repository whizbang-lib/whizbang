// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// The build check of message contract locking. Reads every message the project declares, finds which message and version
/// each is, and compares its shape with the locks in <c>.whizbang/contracts</c>. On by default: a project that has never
/// locked its messages gets one error that says how to (WHIZ212). <c>WhizbangContractLocks=false</c> turns the check off, and
/// <c>WhizbangRequireContractReason=false</c> only the rule that a version says why it exists.
/// </summary>
/// <docs>fundamentals/events/message-contract-locking</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/MessageContractAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public class MessageContractAnalyzer : DiagnosticAnalyzer {
  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [
    DiagnosticDescriptors.MessageContractChanged,
    DiagnosticDescriptors.MessageContractVersionNotLocked,
    DiagnosticDescriptors.MessageContractsNeverLocked,
    DiagnosticDescriptors.MessageContractVersionSkipped,
    DiagnosticDescriptors.MessageContractReasonMissing,
    DiagnosticDescriptors.MessageContractLockUnusable,
    DiagnosticDescriptors.MessageContractVersionLoop,
    DiagnosticDescriptors.MessageContractVersionClaimedTwice,
    DiagnosticDescriptors.MessagePinnedIdShared,
    DiagnosticDescriptors.MessageContractKeyChanged,
    DiagnosticDescriptors.MessagePinnedIdDiffersFromLock,
    DiagnosticDescriptors.MessageContractVersionGone,
  ];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
  }
}
