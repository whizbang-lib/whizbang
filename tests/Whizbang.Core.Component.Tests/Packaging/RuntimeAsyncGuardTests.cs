// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Tests.SourceGuards;

namespace Whizbang.Core.Tests.Packaging;

/// <summary>
/// #3384: no library assembly is compiled with runtime async. .NET 11.0.0 and 11.0.1 can lose a local variable across
/// an await in a runtime-async method (dotnet/runtime#137356), and the packages run on whatever runtime a host has.
/// </summary>
/// <remarks>
/// The compiler marks each runtime-async method with an implementation flag, which this reads from the metadata of every
/// library assembly beside the test. Delete the guard when the lowest supported .NET 11 runtime carries the fix and
/// <c>Directory.Build.targets</c> turns runtime async back on.
/// </remarks>
/// <docs>operations/performance/profiling#runtime-async</docs>
[Category("Core")]
public class RuntimeAsyncGuardTests {
  /// <summary>The flag the compiler sets on a runtime-async method; the net10.0 reference assemblies do not name it.</summary>
#if NET11_0_OR_GREATER
  private const MethodImplAttributes RUNTIME_ASYNC = MethodImplAttributes.Async;
#else
  private const MethodImplAttributes RUNTIME_ASYNC = (MethodImplAttributes)0x2000;
#endif

  /// <summary>An assembly's async methods, by how they were compiled.</summary>
  private sealed record AsyncMethods(List<string> Runtime, int StateMachines);

  private static AsyncMethods _asyncMethodsOf(Stream assembly) {
    using var file = new PEReader(assembly);
    var metadata = file.GetMetadataReader();
    var runtime = new List<string>();
    foreach (var handle in metadata.MethodDefinitions) {
      var method = metadata.GetMethodDefinition(handle);
      if ((method.ImplAttributes & RUNTIME_ASYNC) != 0) {
        runtime.Add($"{metadata.GetString(metadata.GetTypeDefinition(method.GetDeclaringType()).Name)}.{metadata.GetString(method.Name)}");
      }
    }
    var stateMachines = metadata.TypeDefinitions
      .SelectMany(t => metadata.GetTypeDefinition(t).GetInterfaceImplementations())
      .Select(i => metadata.GetInterfaceImplementation(i).Interface)
      .Count(i => i.Kind == HandleKind.TypeReference
        && metadata.GetString(metadata.GetTypeReference((TypeReferenceHandle)i).Name) == "IAsyncStateMachine");
    return new AsyncMethods(runtime, stateMachines);
  }

  /// <summary>Every assembly beside the test that is built from a project in <c>src</c>.</summary>
  private static Dictionary<string, AsyncMethods> _libraryAssemblies() {
    var projects = SourceTree.Repository.Read("src", "*.csproj").Select(p => Path.GetFileNameWithoutExtension(p.Name))
      .ToHashSet(StringComparer.Ordinal);
    var assemblies = new Dictionary<string, AsyncMethods>(StringComparer.Ordinal);
    foreach (var path in Directory.EnumerateFiles(AppContext.BaseDirectory, "Whizbang.*.dll")) {
      var name = Path.GetFileNameWithoutExtension(path);
      if (projects.Contains(name)) {
        using var assembly = File.OpenRead(path);
        assemblies.Add(name, _asyncMethodsOf(assembly));
      }
    }
    return assemblies;
  }

  [Test]
  public async Task NoLibraryAssembly_IsCompiledWithRuntimeAsyncAsync() {
    var assemblies = _libraryAssemblies();
    var offenders = assemblies.Where(a => a.Value.Runtime.Count > 0)
      .Select(a => $"{a.Key}: {a.Value.Runtime.Count} methods, the first {a.Value.Runtime[0]}").ToList();

    await Assert.That(offenders).IsEmpty()
      .Because("a runtime-async method can lose a local across an await on .NET 11.0.0 and 11.0.1; leave UseRuntimeAsync unset (#3384)");
    foreach (var library in new[] { "Whizbang.Core", "Whizbang.Data.Postgres", "Whizbang.Data.Dapper.Postgres" }) {
      await Assert.That(assemblies.Keys).Contains(library).Because("the guard reads the libraries this project references");
      await Assert.That(assemblies[library].StateMachines).IsGreaterThan(10)
        .Because($"a positive control: {library}'s async methods were read, and each compiles to a state machine");
    }
  }

  /// <summary>The reader sees the flag where it is set, so an empty answer means no method carries it.</summary>
  [Test]
  public async Task TheReader_NamesAMethodMarkedRuntimeAsync_AndNotOneThatIsNotAsync() {
    var metadata = new MetadataBuilder();
    metadata.AddModule(0, metadata.GetOrAddString("probe.dll"), metadata.GetOrAddGuid(Guid.Empty), default, default);
    metadata.AddAssembly(metadata.GetOrAddString("probe"), new Version(1, 0), default, default, default, AssemblyHashAlgorithm.None);
    var signature = new BlobBuilder();
    new BlobEncoder(signature).MethodSignature().Parameters(0, r => r.Void(), _ => { });
    var takesNothing = metadata.GetOrAddBlob(signature);
    var first = MetadataTokens.MethodDefinitionHandle(1);
    metadata.AddTypeDefinition(default, default, metadata.GetOrAddString("<Module>"), default, MetadataTokens.FieldDefinitionHandle(1), first);
    metadata.AddTypeDefinition(TypeAttributes.Public, default, metadata.GetOrAddString("Probe"), default, MetadataTokens.FieldDefinitionHandle(1), first);
    foreach (var (name, flags) in new[] { ("PlainAsync", MethodImplAttributes.IL), ("SuspendsAsync", MethodImplAttributes.IL | RUNTIME_ASYNC) }) {
      metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.Abstract | MethodAttributes.Virtual, flags,
        metadata.GetOrAddString(name), takesNothing, bodyOffset: -1, MetadataTokens.ParameterHandle(1));
    }
    var image = new BlobBuilder();
    new ManagedPEBuilder(PEHeaderBuilder.CreateLibraryHeader(), new MetadataRootBuilder(metadata), new BlobBuilder()).Serialize(image);
    await using var assembly = new MemoryStream(image.ToArray());

    var found = _asyncMethodsOf(assembly);

    await Assert.That(found.Runtime).IsEquivalentTo(["Probe.SuspendsAsync"]);
    await Assert.That(found.StateMachines).IsEqualTo(0);
  }
}
