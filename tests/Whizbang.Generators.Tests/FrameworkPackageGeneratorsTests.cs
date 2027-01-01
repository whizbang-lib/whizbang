// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

extern alias framework_package;

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// A framework package's message registration comes from the build (#3248): the package is compiled with the
/// framework-package build of the generators (<c>Whizbang.Generators.FrameworkPackage</c>), which carries only the
/// message generators, so a message type the package adds is registered with no list to update: its bare wire name,
/// its envelope, the former names its committed pinned-type ledger records, its polymorphic routes, and its catalog
/// entry.
/// </summary>
/// <remarks>
/// The framework-package build compiles the same generator sources as <c>Whizbang.Generators</c>, so the registration a
/// package gets is the one every consumer gets. It leaves out every generator that composes a host (the dispatcher, the
/// receptor and service registrations, the service-assembly facts): a framework package is not a service, and those
/// registrations would change how every host that loads it is composed.
/// </remarks>
/// <docs>extending/source-generators/json-contexts</docs>
/// <code-under-test>src/Whizbang.Generators.FrameworkPackage/Whizbang.Generators.FrameworkPackage.csproj</code-under-test>
[Category("SourceGenerators")]
public class FrameworkPackageGeneratorsTests {
  private const string PACKAGE = "Acme.Framework";
  private const string LEDGER_PATH = "/repo/src/Acme.Framework/.whizbang/pinned-type-ledger.json";

  private const string PACKAGE_SOURCE = """
      using Whizbang.Core;
      using Whizbang.Core.Attributes;
      namespace Acme.Framework;

      // The polymorphic base every event of the package derives from.
      public class FrameworkEventBase : IEvent {
        [StreamId] public System.Guid StreamId { get; set; }
      }

      [PinnedId("aaaaaaaa-1111-4222-8333-444444444444")]
      public class RunStalledEvent : FrameworkEventBase {
        public string Name { get; set; } = string.Empty;
      }

      // The message added to the package: nothing else names it.
      public class RunAddedEvent : FrameworkEventBase {
        public int Count { get; set; }
      }

      public sealed record CancelRunCommand(System.Guid RunId) : ICommand;
      """;

  private const string LEDGER = """
      { "version": 1, "types": [
        { "pinnedId": "aaaaaaaa-1111-4222-8333-444444444444",
          "clrTypeName": "Acme.Framework.RunStalledEvent",
          "kind": "event",
          "assembly": "Acme.Framework",
          "formerNames": ["Acme.Framework.RunAbandonedEvent"] }
      ] }
      """;

  private static readonly string[] _expectedGenerators =
    ["MessageJsonContextGenerator", "MessageTypeCatalogGenerator", "WhizbangIdGenerator", "MessageContractKeyGenerator",
     "MessageContractFingerprintGenerator"];

  // The generators the framework-package build carries, as the generator set a package compiles with.
  private static IIncrementalGenerator[] _frameworkPackageGenerators() => [
    new framework_package::Whizbang.Generators.MessageJsonContextGenerator(),
    new framework_package::Whizbang.Generators.MessageTypeCatalogGenerator(),
    new framework_package::Whizbang.Generators.WhizbangIdGenerator(),
  ];

  private static readonly string[] _expectedAnalyzers = ["PinnedTypeRenameAnalyzer", "MessageContractAnalyzer"];

  /// <summary>The framework-package build carries the message generators and nothing that composes a host.</summary>
  [Test]
  public async Task TheFrameworkPackageBuild_CarriesOnlyTheMessageGeneratorsAsync() {
    var generators = typeof(framework_package::Whizbang.Generators.MessageJsonContextGenerator).Assembly.GetTypes()
      .Where(t => t.GetCustomAttribute<GeneratorAttribute>() is not null)
      .Select(t => t.Name)
      .OrderBy(n => n, StringComparer.Ordinal)
      .ToList();

    await Assert.That(generators).IsEquivalentTo(_expectedGenerators)
      .Because("a framework package is not a service: a dispatcher, receptor, service or service-assembly registration " +
               "from it would change how every host that loads it is composed");
    var analyzers = typeof(framework_package::Whizbang.Generators.MessageJsonContextGenerator).Assembly.GetTypes()
      .Where(t => t.GetCustomAttribute<Microsoft.CodeAnalysis.Diagnostics.DiagnosticAnalyzerAttribute>() is not null)
      .Select(t => t.Name)
      .OrderBy(n => n, StringComparer.Ordinal)
      .ToList();
    await Assert.That(analyzers).IsEquivalentTo(_expectedAnalyzers)
      .Because("the rename governance the consumer build applies to pinned types applies to a package's too");
    await Assert.That(typeof(framework_package::Whizbang.Generators.MessageJsonContextGenerator).Assembly)
      .IsNotEqualTo(typeof(MessageJsonContextGenerator).Assembly)
      .Because("the control: the alias reaches the framework-package build, not the consumer one");
  }

