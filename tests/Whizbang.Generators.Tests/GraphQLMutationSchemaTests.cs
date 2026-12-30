// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;
using HotChocolate;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.Extensions.DependencyInjection;
using Whizbang.Core;
using Whizbang.Transports.HotChocolate.Generators;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The generated GraphQL mutation fields, compiled and built into a schema: each is declared through the descriptor
/// and resolves through a delegate the generator writes, so HotChocolate binds nothing by reflection (#3142).
/// </summary>
[Category("Generators")]
[Category("GraphQL")]
[NotInParallel(nameof(GraphQLMutationSchemaTests))] // the recording dispatcher keeps the last message in a static
public class GraphQLMutationSchemaTests {
  private const string SOURCE = """
      using Whizbang.Core;
      using Whizbang.Transports.Mutations;

      namespace MutationApp {

      public class Query {
        public string Ping => "pong";
      }

      public class CreateOrderResult {
        public string Status { get; set; } = "created";
      }

      [CommandEndpoint<CreateOrderCommand, CreateOrderResult>(GraphQLMutation = "createOrder")]
      public class CreateOrderCommand : ICommand {
        public required string CustomerId { get; init; }
      }

      public class PlaceOrderRequest {
        public required string Email { get; init; }
      }

      [CommandEndpoint<PlaceOrderCommand, CreateOrderResult>(GraphQLMutation = "placeOrder", RequestType = typeof(PlaceOrderRequest))]
      public class PlaceOrderCommand : ICommand {
        public required string Email { get; init; }
      }

      }

      namespace MutationApp.Generated {
        public partial class PlaceOrderCommandMutation {
          protected override System.Threading.Tasks.ValueTask<PlaceOrderCommand> MapRequestToCommandAsync<TRequest>(
              TRequest request, System.Threading.CancellationToken ct) =>
            new(new PlaceOrderCommand { Email = ((PlaceOrderRequest)(object)request).Email });
        }
      }
      """;

  // The generated code is written for a project with the SDK's implicit usings, as every consumer has.
  private const string IMPLICIT_USINGS = """
      global using System;
      global using System.Threading;
      global using System.Threading.Tasks;
      """;

  [Test]
  [RequiresAssemblyFiles]
  public async Task GeneratedMutationFields_BindNoMemberAndKeepTheirNonNullTypesAsync() {
    var (schema, _) = await _buildAsync();

    var createOrder = schema.MutationType!.Fields["createOrder"];
    await Assert.That(createOrder.Member).IsNull();
    await Assert.That(createOrder.ResolverMember).IsNull();
    await Assert.That(createOrder.Type.IsNonNullType()).IsTrue();
    await Assert.That(createOrder.Arguments["command"].Type.IsNonNullType()).IsTrue();
    await Assert.That(schema.MutationType.Fields["placeOrder"].Arguments["request"].Type.IsNonNullType()).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task GeneratedMutationField_DispatchesTheCommandAsync() {
    var (_, executor) = await _buildAsync();

    var result = await executor.ExecuteAsync("mutation { createOrder(command: { customerId: \"c-1\" }) { status } }");

    await Assert.That(result.ToJson(false)).IsEqualTo("{\"data\":{\"createOrder\":{\"status\":\"created\"}}}");
    await Assert.That(RecordingDispatcher.LastMessage?.GetType().Name).IsEqualTo("CreateOrderCommand");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task GeneratedMutationField_WithARequestType_MapsItToTheCommandAsync() {
    var (_, executor) = await _buildAsync();

    var result = await executor.ExecuteAsync("mutation { placeOrder(request: { email: \"a@b\" }) { status } }");

    await Assert.That(result.ToJson(false)).IsEqualTo("{\"data\":{\"placeOrder\":{\"status\":\"created\"}}}");
    await Assert.That(RecordingDispatcher.LastMessage?.GetType().Name).IsEqualTo("PlaceOrderCommand");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task GeneratedMutations_RegisteredTwice_AreAddedOnceAsync() {
    var assembly = _compile();
    var registration = _registration(assembly);
    var builder = new ServiceCollection().AddGraphQL().WithoutRequestTimeLimit().AddQueryType(assembly.GetType("MutationApp.Query", throwOnError: true)!);
    registration.Invoke(null, [builder]);
    registration.Invoke(null, [builder]);

    var schema = await builder.BuildSchemaAsync();

    await Assert.That(schema.MutationType!.Fields.Count(f => f.Name == "createOrder")).IsEqualTo(1);
  }

  [RequiresAssemblyFiles]
  private static async Task<(Schema Schema, IRequestExecutor Executor)> _buildAsync() {
    var assembly = _compile();
    var services = new ServiceCollection();
    services.AddSingleton(_ => DispatchProxy.Create<IDispatcher, RecordingDispatcher>());
    var builder = services.AddGraphQL().WithoutRequestTimeLimit().AddQueryType(assembly.GetType("MutationApp.Query", throwOnError: true)!);
    _registration(assembly).Invoke(null, [builder]);
    var executor = await builder.BuildRequestExecutorAsync();
    return ((Schema)executor.Schema, executor);
  }

  private static MethodInfo _registration(Assembly assembly) =>
    assembly
      .GetType("MutationApp.Generated.WhizbangMutationRegistrationExtensions", throwOnError: true)!
      .GetMethod("AddWhizbangMutations")!;

  [RequiresAssemblyFiles]
  private static Assembly _compile() {
    var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
      .Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
      .Where(path => !System.IO.Path.GetFileName(path).Contains("Generators", StringComparison.Ordinal))
      .Select(path => (MetadataReference)SharedMetadataReferences.FromFile(path))
      .ToList();

    var compilation = CSharpCompilation.Create(
      assemblyName: "MutationApp_" + Guid.NewGuid().ToString("N"),
      syntaxTrees: [CSharpSyntaxTree.ParseText(SOURCE), CSharpSyntaxTree.ParseText(IMPLICIT_USINGS)],
      references: references,
      options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable));

    _ = CSharpGeneratorDriver.Create(new GraphQLMutationTypeGenerator())
      .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);

    using var stream = new MemoryStream();
    var emit = output.Emit(stream);
    if (!emit.Success) {
      var errors = emit.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString());
      throw new InvalidOperationException("Generated mutation code did not compile:\n" + string.Join("\n", errors));
    }

    stream.Position = 0;
    return AssemblyLoadContext.Default.LoadFromStream(stream);
  }

  /// <summary>
  /// A dispatcher whose <c>LocalInvokeAsync</c> records the message and answers with a new result, so a test sees the
  /// generated field reach the dispatcher. A proxy, because the interface is large and the test runs on the JIT.
  /// </summary>
  public class RecordingDispatcher : DispatchProxy {
    public static object? LastMessage { get; private set; }

    [UnconditionalSuppressMessage("Trimming", "IL2075", Justification = "A JIT test.")]
    [UnconditionalSuppressMessage("AOT", "IL3050", Justification = "A JIT test.")]
    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) {
      if (targetMethod is null || targetMethod.Name != "LocalInvokeAsync" || !targetMethod.IsGenericMethod) {
        throw new NotSupportedException(targetMethod?.Name);
      }
      LastMessage = args![0];
      var resultType = targetMethod.GetGenericArguments()[^1];
      return Activator.CreateInstance(targetMethod.ReturnType, Activator.CreateInstance(resultType));
    }
  }
}
