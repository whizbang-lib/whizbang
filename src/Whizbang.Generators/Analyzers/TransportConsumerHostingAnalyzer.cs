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
/// Reports a registration that hosts the transport consumer worker outside <c>AddTransportConsumer</c> (#3144).
/// </summary>
/// <remarks>
/// <para>
/// <c>AddTransportConsumer</c> is the one registration that brings what the worker depends on: its resilience options,
/// the cascader and receptor invoker, the bound processing and batch options, the inbox channel, broker filtering and its
/// health check, the subscription health check and its readiness. A host that registers the worker itself
/// (<c>AddWhizbangWorker&lt;TransportConsumerWorker&gt;()</c>, <c>AddHostedService&lt;TransportConsumerWorker&gt;()</c>, or a
/// factory that builds one with <c>new</c>) fails container validation on the first of those it lacks, and a host that
/// registers just enough to get past validation runs without health, readiness or broker filtering.
/// </para>
/// <para>
/// An analyzer rather than a startup guard: every way of registering the worker names its type in the registration call,
/// as a type argument (explicit or inferred from a factory), a <c>new</c> in a factory, or a <c>typeof</c>, so the
/// compiler sees all of them, and the error arrives before anything runs. A guard could only see a factory's result
/// once it ran. Constructing the worker anywhere else (a test that drives it directly) is not a registration and is not
/// reported.
/// </para>
/// </remarks>
/// <docs>operations/diagnostics/whiz502</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/TransportConsumerHostingAnalyzerTests.cs</tests>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class TransportConsumerHostingAnalyzer : DiagnosticAnalyzer {
  private const string WORKER_METADATA_NAME = "Whizbang.Core.Workers.TransportConsumerWorker";
  private const string SERVICE_COLLECTION_METADATA_NAME = "Microsoft.Extensions.DependencyInjection.IServiceCollection";
  private const string SERVICE_DESCRIPTOR_METADATA_NAME = "Microsoft.Extensions.DependencyInjection.ServiceDescriptor";

  /// <inheritdoc/>
  public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
    [DiagnosticDescriptors.TransportConsumerHostedByHand];

  /// <inheritdoc/>
  public override void Initialize(AnalysisContext context) {
    context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
    context.EnableConcurrentExecution();
    context.RegisterCompilationStartAction(static start => {
      var worker = start.Compilation.GetTypeByMetadataName(WORKER_METADATA_NAME);
      var services = start.Compilation.GetTypeByMetadataName(SERVICE_COLLECTION_METADATA_NAME);
      var descriptor = start.Compilation.GetTypeByMetadataName(SERVICE_DESCRIPTOR_METADATA_NAME);
      // No worker to host, or this compilation declares it (its own AddTransportConsumer is the registration), or no
      // service collection to register it in.
      if (worker is null || worker.DeclaringSyntaxReferences.Length > 0 || services is null || descriptor is null) {
        return;
      }
      var rule = new Rule(worker, services, descriptor);
      start.RegisterOperationAction(rule.AnalyzeInvocation, OperationKind.Invocation);
    });
  }

  /// <summary>The symbols one compilation's rule compares against.</summary>
  private sealed class Rule(INamedTypeSymbol worker, INamedTypeSymbol services, INamedTypeSymbol descriptor) {
    public void AnalyzeInvocation(OperationAnalysisContext context) {
      var invocation = (IInvocationOperation)context.Operation;
      if (!_isRegistration(invocation)) {
        return;
      }
      // The innermost registration reports, so services.Add(ServiceDescriptor.Singleton<..., Worker>()) is one finding.
      if (invocation.Arguments.Any(a => a.Value.DescendantsAndSelf().OfType<IInvocationOperation>()
          .Any(inner => _isRegistration(inner) && _names(inner)))) {
        return;
      }
      if (!_names(invocation)) {
        return;
      }
      context.ReportDiagnostic(Diagnostic.Create(
        DiagnosticDescriptors.TransportConsumerHostedByHand,
        invocation.Syntax.GetLocation(),
        TypeNameUtilities.SimpleName(worker),
        invocation.TargetMethod.Name));
    }

    /// <summary>
    /// A call that adds to a service collection: an extension method on it, a method called on it (its own, or
    /// <c>ICollection&lt;ServiceDescriptor&gt;.Add</c>), or a descriptor factory.
    /// </summary>
    private bool _isRegistration(IInvocationOperation invocation) {
      if (_isServiceCollection(invocation.Instance?.Type)) {
        return true;
      }
      var target = invocation.TargetMethod.ReducedFrom ?? invocation.TargetMethod;
      return SymbolEqualityComparer.Default.Equals(target.ContainingType, descriptor)
        || (target.IsExtensionMethod && _isServiceCollection(target.Parameters[0].Type));
    }

    private bool _isServiceCollection(ITypeSymbol? type) =>
      type is not null
      && (SymbolEqualityComparer.Default.Equals(type, services)
        || type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, services)));

    /// <summary>Whether the registration names the worker: as a type argument, a <c>new</c>, or a <c>typeof</c>.</summary>
    private bool _names(IInvocationOperation invocation) =>
      invocation.TargetMethod.TypeArguments.Any(_isWorker)
      || invocation.Arguments.Any(a => a.Value.DescendantsAndSelf().Any(op => op switch {
        IObjectCreationOperation creation => _isWorker(creation.Type),
        ITypeOfOperation typeOf => _isWorker(typeOf.TypeOperand),
        _ => false,
      }));

    private bool _isWorker(ITypeSymbol? type) => SymbolEqualityComparer.Default.Equals(type, worker);
  }
}
