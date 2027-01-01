// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Generators;

namespace Whizbang.Generators.Tests.Sagas;

/// <summary>
/// What the sagas generator emits for each shape of declaration, driven directly: the generated service and its
/// receivers, the hook stubs, the event base, the continuation, outcome and abandon registrations, and the
/// declarations it declines (#2693 brought the generator under test so its diagnostics could be).
/// </summary>
/// <code-under-test>src/Whizbang.Sagas.Generators/SagaGenerator.cs</code-under-test>
[Category("SourceGenerators")]
[Category("Sagas")]
public class SagaGeneratorTests {
  private const string ABANDON = "AbandonAfter = \"1.00:00:00\"";

  /// <summary>
  /// A generated service comes with its four receivers (the deadline among them), and its DI extension registers the
  /// saga infrastructure before the service (#2739).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ServiceSaga_EmitsTheServiceTheReceiversAndAnExtensionThatBringsTheInfrastructureAsync() {
    var result = SagaGeneratorAbandonAfterTests.Run($$"""[global::Whizbang.Sagas.Saga("Import", {{ABANDON}})] public partial class ImportSaga { }""");

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.ImportSaga.g.cs")!;
    await Assert.That(result.Diagnostics).IsEmpty();
    await Assert.That(generated).Contains("public sealed class Service : global::Whizbang.Sagas.Services.BaseSagaService<");
    await Assert.That(generated).Contains("public sealed class SagaAbandonDeadlineHandler(Service _svc) : global::Whizbang.Core.IReceptor<global::Whizbang.Sagas.SagaAbandonDeadlineEvent>");
    await Assert.That(generated).Contains("await _svc.AbandonAtDeadlineAsync(@event, ct).ConfigureAwait(false);");
    await Assert.That(generated).Contains("public sealed class SagaReclaimDueHandler(Service _svc) : global::Whizbang.Core.IReceptor<global::Whizbang.Sagas.SagaReclaimDueEvent>");
    await Assert.That(generated).Contains("await _svc.ReclaimClosedRunAsync(@event, ct).ConfigureAwait(false);");
    await Assert.That(generated).Contains("class HookStartedEvent");
    await Assert.That(generated).Contains(
      "    global::Whizbang.Sagas.SagaServiceCollectionExtensions.TryAddWhizbangSagas(services);\n"
      + "    return global::Microsoft.Extensions.DependencyInjection.ServiceCollectionServiceExtensions.AddScoped<MyApp.Sagas.ImportSaga.Service>(services);");
  }

  /// <summary>
  /// Every <c>[Saga]</c> with a service gets a cancel handler for the framework's cross-service cancel, filtered by the
  /// saga's name, at the pre-inbox stage, handing the command to the service (#2694).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_EmitsTheCancelHandlerFilteredBySagaNameAsync() {
    var result = SagaGeneratorAbandonAfterTests.Run($$"""[global::Whizbang.Sagas.Saga("Import", {{ABANDON}})] public partial class ImportSaga { }""");

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.ImportSaga.g.cs")!;
    await Assert.That(generated).Contains(
      "  [global::Whizbang.Core.Messaging.FireAt(global::Whizbang.Core.Messaging.LifecycleStage.PreInboxInline)]\n"
      + "  public sealed class SagaCancelHandler(Service _svc) : global::Whizbang.Core.IReceptor<global::Whizbang.Sagas.CancelSagaCommand> {\n"
      + "    public async global::System.Threading.Tasks.ValueTask HandleAsync(global::Whizbang.Sagas.CancelSagaCommand @event, global::System.Threading.CancellationToken ct) {\n"
      + "      if (@event.SagaName != SagaName) return;\n"
      + "      await _svc.CancelAsync(@event, ct).ConfigureAwait(false);");
  }

  /// <summary>A saga without hooks gets no hook events, and its hook factories throw; one in the global namespace has none.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_NoHooks_GlobalNamespace_StubsTheHooksAndDeclaresNoNamespaceAsync() {
    var result = GeneratorTestHelper.RunGenerator<SagaGenerator>(SagaGeneratorAbandonAfterTests.ATTRIBUTES
      + $$"""[global::Whizbang.Sagas.Saga("Import", IncludeHooks = false, {{ABANDON}})] public partial class ImportSaga { }""");

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "ImportSaga.g.cs")!;
    await Assert.That(generated).DoesNotContain("class HookStartedEvent");
    await Assert.That(generated).Contains("This saga was generated with IncludeHooks = false.");
    await Assert.That(generated).DoesNotContain("namespace ");
    await Assert.That(generated).Contains("AddScoped<ImportSaga.Service>(services)");
  }

  /// <summary>A saga that is not partial is reported (WSAGA004) and nothing is generated for it.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_NotPartial_ReportsAndGeneratesNothingAsync() {
    var result = SagaGeneratorAbandonAfterTests.Run("""[global::Whizbang.Sagas.Saga("Import")] public class ImportSaga { }""");

    await Assert.That(result.Diagnostics.Select(d => d.Id)).IsEquivalentTo(["WSAGA004"]);
    await Assert.That(result.GeneratedTrees).IsEmpty();
  }

  /// <summary>
  /// A <c>[Saga]</c> with no name, a null one or a blank one is the attribute's own error: nothing is generated and the
  /// generator reports nothing of its own.
  /// </summary>
  /// <param name="attribute">The attribute as written.</param>
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("global::Whizbang.Sagas.Saga(\"\")")]
  [Arguments("global::Whizbang.Sagas.Saga(null!)")]
  [Arguments("global::Whizbang.Sagas.Saga")]
  public async Task Generator_SagaWithNoName_GeneratesNothingAsync(string attribute) {
    var result = SagaGeneratorAbandonAfterTests.Run($"[{attribute}] public partial class ImportSaga {{ }}");

    await Assert.That(result.GeneratedTrees).IsEmpty();
    await Assert.That(result.Diagnostics).IsEmpty();
  }

  /// <summary>An event base that is not a named type (an array) leaves the generated events on the framework's base.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_EventBaseNotANamedType_KeepsTheFrameworkBaseAsync() {
    var result = SagaGeneratorAbandonAfterTests.Run($$"""[global::Whizbang.Sagas.Saga<object[]>("Import", {{ABANDON}})] public partial class ImportSaga { }""");

    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.ImportSaga.g.cs"))
      .Contains("InitiatedEvent : global::Whizbang.Sagas.SagaEventBase,");
  }

  /// <summary>
  /// Continuations register with their triggers as named flags (every flag, none, and the default), and a blank or
  /// missing continuation name is skipped; other attributes on the class are ignored.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_Continuations_RegisterEveryTriggerByNameAsync() {
    var result = SagaGeneratorAbandonAfterTests.Run($$"""
      [global::Whizbang.Sagas.Saga("Import", {{ABANDON}})]
      [global::System.Obsolete]
      [global::Whizbang.Sagas.ContinuesWith("All", (global::Whizbang.Sagas.SagaContinuationTriggers)31)]
      [global::Whizbang.Sagas.ContinuesWith("Never", global::Whizbang.Sagas.SagaContinuationTriggers.None)]
      [global::Whizbang.Sagas.ContinuesWith("Default")]
      [global::Whizbang.Sagas.ContinuesWith(" ")]
      [global::Whizbang.Sagas.ContinuesWith(null!)]
      public partial class ImportSaga { }
      """);

    var generated = GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.ImportSaga.g.cs")!;
    const string T = "global::Whizbang.Sagas.SagaContinuationTriggers.";
    await Assert.That(generated).Contains($"SagaContinuation(\"All\", {T}Completed | {T}CompletedWithFailures | {T}Failed | {T}Canceled | {T}Abandoned)");
    await Assert.That(generated).Contains($"SagaContinuation(\"Never\", {T}None)");
    await Assert.That(generated).Contains($"SagaContinuation(\"Default\", {T}Completed | {T}CompletedWithFailures)");
    await Assert.That(generated.Split("SagaContinuationRegistry.Register(").Length - 1).IsEqualTo(3);
  }

  /// <summary>A saga that signals its outcome registers its policy: the declared one, or rollback by default.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_SignalsOutcome_RegistersTheDeclaredOrDefaultPolicyAsync() {
    var result = SagaGeneratorAbandonAfterTests.Run($$"""
      [global::Whizbang.Sagas.Saga("Tolerant", {{ABANDON}})]
      [global::Whizbang.Sagas.SignalsOutcome(OnCompletedWithFailures = global::Whizbang.Sagas.SagaOutcome.Commit)]
      public partial class TolerantSaga { }
      [global::Whizbang.Sagas.Saga("Strict", {{ABANDON}})]
      [global::Whizbang.Sagas.SignalsOutcome]
      public partial class StrictSaga { }
      [global::Whizbang.Sagas.Saga("Silent", {{ABANDON}})]
      public partial class SilentSaga { }
      """);

    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.TolerantSaga.g.cs"))
      .Contains("new global::Whizbang.Sagas.SagaOutcomePolicy(global::Whizbang.Sagas.SagaOutcome.Commit)");
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.StrictSaga.g.cs"))
      .Contains("new global::Whizbang.Sagas.SagaOutcomePolicy(global::Whizbang.Sagas.SagaOutcome.Rollback)");
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.SilentSaga.g.cs")).DoesNotContain("SagaOutcomeRegistry");
  }

  /// <summary>
  /// A saga that declares Archive or Keep registers it from a module initializer; one that declares nothing (Delete, the
  /// default) registers nothing (#2695).
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("Archive")]
  [Arguments("Keep")]
  public async Task Generator_DeclaredProgress_IsRegisteredAtLoad_TheDefaultIsNotAsync(string disposition) {
    var declared = SagaGeneratorAbandonAfterTests.Run(
      $$"""[global::Whizbang.Sagas.Saga("Import", {{ABANDON}}, Progress = global::Whizbang.Sagas.SagaProgressDisposition.{{disposition}})] public partial class ImportSaga { }""");
    var plain = SagaGeneratorAbandonAfterTests.Run($$"""[global::Whizbang.Sagas.Saga("Import", {{ABANDON}})] public partial class ImportSaga { }""");

    await Assert.That(declared.Diagnostics).IsEmpty();
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(declared, "MyApp.Sagas.ImportSaga.g.cs")!)
      .Contains($"global::Whizbang.Sagas.SagaProgressRegistry.Register(\"Import\", global::Whizbang.Sagas.SagaProgressDisposition.{disposition});");
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(plain, "MyApp.Sagas.ImportSaga.g.cs")!).DoesNotContain("SagaProgressRegistry");
  }
}
