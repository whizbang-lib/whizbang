// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Whizbang.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The generated receptor registry names types only through the shared helpers (#2652): a consumer whose build turns
/// on the banned-API analyzer with the framework's list compiles it clean, and a nested and a generic message both
/// resolve through it, compiled in and registered at run time, by every name form the runtime compares.
/// </summary>
public class ReceptorRegistryTypeNameTests {
  private const string CONSUMER_SOURCE = """
    using System.Threading;
    using System.Threading.Tasks;
    using Whizbang.Core;

    namespace Consumer.Orders;

    public record Order(int Id);
    public record Wrapped<T>(T Value) : IEvent;

    public static class Contracts {
      public record Placed : IEvent;

      public sealed class PlacedReceptor : IReceptor<Placed> {
        public ValueTask HandleAsync(Placed message, CancellationToken ct = default) => ValueTask.CompletedTask;
      }
    }

    public sealed class WrappedOrderReceptor : IReceptor<Wrapped<Order>> {
      public ValueTask HandleAsync(Wrapped<Order> message, CancellationToken ct = default) => ValueTask.CompletedTask;
    }
    """;

  private const string REGISTRY_FILE = "ReceptorRegistry.g.cs";

  [Test]
  [RequiresAssemblyFiles()]
  public async Task GeneratedRegistry_ReferencesNoBannedApi_SoAConsumerWithTheBannedApiAnalyzerCompilesItAsync() {
    var output = _compileWithRegistry("Consumer.Orders");
    var tree = output.SyntaxTrees[^1];
    var model = output.GetSemanticModel(tree);
    var banned = _bannedSymbolIds();

    var root = await tree.GetRootAsync();
    var uses = root.DescendantNodes()
      .Where(node => node is SimpleNameSyntax)
      .Select(node => (node, model.GetSymbolInfo(node).Symbol))
      .Where(x => x.Symbol is not null)
      .Select(x => (x.node, Id: x.Symbol!.OriginalDefinition.GetDocumentationCommentId()))
      .Where(x => x.Id is not null && banned.Contains(x.Id))
      .Select(x => $"line {x.node.GetLocation().GetLineSpan().StartLinePosition.Line + 1}: {x.Id}")
      .ToList();

    await Assert.That(banned).Contains("P:System.Type.FullName");
    await Assert.That(uses).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task GeneratedRegistry_NestedAndGenericMessages_ResolveTheirCompiledReceptorsAsync() {
    var (registry, assembly) = _loadRegistry();
    var placed = assembly.GetType("Consumer.Orders.Contracts+Placed", throwOnError: true)!;
    var wrappedOrder = assembly.GetType("Consumer.Orders.Wrapped`1", throwOnError: true)!
      .MakeGenericType(assembly.GetType("Consumer.Orders.Order", throwOnError: true)!);

    var forPlaced = registry.GetReceptorsFor(placed, LifecycleStage.LocalImmediateInline);
    var forWrapped = registry.GetReceptorsFor(wrappedOrder, LifecycleStage.LocalImmediateInline);

    await Assert.That(forPlaced.Count).IsEqualTo(1);
    await Assert.That(forPlaced[0].MessageType).IsEqualTo(placed);
    await Assert.That(forWrapped.Count).IsEqualTo(1);
    await Assert.That(forWrapped[0].MessageType).IsEqualTo(wrappedOrder);
  }

  [Test]
  [RequiresAssemblyFiles()]
  [Arguments("Consumer.Orders.Contracts+Placed", "Consumer.Orders.Contracts+PlacedReceptor")]
  [Arguments("Consumer.Orders.Wrapped`1[[Consumer.Orders.Order]]", "Consumer.Orders.WrappedOrderReceptor")]
  public async Task GeneratedRegistry_RuntimeRegistration_MatchesEveryNameFormTheRuntimeComparesAsync(string messageTypeName, string receptorTypeName) {
    var (registry, assembly) = _loadRegistry();
    var messageType = _resolve(assembly, messageTypeName);
    var receptor = Activator.CreateInstance(assembly.GetType(receptorTypeName, throwOnError: true)!)!;
    _register(registry, messageType, receptor, LifecycleStage.PostInboxDetached);

    var wire = TypeNameFormatter.Format(messageType);
    var clr = TypeNameFormatter.FormatClrTypeName(messageType);
#pragma warning disable RS0030 // The versioned form is the one the live inbox gate passes; the test feeds it in on purpose
    var versioned = TypeNameFormatter.AssemblyQualifiedName(messageType);
#pragma warning restore RS0030

    // The consumer and inbox gates: the wire form, the versioned assembly-qualified form, and the bare CLR form.
    await Assert.That(registry.HasRuntimeConsumerFor(wire)).IsTrue();
    await Assert.That(registry.HasRuntimeConsumerFor(versioned)).IsTrue();
    await Assert.That(registry.HasRuntimeConsumerFor(clr)).IsTrue();
    await Assert.That(registry.HasRuntimeConsumerFor(wire + "X")).IsFalse();

    // The receive gate compares as the compile-time consumer query does: through its normalizer, so the CLR form
    // and the generator's display form of a nested type ('.') name the same type.
    await Assert.That(registry.HasAnyRuntimeReceptors(wire)).IsTrue();
    await Assert.That(registry.HasAnyRuntimeReceptors(versioned)).IsTrue();
    await Assert.That(registry.HasAnyRuntimeReceptors(WhizbangReceptorRegistryQuery.NormalizeTypeName(wire))).IsTrue();
    await Assert.That(registry.HasAnyRuntimeReceptors("Consumer.Orders.Other")).IsFalse();

    // The runtime receptor's id keeps its shape: the receptor's CLR name and the stage.
    var info = registry.GetReceptorsFor(messageType, LifecycleStage.PostInboxDetached).Single(i => i.RuntimeInstance == receptor);
    await Assert.That(info.ReceptorId).IsEqualTo($"runtime_{TypeNameFormatter.FormatClrTypeName(receptor.GetType())}_PostInboxDetached");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task GeneratedRegistry_NoRuntimeRegistrations_HasNoRuntimeConsumerAsync() {
    var (registry, _) = _loadRegistry();
    await Assert.That(registry.HasRuntimeConsumerFor("Consumer.Orders.Contracts+Placed, Consumer.Orders")).IsFalse();
    await Assert.That(registry.HasAnyRuntimeReceptors("Consumer.Orders.Contracts+Placed, Consumer.Orders")).IsFalse();
    await Assert.That(registry.HasRuntimeConsumerFor("")).IsFalse();
    await Assert.That(registry.HasAnyRuntimeReceptors("")).IsFalse();
  }

  // ---- helpers ---------------------------------------------------------------------------------------------------

  // The P:, M: and T: ids in the repository's BannedSymbols.txt, the list production projects build with.
  private static HashSet<string> _bannedSymbolIds() {
    var dir = new DirectoryInfo(AppContext.BaseDirectory);
    while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "BannedSymbols.txt"))) {
      dir = dir.Parent;
    }
    if (dir is null) {
      throw new InvalidOperationException("BannedSymbols.txt not found above " + AppContext.BaseDirectory);
    }
    return [.. File.ReadAllLines(Path.Combine(dir.FullName, "BannedSymbols.txt"))
      .Select(line => line.Split(';')[0].Trim())
      .Where(id => id.Length > 2 && id[1] == ':' && !id.StartsWith('#'))];
  }

  // The consumer and the one generated file under test, the registry: the generator's other outputs need its sibling
  // generators, which this test is not about.
  [RequiresAssemblyFiles()]
  private static Microsoft.CodeAnalysis.CSharp.CSharpCompilation _compileWithRegistry(string assemblyName) {
    var result = GeneratorTestHelper.RunGenerator<ReceptorDiscoveryGenerator>(CONSUMER_SOURCE);
    var registry = GeneratorTestHelper.GetRequiredGeneratedSource(result, REGISTRY_FILE);
    return GeneratorTestHelper.CreateCompilationWithFullReferences(assemblyName, CONSUMER_SOURCE, registry);
  }

  [RequiresAssemblyFiles()]
  private static (IReceptorRegistry Registry, System.Reflection.Assembly Assembly) _loadRegistry() {
    var output = _compileWithRegistry("Consumer.Orders" + Guid.CreateVersion7().ToString("N"));
    using var image = new MemoryStream();
    var emitted = output.Emit(image);
    if (!emitted.Success) {
      throw new InvalidOperationException("The consumer does not compile: "
        + string.Join(Environment.NewLine, emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
    }
    var assembly = System.Reflection.Assembly.Load(image.ToArray());
    var registryType = assembly.GetTypes().Single(t => t.Name == "GeneratedReceptorRegistry");
    return ((IReceptorRegistry)Activator.CreateInstance(registryType)!, assembly);
  }

  // "Ns.Generic`1[[Ns.Arg]]" closes the generic over the argument from the same assembly.
  private static Type _resolve(System.Reflection.Assembly assembly, string name) {
    var open = name.IndexOf("[[", StringComparison.Ordinal);
    if (open < 0) {
      return assembly.GetType(name, throwOnError: true)!;
    }
    var generic = assembly.GetType(name[..open], throwOnError: true)!;
    var argument = assembly.GetType(name[(open + 2)..^2], throwOnError: true)!;
    return generic.MakeGenericType(argument);
  }

  // IReceptorRegistry.Register<TMessage>(IReceptor<TMessage>, LifecycleStage), closed over the loaded message type.
  private static void _register(IReceptorRegistry registry, Type messageType, object receptor, LifecycleStage stage) {
    var register = typeof(IReceptorRegistry).GetMethods()
      .Single(m => m.Name == nameof(IReceptorRegistry.Register) && m.GetGenericArguments().Length == 1);
    register.MakeGenericMethod(messageType).Invoke(registry, [receptor, stage]);
  }
}
