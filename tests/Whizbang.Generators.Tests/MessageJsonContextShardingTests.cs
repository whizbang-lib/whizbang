// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Text;
using Microsoft.CodeAnalysis;

namespace Whizbang.Generators.Tests;

/// <summary>
/// #2856: the runtime allows at most 65,535 methods in one type, and a type over that fails to load:
/// <c>Assembly.GetTypes()</c> throws <see cref="TypeLoadException"/> ("contains more methods than the current
/// implementation allows") and the whole assembly is unusable. The generated JSON context used to put the metadata of
/// every message type, and of every <c>MessageEnvelope&lt;T&gt;</c>, into the one class <c>MessageJsonContext</c>, so
/// all of their non-capturing lambdas (property getters and setters, <c>ShouldSerialize</c>, object creators) landed in
/// that class's single compiler-generated <c>&lt;&gt;c</c> class, and a large contracts assembly crossed the limit.
/// </summary>
/// <remarks>
/// The fixture is a synthetic contracts assembly large enough that the old shape puts more than 65,535 methods into
/// one lambda class: 330 commands of 100 settable properties each is about 230 lambdas per command (a getter and a
/// setter per property, its creator, and about 25 for its envelope), about 75,000 in all. The assembly is generated,
/// compiled, emitted and loaded once and shared by the tests below, which take about 40 seconds together on a build server.
/// </remarks>
/// <code-under-test>src/Whizbang.Generators/MessageJsonContextGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators/Templates/Snippets/JsonContextSnippets.cs</code-under-test>
[Category("SourceGenerators")]
[Category("JsonSerialization")]
public class MessageJsonContextShardingTests {
  /// <summary>The runtime's limit on the methods of one type.</summary>
  private const int RUNTIME_METHOD_LIMIT = 65_535;

  /// <summary>
  /// The most methods any generated type may hold: an eighth of the runtime's limit, so no consumer's contracts can
  /// bring a generated type near it, however many message types it declares.
  /// </summary>
  private const int MAX_METHODS_PER_GENERATED_TYPE = 8_192;

  /// <summary>
  /// The most methods the context class itself may hold. Its own members are fixed (resolver entry points, helpers,
  /// the shard fields' users); the metadata of each type lives in the shards, so this does not grow with the type count.
  /// </summary>
  private const int MAX_CONTEXT_METHODS = 64;

  private const int COMMAND_COUNT = 330;
  private const int PROPERTIES_PER_COMMAND = 100;

  private static readonly Lazy<GeneratedImage> _image = new(_build, LazyThreadSafetyMode.ExecutionAndPublication);

