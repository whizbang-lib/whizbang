// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>
/// The version a type is of, and the message it is a version of, as the generated code registers them: a type is
/// registered with a key only when it is a version of a message that isn't named after it (scenario rows D1 and D3 of
/// message contract locking).
/// </summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/DeclaredContractReader.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class DeclaredContractReaderTests {
  [Test]
  [RequiresAssemblyFiles]
  public async Task AType_IsRegisteredUnderTheMessageItsVersionNames_AndUnderNoneWhenThatIsItsOwnAsync() {
    var registered = _registered("TestApp", """
        using Whizbang.Core;
        using Whizbang.Core.Attributes;
        namespace TestApp;
        public record First : IEvent;
        [SchemaVersion("carts.cart", 2)] public record Keyed : IEvent;
        [SchemaVersion("TestApp.Own", 3)] public record Own : IEvent;
        [SchemaVersion(typeof(Pong), 2)] public record Ping : IEvent;
        [SchemaVersion(typeof(Ping), 2)] public record Pong : IEvent;
        [SchemaVersion(typeof(First), 2)] public record Second : IEvent;
        """);

    // First is version 1 of itself, which needs no saying. Ping and Pong name each other, so neither has a message to name.
    await Assert.That(registered).IsEquivalentTo([
      "typeof(global::TestApp.Keyed), 2, \"carts.cart\"",
      "typeof(global::TestApp.Own), 3",
      "typeof(global::TestApp.Ping), 2",
      "typeof(global::TestApp.Pong), 2",
      "typeof(global::TestApp.Second), 2, \"TestApp.First\"",
    ]);
  }

  /// <summary>
  /// A renamed message's assembly carries the key it was locked under, one line of assembly metadata per type. Whatever
  /// else that assembly's metadata holds is passed over, and a type it has no line for is a message named after itself.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task AVersionOfAMessageInAnotherAssembly_IsRegisteredUnderTheKeyThatAssemblyCarriesForItAsync() {
    var contracts = GeneratorTestHelper.CreateCompilationWithFullReferences("Shop.Contracts", """
        using System.Reflection;
        using Whizbang.Core;
        [assembly: AssemblyDescription("Shop.Basket=a description")]
        [assembly: AssemblyMetadata("RepositoryUrl", "Shop.Basket=elsewhere")]
        [assembly: AssemblyMetadata("Whizbang.MessageContract", null)]
        [assembly: AssemblyMetadata("Whizbang.MessageContract", "Shop.Crate=Shop.Box")]
        [assembly: AssemblyMetadata("Whizbang.MessageContract", "Shop.Basket=Shop.Cart")]
        namespace Shop;
        public record Basket : IEvent;
        public record Crate : IEvent;
        public record Sack : IEvent;
        """);
    await Assert.That(contracts.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray()).IsEmpty();

    var registered = _registered("Orders", """
        using Whizbang.Core;
        using Whizbang.Core.Attributes;
        namespace Orders;
        [SchemaVersion(typeof(Shop.Basket), 2)] public record BasketV2 : IEvent;
        [SchemaVersion(typeof(Shop.Sack), 2)] public record SackV2 : IEvent;
        """, contracts.ToMetadataReference());

    await Assert.That(registered).IsEquivalentTo([
      "typeof(global::Orders.BasketV2), 2, \"Shop.Cart\"",
      "typeof(global::Orders.SackV2), 2, \"Shop.Sack\"",
    ]);
  }

  // What each registration says, in the order of the types' names.
  [RequiresAssemblyFiles]
  private static string[] _registered(string assemblyName, string source, params MetadataReference[] references) {
    const string call = "MessageContracts.Registered.Register(";
    var errors = GeneratorTestHelper.CreateCompilationWithFullReferences(assemblyName, source).AddReferences(references)
      .GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error).ToArray();
    if (errors.Length > 0) {
      throw new InvalidOperationException("The test's source does not compile: " + string.Join("; ", errors.Select(static e => e.ToString())));
    }
    var (result, _) = GeneratorTestHelper.RunGeneratorsWithFullReferences([new MessageJsonContextGenerator()], source, assemblyName, references);
    return [.. GeneratorTestHelper.GetRequiredGeneratedSource(result, "MessageJsonContextInitializer.g.cs").Split('\n')
      .Where(static line => line.Contains(call, StringComparison.Ordinal))
      .Select(static line => line[(line.IndexOf(call, StringComparison.Ordinal) + call.Length)..].Trim().TrimEnd(';', ')'))
      .OrderBy(static line => line, StringComparer.Ordinal)];
  }
}
