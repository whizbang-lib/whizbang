// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Whizbang.Generators.Contracts;
using Whizbang.Generators.Ledger;
using Whizbang.Generators.Shared.Utilities;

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
  private const string LOCKS_PROPERTY = "build_property.WhizbangContractLocks";
  private const string REASON_PROPERTY = "build_property.WhizbangRequireContractReason";
  private const string MODE_PROPERTY = "build_property.WhizbangLockContracts";
  internal const string PROJECT_FOLDER_PROPERTY = "build_property.ProjectDir";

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
    DiagnosticDescriptors.MessageContractLockModeUnknown,
    DiagnosticDescriptors.MessageContractLockContent,
    DiagnosticDescriptors.MessageMemberNotInEveryVersionNeedsDefault,
    DiagnosticDescriptors.MessageMemberVersionsInvalid,
    DiagnosticDescriptors.MessageMemberNameUsedTwice,
    DiagnosticDescriptors.InVersionsOutsideMessage,
    DiagnosticDescriptors.FormerNameUnreadable,
    DiagnosticDescriptors.FormerNameInvalid,
    DiagnosticDescriptors.MessageContractRemovedButThere,
  ];

  /// <summary>The property of a WHIZ223 that carries the file: its kind, path and text, the last two in base64url.</summary>
  public const string LOCK_PROPERTY = "whizbangLock";

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    // Generated messages are sent and stored like any other: a saga's events are.
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze | GeneratedCodeAnalysisFlags.ReportDiagnostics);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(static start => {
      if (ConfigurationUtilities.IsTurnedOff(start.Options.AnalyzerConfigOptionsProvider.GlobalOptions, LOCKS_PROPERTY)) {
        return;
      }
      var messages = new ConcurrentBag<INamedTypeSymbol>();
      var others = new ConcurrentBag<INamedTypeSymbol>();
      start.RegisterSymbolAction(symbol => {
        // A type that stands for another service's message has that sender's versions, which are not this project's to check.
        if (symbol.Symbol is INamedTypeSymbol type && !Representation.Is(type)) {
          (DeclaredContractReader.IsMessage(type) ? messages : others).Add(type);
        }
      }, SymbolKind.NamedType);
      start.RegisterCompilationEndAction(end => {
        FieldVersionCheck.ReportOutsideMessages(end, messages, others);
        _check(end, messages);
      });
    });
  }

  private static void _check(CompilationAnalysisContext context, IEnumerable<INamedTypeSymbol> messages) {
    var options = context.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
    var asked = options.TryGetValue(MODE_PROPERTY, out var value) ? value.Trim() : "";
    if (asked.Length > 0 && _modeOf(asked) is null) {
      context.ReportDiagnostic(Diagnostic.Create(DiagnosticDescriptors.MessageContractLockModeUnknown, Location.None, asked));
      return;
    }
    options.TryGetValue(PROJECT_FOLDER_PROPERTY, out var projectFolder);
    // Its own only: every library the project references brings its locks too.
    var files = context.Options.AdditionalFiles
      .Where(file => MessageContractPaths.IsOwnLockPath(file.Path, projectFolder) || MessageContractPaths.IsRemovalPath(file.Path) || PinnedTypeLedger.IsLedgerPath(file.Path))
      .Select(file => new KeyValuePair<string, string>(file.Path, file.GetText(context.CancellationToken)?.ToString() ?? ""))
      .ToList();
    var set = MessageContractLockSet.Read(files, path => MessageContractPaths.IsOwnLockPath(path, projectFolder));
    foreach (var unusable in set.Unusable) {
      context.ReportDiagnostic(DiagnosticOf(unusable));
    }
    if (set.Unusable.Count > 0) {
      return; // What the other locks say can't be trusted without it.
    }

    var ledger = files.Where(static f => PinnedTypeLedger.IsLedgerPath(f.Key)).Select(static f => PinnedTypeLedger.TryParse(f.Value)).FirstOrDefault();
    var formerNames = (ledger?.ToPinnedFormerNames() ?? []).ToLookup(static n => n.PinnedId, static n => n.FormerClrTypeName, StringComparer.OrdinalIgnoreCase);
    var types = messages.ToDictionary(TypeNameUtilities.BuildClrTypeName, StringComparer.Ordinal);
    var contracts = _contractsOf(context, types, formerNames, out var isWhole);

    var (identified, errors) = MessageContractIdentity.Resolve(contracts, set.Locks);
    foreach (var error in errors) {
      context.ReportDiagnostic(_diagnosticOf(error, types));
    }
    var requireReason = !ConfigurationUtilities.IsTurnedOff(options, REASON_PROPERTY);
    if (_modeOf(asked) is { } mode) {
      _lock(context, errors.Count > 0 || !isWhole ? new([], []) : MessageContractLockPlan.For(identified, set, mode, requireReason), types);
      return;
    }
    foreach (var finding in MessageContractCheck.Run(identified, set.Locks, requireReason, set.Removed)
        // A type whose message isn't known may be the one that seems gone.
        .Where(f => (errors.Count == 0 && isWhole) || f.Kind != ContractFindingKind.VersionGone)) {
      context.ReportDiagnostic(_diagnosticOf(finding, types));
    }
  }

  /// <summary>What every message declares, by name. Not whole when a message's field versions can't be right, which is reported.</summary>
  private static List<DeclaredContract> _contractsOf(
      CompilationAnalysisContext context, Dictionary<string, INamedTypeSymbol> types, ILookup<string, string> formerNames, out bool isWhole) {
    var contracts = new List<DeclaredContract>();
    isWhole = true;
    foreach (var type in types.OrderBy(static t => t.Key, StringComparer.Ordinal).Select(static t => t.Value)) {
      if (FieldVersionCheck.Read(context, type) is { } members) {
        contracts.AddRange(DeclaredContractReader.Read(type, members, context.Compilation, formerNames));
      } else {
        isWhole = false;
      }
    }
    return contracts;
  }

  /// <summary>The error for a lock file that can't be used.</summary>
  internal static Diagnostic DiagnosticOf(UnusableLock unusable) => Diagnostic.Create(
    DiagnosticDescriptors.MessageContractLockUnusable, Location.Create(unusable.Path, default, default), unusable.Path, _because(unusable.Problem));

  private static ContractLockMode? _modeOf(string asked) => asked.ToUpperInvariant() switch {
    "NEW" => ContractLockMode.New,
    "UPDATE" => ContractLockMode.Update,
    _ => null,
  };

  /// <summary>
  /// Hands the files of a lock command to the build, which writes them once the project has compiled without an error. An
  /// analyzer can't write a file, but it is the one place that sees every message, those other generators add included.
  /// </summary>
  private static void _lock(CompilationAnalysisContext context, MessageContractLockPlan plan, Dictionary<string, INamedTypeSymbol> types) {
    foreach (var refused in plan.Refused) {
      context.ReportDiagnostic(_diagnosticOf(refused, types));
    }
    foreach (var write in plan.Writes) {
      context.ReportDiagnostic(Diagnostic.Create(
        DiagnosticDescriptors.MessageContractLockContent, Location.None,
        ImmutableDictionary<string, string?>.Empty.Add(LOCK_PROPERTY, $"{write.Kind}.{_encoded(write.File)}.{_encoded(write.Content)}"),
        write.Message, _number(write.Version)));
    }
  }

  // Base64url: nothing in it needs escaping on the way through the compiler's log.
  private static string _encoded(string text) =>
    Convert.ToBase64String(Encoding.UTF8.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');

  private static Diagnostic _diagnosticOf(ContractIdentityError error, Dictionary<string, INamedTypeSymbol> types) {
    var type = types[error.Contract.Self.Type];
    var (rule, arguments) = error.Problem switch {
      ContractIdentityProblem.Loop => (DiagnosticDescriptors.MessageContractVersionLoop, Array.Empty<object?>()),
      ContractIdentityProblem.VersionClaimedTwice => (DiagnosticDescriptors.MessageContractVersionClaimedTwice,
        [error.Other, _number(error.Contract.Version), error.Contract.Key ?? error.Contract.Anchor!.Type]),
      ContractIdentityProblem.PinnedIdShared => (DiagnosticDescriptors.MessagePinnedIdShared, [error.Other]),
      ContractIdentityProblem.KeyChanged => (DiagnosticDescriptors.MessageContractKeyChanged, [error.Other]),
      _ => (DiagnosticDescriptors.MessagePinnedIdDiffersFromLock, [error.Other]),
    };
    return Diagnostic.Create(rule, LocationUtilities.FirstOrNone(type), [TypeNameUtilities.SimpleName(type), .. arguments]);
  }

  private static Diagnostic _diagnosticOf(ContractFinding finding, Dictionary<string, INamedTypeSymbol> types) {
    if (finding.Contract is null) {
      return finding.Kind switch {
        ContractFindingKind.NeverLocked => Diagnostic.Create(DiagnosticDescriptors.MessageContractsNeverLocked, Location.None, finding.Detail),
        ContractFindingKind.RemovedButThere => Diagnostic.Create(DiagnosticDescriptors.MessageContractRemovedButThere, Location.None, finding.Message, finding.Detail),
        _ => Diagnostic.Create(DiagnosticDescriptors.MessageContractVersionGone, Location.None, finding.Detail, _number(finding.Version), finding.Message),
      };
    }
    var type = types[finding.Contract.Self.Type];
    var rule = finding.Kind switch {
      ContractFindingKind.Changed => DiagnosticDescriptors.MessageContractChanged,
      ContractFindingKind.NotLocked => DiagnosticDescriptors.MessageContractVersionNotLocked,
      ContractFindingKind.VersionSkipped => DiagnosticDescriptors.MessageContractVersionSkipped,
      _ => DiagnosticDescriptors.MessageContractReasonMissing,
    };
    return Diagnostic.Create(
      rule, LocationUtilities.FirstOrNone(type), TypeNameUtilities.SimpleName(type), _number(finding.Version), finding.Message, finding.Detail);
  }

  private static string _number(int number) => number.ToString(CultureInfo.InvariantCulture);

  // What is wrong with a lock file that says more than that it isn't whole.
  private static readonly Dictionary<ContractLockProblem, string> _reasons = new() {
    [ContractLockProblem.Empty] = "it is empty. Restore it from Git.",
    [ContractLockProblem.Conflict] = "it still has a Git conflict. Keep the version that was merged first, give the other change the next version, and lock again.",
    [ContractLockProblem.NewerFormat] = "a newer version of Whizbang wrote it. Update the Whizbang packages in this project.",
    [ContractLockProblem.Edited] = "its content isn't what was locked. Restore it from Git: locks are written by the lock command, never by hand.",
    [ContractLockProblem.Misplaced] = "its name gives another version than its content. Restore it from Git.",
    [ContractLockProblem.Duplicate] = "another file already holds the same version of the same message. Keep the one that was merged first.",
  };

  private static string _because(ContractLockProblem problem) =>
    _reasons.TryGetValue(problem, out var reason) ? reason : "it isn't a whole lock file. Restore it from Git.";
}