  /// <summary>
  /// The assembly the generated context is compiled into loads: <c>GetTypes()</c>, the call that threw for a large
  /// contracts assembly, returns every type, the generated context among them.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task AContractsAssemblyBeyondTheOldLimit_LoadsAndListsItsTypesAsync() {
    var image = _image.Value;
    var context = new AssemblyLoadContext("MessageJsonContextSharding", isCollectible: true);
    try {
      var assembly = context.LoadFromStream(new MemoryStream(image.Bytes));

      var types = assembly.GetTypes();

      await Assert.That(types.Any(static t => t.FullName == "ShardingContracts.Generated.MessageJsonContext")).IsTrue()
        .Because("the generated context is in the assembly and loads with it");
    } finally {
      context.Unload();
    }
  }

  /// <summary>
  /// The shards are marked compiler-generated, as their lambda and closure classes are, so code that attributes a
  /// method to the type a developer wrote, by walking out of compiler-generated types, still attributes every factory
  /// and lambda to the context, as it did when they all lived in the context itself. A consumer's architecture test
  /// that exempts the serialization context from a rule finds them the same way.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task EveryTypeNestedInTheContext_WalksOutThroughCompilerGeneratedTypesToTheContextAsync() {
    var image = _image.Value;
    var context = new AssemblyLoadContext("MessageJsonContextShardingOwner", isCollectible: true);
    try {
      var assembly = context.LoadFromStream(new MemoryStream(image.Bytes));

      var owners = assembly.GetTypes()
        .Where(static t => t.FullName!.StartsWith("ShardingContracts.Generated.MessageJsonContext+", StringComparison.Ordinal))
        .Select(static t => _outermostWritten(t).FullName!)
        .Distinct()
        .ToList();

      await Assert.That(owners).IsEquivalentTo(["ShardingContracts.Generated.MessageJsonContext"])
        .Because("every shard and lambda class nested in the context is compiler-generated, so it belongs to the context");
    } finally {
      context.Unload();
    }
  }

  /// <summary>
  /// No generated type, compiler-generated lambda and closure classes included, comes near the runtime's per-type
  /// method limit, and the fixture is large enough that the old single-class shape did.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task EveryGeneratedType_StaysFarBelowThePerTypeMethodLimitAsync() {
    var image = _image.Value;

    await Assert.That(image.TotalLambdaClassMethods).IsGreaterThan(RUNTIME_METHOD_LIMIT)
      .Because("the fixture must hold more lambdas than one type can, or it proves nothing about sharding");

    var largest = image.MethodsPerType.MaxBy(static pair => pair.Value);
    await Assert.That(largest.Value).IsLessThanOrEqualTo(MAX_METHODS_PER_GENERATED_TYPE)
      .Because($"{largest.Key} holds {largest.Value} methods; every generated type must stay far below {RUNTIME_METHOD_LIMIT}");
  }

  /// <summary>
  /// The context class's own method count does not grow with the number of message types: the factories of each type
  /// live in the shards, and the context dispatches to them.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task TheContextClass_HoldsAFixedNumberOfMethods_NotOnePerTypeAsync() {
    var image = _image.Value;

    var contextMethods = image.MethodsPerType["ShardingContracts.Generated.MessageJsonContext"];

    await Assert.That(contextMethods).IsLessThanOrEqualTo(MAX_CONTEXT_METHODS)
      .Because($"the context holds {contextMethods} methods for {COMMAND_COUNT} commands; each type's factories belong in a shard");
  }

  // ------------------------------------------------------------------------------------------

  /// <summary>The type a developer wrote that <paramref name="type"/> belongs to: out through compiler-generated types.</summary>
  private static Type _outermostWritten(Type type) {
    while (type.DeclaringType is not null
           && type.IsDefined(typeof(System.Runtime.CompilerServices.CompilerGeneratedAttribute), inherit: false)) {
      type = type.DeclaringType;
    }
    return type;
  }

  private sealed record GeneratedImage(byte[] Bytes, Dictionary<string, int> MethodsPerType, int TotalLambdaClassMethods);

  [RequiresAssemblyFiles]
  private static GeneratedImage _build() {
    // The JSON context references the WhizbangId context its sibling generator emits, so both run.
    var (_, output) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
        [new MessageJsonContextGenerator(), new WhizbangIdGenerator()], _contractsSource(), assemblyName: "ShardingContracts");
    using var stream = new MemoryStream();
    var emitted = output.Emit(stream);
    if (!emitted.Success) {
      throw new InvalidOperationException(
        "The generated context does not compile: "
        + string.Join(Environment.NewLine, emitted.Diagnostics.Where(static d => d.Severity == DiagnosticSeverity.Error).Take(20)));
    }
    var bytes = stream.ToArray();
    var (perType, lambdaClassMethods) = _countMethods(bytes);
    return new GeneratedImage(bytes, perType, lambdaClassMethods);
  }

  /// <summary>
  /// The methods each type defines, read from the image's metadata rather than by loading it (which is what fails),
  /// keyed by the type's full name with <c>+</c> before a nested type's name; and the methods of every compiler-generated
  /// lambda class (<c>&lt;&gt;c</c>) in all.
  /// </summary>
  private static (Dictionary<string, int> PerType, int LambdaClassMethods) _countMethods(byte[] bytes) {
    using var pe = new PEReader(new MemoryStream(bytes));
    var reader = pe.GetMetadataReader();
    var perType = new Dictionary<string, int>(StringComparer.Ordinal);
    var lambdaClassMethods = 0;
    foreach (var handle in reader.TypeDefinitions) {
      var type = reader.GetTypeDefinition(handle);
      var count = type.GetMethods().Count;
      var name = _fullName(reader, type);
      perType[name] = count;
      if (reader.GetString(type.Name) == "<>c") {
        lambdaClassMethods += count;
      }
    }
    return (perType, lambdaClassMethods);
  }

  private static string _fullName(MetadataReader reader, TypeDefinition type) {
    var name = reader.GetString(type.Name);
    var declaring = type.GetDeclaringType();
    if (!declaring.IsNil) {
      return _fullName(reader, reader.GetTypeDefinition(declaring)) + "+" + name;
    }
    var ns = reader.GetString(type.Namespace);
    return ns.Length == 0 ? name : ns + "." + name;
  }

  private static string _contractsSource() {
    var source = new StringBuilder();
    source.AppendLine("using Whizbang.Core;");
    source.AppendLine("namespace ShardingContracts;");
    for (var command = 0; command < COMMAND_COUNT; command++) {
      source.Append("public class Command").Append(command).AppendLine(" : ICommand {");
      for (var property = 0; property < PROPERTIES_PER_COMMAND; property++) {
        source.Append("  public string P").Append(property).AppendLine(" { get; set; } = \"\";");
      }
      source.AppendLine("}");
    }
    return source.ToString();
  }
}
