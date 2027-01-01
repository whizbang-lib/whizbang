// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Analyzers;

/// <summary>
/// Reports WHIZ902 (#2640) where a receptor's handler reads its own message's stream through a lens:
/// <c>GetByIdAsync</c> on any lens type, given the message's stream id (its [StreamId] property, a strongly typed one's
/// <c>Value</c>, or IHasStreamId's StreamId). The lens answers with the row as the perspective last wrote it, which can
/// miss the events the stream's earlier messages appended; the stream model folds them in.
/// </summary>
/// <remarks>
/// Only the handler itself is read (HandleAsync or Handle, whose first parameter is the message the receptor receives),
/// so a helper that is given the message is not judged: the analyzer reports what it can show, not what it suspects.
/// A receptor whose every <c>[FireAt]</c> stage runs after the perspectives have applied the event (PostPerspective,
/// PostAllPerspectives and PostLifecycle, detached or inline) is not reported (#2673): there the lens row already
/// holds the stream's latest events. A receptor without <c>[FireAt]</c> fires at its default stage, before them.
/// </remarks>
/// <docs>operations/diagnostics/whiz902</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/OwnStreamLensReadAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class OwnStreamLensReadAnalyzer : DiagnosticAnalyzer {
  private const string LENSES_NAMESPACE = "Whizbang.Core.Lenses";
  private const string GET_BY_ID = "GetByIdAsync";
  private const string FIRE_AT_ATTRIBUTE = "Whizbang.Core.Messaging.FireAtAttribute";

  // The stages that run once the perspectives have applied the event, where a lens read is current (#2673)
  private static readonly ImmutableHashSet<string> _stagesAfterThePerspectives = ImmutableHashSet.Create(
    "PostPerspectiveDetached", "PostPerspectiveInline",
    "PostAllPerspectivesDetached", "PostAllPerspectivesInline",
    "PostLifecycleDetached", "PostLifecycleInline");

  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [DiagnosticDescriptors.OwnStreamLensRead];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterOperationAction(_analyze, OperationKind.Invocation);
  }

  private static void _analyze(OperationAnalysisContext context) {
    var invocation = (IInvocationOperation)context.Operation;
    var target = invocation.TargetMethod;
    if (target.Name != GET_BY_ID || TypeNameUtilities.NamespaceName(TypeNameUtilities.NamespaceOf(target.ContainingType)) != LENSES_NAMESPACE) {
      return;
    }
    if (context.ContainingSymbol is not IMethodSymbol { Name: "HandleAsync" or "Handle", Parameters.Length: > 0 } handler) {
      return;
    }
    var message = handler.Parameters[0];
    var receptor = handler.ContainingType;
    if (!StreamModelShapes.ReceivedMessages(receptor).Contains(message.Type, SymbolEqualityComparer.Default)) {
      return;
    }
    if (_ownStreamId(invocation.Arguments[0].Value) is not { } streamId || _firesOnlyAfterThePerspectives(receptor)) {
      return;
    }
    var model = target.IsGenericMethod ? target.TypeArguments[0] : target.ContainingType.TypeArguments[0];
    context.ReportDiagnostic(Diagnostic.Create(
      DiagnosticDescriptors.OwnStreamLensRead,
      invocation.Syntax.GetLocation(),
      TypeNameUtilities.SimpleName(receptor),
      $"{TypeNameUtilities.SimpleName(message.Type)}.{streamId.Name}",
      TypeNameUtilities.SimpleName(model)));
  }

  /// <summary>
  /// True when the receptor declares <c>[FireAt]</c> and every stage it names runs after the perspectives have applied
  /// the event. No <c>[FireAt]</c> means the default stage, and a stage that names no member is not shown to be after.
  /// </summary>
  private static bool _firesOnlyAfterThePerspectives(INamedTypeSymbol receptor) {
    var stages = receptor.GetAttributes()
      .Where(attribute => TypeNameUtilities.IsNamed(attribute.AttributeClass, FIRE_AT_ATTRIBUTE))
      .Select(attribute => AttributeUtilities.FirstArgumentEnumMember(attribute)?.Name)
      .ToList();
    return stages.Count > 0 && stages.TrueForAll(stage => stage is not null && _stagesAfterThePerspectives.Contains(stage));
  }

  /// <summary>
  /// The message's stream id property <paramref name="argument"/> reads, directly or through a strongly typed id's
  /// <c>Value</c>; null for any other argument.
  /// </summary>
  /// <remarks>
  /// A handler's parameters are the message and its cancellation token, and a token has no stream id, so a stream id read
  /// off a parameter is read off the message.
  /// </remarks>
  private static IPropertySymbol? _ownStreamId(IOperation argument) {
    if (argument is IPropertyReferenceOperation { Property.Name: "Value", Instance: IPropertyReferenceOperation typedId }) {
      argument = typedId;
    }
    return argument is IPropertyReferenceOperation { Instance: IParameterReferenceOperation } read
      && StreamModelShapes.IsStreamId(read.Property)
        ? read.Property
        : null;
  }
}