  /// <summary>
  /// A message the package adds is registered by the build: bare and enveloped wire names, polymorphic routes, and a
  /// catalog entry, with nothing naming it.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task AMessageThePackageAdds_IsRegisteredByTheBuild_WithNoListToUpdateAsync() {
    var (result, output) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      _frameworkPackageGenerators(), PACKAGE_SOURCE, PACKAGE, additionalFiles: [(LEDGER_PATH, LEDGER)]);

    await Assert.That(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty()
      .Because("the package's generated registration compiles");

    var context = GeneratorTestHelper.GetRequiredGeneratedSource(result, "MessageJsonContext.g.cs");
    await Assert.That(context).Contains("\"Acme.Framework.RunAddedEvent, Acme.Framework\"")
      .Because("the added message's bare wire name resolves on receive");
    await Assert.That(context)
      .Contains("\"Whizbang.Core.Observability.MessageEnvelope`1[[Acme.Framework.RunAddedEvent, Acme.Framework]], Whizbang.Core\"")
      .Because("a receiver resolves the envelope by name (#3206)");

    var initializer = GeneratorTestHelper.GetRequiredGeneratedSource(result, "MessageJsonContextInitializer.g.cs");
    await Assert.That(initializer)
      .Contains("RegisterDerivedType<global::Whizbang.Core.IEvent, global::Acme.Framework.RunAddedEvent>")
      .Because("a MessageEnvelope<IEvent> read routes to the added message");
    await Assert.That(initializer)
      .Contains("RegisterDerivedType<global::Whizbang.Core.IMessage, global::Acme.Framework.RunAddedEvent>");
    await Assert.That(initializer)
      .Contains("RegisterDerivedType<global::Whizbang.Core.ICommand, global::Acme.Framework.CancelRunCommand>")
      .Because("a command routes as a command");

    var catalog = GeneratorTestHelper.GetRequiredGeneratedSource(result, "MessageTypeCatalog.g.cs");
    await Assert.That(catalog).Contains("typeof(global::Acme.Framework.RunAddedEvent), \"Acme.Framework.RunAddedEvent\", \"event\"")
      .Because("the host's catalog derives the added event's flags and audits it");
    await Assert.That(catalog).Contains("RegisterMessageTypeCatalog(\"Acme.Framework\"")
      .Because("the catalog joins every host that loads the package, named by the package");
  }

  /// <summary>A former name the package's committed ledger records resolves to the renamed type, bare and enveloped.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task AFormerNameThePackagesLedgerRecords_IsRegisteredByTheBuild_BareAndEnvelopedAsync() {
    var (result, _) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      _frameworkPackageGenerators(), PACKAGE_SOURCE, PACKAGE, additionalFiles: [(LEDGER_PATH, LEDGER)]);

    var context = GeneratorTestHelper.GetRequiredGeneratedSource(result, "MessageJsonContext.g.cs");
    await Assert.That(context).Contains("\"Acme.Framework.RunAbandonedEvent, Acme.Framework\"")
      .Because("a message sent under the name the type had before its rename still resolves");
    await Assert.That(context)
      .Contains("\"Whizbang.Core.Observability.MessageEnvelope`1[[Acme.Framework.RunAbandonedEvent, Acme.Framework]], Whizbang.Core\"");

    var catalog = GeneratorTestHelper.GetRequiredGeneratedSource(result, "MessageTypeCatalog.g.cs");
    await Assert.That(catalog).Contains("FormerNames = new string[] { \"Acme.Framework.RunAbandonedEvent\" }")
      .Because("the receive path and the audit resolve the former name through the catalog too");
  }

  /// <summary>
  /// A base the package's messages derive from is open: consumers extend it (a saga's generated events derive from the
  /// default saga event base), and their own generated contexts describe it with their derived types. The package's
  /// context must not describe it too, or its metadata, which knows only the package's derived types, would answer
  /// first and a consumer's event read through the base would come back as the base. It stays in the catalog.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task AnOpenBaseThePackageDeclares_IsLeftToItsConsumersContexts_AndStaysCatalogedAsync() {
    var (result, output) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      _frameworkPackageGenerators(), PACKAGE_SOURCE, PACKAGE, additionalFiles: [(LEDGER_PATH, LEDGER)]);
    var (consumerResult, _) = GeneratorTestHelper.RunGeneratorsWithFullReferences(
      [new MessageJsonContextGenerator(), new WhizbangIdGenerator()], PACKAGE_SOURCE, PACKAGE);

    await Assert.That(GeneratorTestHelper.GetRequiredGeneratedSource(consumerResult, "MessageJsonContext.g.cs"))
      .Contains("CreatePolymorphic_Acme_Framework_FrameworkEventBase")
      .Because("the control: a consumer's own build describes the base polymorphically");

    await Assert.That(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
    var context = GeneratorTestHelper.GetRequiredGeneratedSource(result, "MessageJsonContext.g.cs");
    await Assert.That(context).DoesNotContain("CreatePolymorphic_Acme_Framework_FrameworkEventBase")
      .Because("the package's metadata for the base would shadow its consumers'");
    await Assert.That(context).DoesNotContain("typeof(global::Acme.Framework.FrameworkEventBase)")
      .Because("the base is never sent as itself, and its own metadata would shadow its consumers' just the same");
    var initializer = GeneratorTestHelper.GetRequiredGeneratedSource(result, "MessageJsonContextInitializer.g.cs");
    await Assert.That(initializer).DoesNotContain("global::Acme.Framework.FrameworkEventBase>");
    await Assert.That(context).Contains("\"Acme.Framework.RunStalledEvent, Acme.Framework\"")
      .Because("the messages derived from the base are still the package's to describe");

    await Assert.That(GeneratorTestHelper.GetRequiredGeneratedSource(result, "MessageTypeCatalog.g.cs"))
      .Contains("typeof(global::Acme.Framework.FrameworkEventBase)")
      .Because("the host's catalog still knows the base");
  }

  /// <summary>
  /// A pinned type of the package renamed without recording its former name in the package's ledger is refused by the
  /// framework-package build (WHIZ120), as a consumer's is: unrecorded, messages and rows stored under the old name would
  /// stop resolving.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task APinnedTypeRenamedWithoutItsFormerName_IsRefusedByTheFrameworkPackageBuildAsync() {
    // The ledger records the pinned type under the name it had before; the source now names it RunStalledEvent.
    const string staleLedger = """
      { "version": 1, "types": [
        { "pinnedId": "aaaaaaaa-1111-4222-8333-444444444444",
          "clrTypeName": "Acme.Framework.RunAbandonedEvent",
          "kind": "event",
          "assembly": "Acme.Framework",
          "formerNames": [] }
      ] }
      """;

    var renamed = await AnalyzerTestHelper.GetDiagnosticsAsync<framework_package::Whizbang.Generators.Analyzers.PinnedTypeRenameAnalyzer>(
      PACKAGE_SOURCE, [(LEDGER_PATH, staleLedger)]);
    var recorded = await AnalyzerTestHelper.GetDiagnosticsAsync<framework_package::Whizbang.Generators.Analyzers.PinnedTypeRenameAnalyzer>(
      PACKAGE_SOURCE, [(LEDGER_PATH, LEDGER)]);

    await Assert.That(renamed.Where(d => d.Id == "WHIZ120" && d.Severity == DiagnosticSeverity.Error)).Count().IsEqualTo(1)
      .Because("the rename is not recorded, so the build fails until the former name is");
    await Assert.That(recorded.Where(d => d.Id == "WHIZ120")).IsEmpty()
      .Because("the control: the package's ledger, which records the rename, passes");
  }
}
