// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests.Sagas;

/// <summary>
/// Every <c>[Saga]</c> registers its run stream (#2765): the stream type its initiated event opens, with the saga's name,
/// from a module initializer, so the run's own events land on an archived run stream (AppendToArchived AutoRestore) and an
/// open run is never archived for being quiet, with nothing for the application to configure.
/// </summary>
/// <code-under-test>src/Whizbang.Sagas.Generators/SagaGenerator.cs</code-under-test>
[Category("SourceGenerators")]
[Category("Sagas")]
public class SagaGeneratorRunStreamTests {

  /// <summary>
  /// The registration is its own module initializer, for a saga with or without a generated service and for the generic
  /// form, and it names the saga's own initiated event and its own name.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#archived-runs</docs>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_EverySaga_RegistersItsRunStreamFromAModuleInitializerAsync() {
    var result = SagaGeneratorAbandonAfterTests.Run("""
      [global::Whizbang.Sagas.Saga("Import", AbandonAfter = "2.00:00:00", GenerateService = false)] public partial class ImportSaga { }
      public class Base { }
      [global::Whizbang.Sagas.Saga<Base>("Approve", AbandonAfter = "00:30:00")] public partial class ApproveSaga { }
      """);

    await Assert.That(result.Diagnostics).IsEmpty();
    var import = GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.ImportSaga.g.cs")!;
    var registration = import.IndexOf("internal static void RegisterRunStream()", StringComparison.Ordinal);
    await Assert.That(registration).IsGreaterThan(0);
    await Assert.That(import[..registration].TrimEnd()).EndsWith("[global::System.Runtime.CompilerServices.ModuleInitializer]");
    await Assert.That(import).Contains("internal static class ImportSagaRunStreamRegistration {");
    await Assert.That(import).Contains("global::Whizbang.Sagas.SagaRunStreams.Register<ImportSaga.InitiatedEvent, ImportSaga.CompletedEvent, ImportSaga.ResetEvent>(ImportSaga.SagaName);");
    await Assert.That(import).Contains("global::Whizbang.Sagas.SagaRunStreams.RegisterEvents<ImportSaga.InitiatedEvent>(typeof(ImportSaga.ItemsDispatchedEvent), "
      + "typeof(ImportSaga.CompletedEvent), typeof(ImportSaga.ResetEvent), typeof(ImportSaga.HookStartedEvent), typeof(ImportSaga.HookCompletedEvent));")
      .Because("a stream that holds any of them is the run, whichever was stored first (#3359)");
    var approve = GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.ApproveSaga.g.cs")!;
    await Assert.That(approve).Contains("global::Whizbang.Sagas.SagaRunStreams.Register<ApproveSaga.InitiatedEvent, ApproveSaga.CompletedEvent, ApproveSaga.ResetEvent>(ApproveSaga.SagaName);")
      .Because("a saga with a generated service is a run stream the same way");
  }

  /// <summary>A saga without hooks has no hook events to name.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_ASagaWithoutHooks_RegistersNoHookEventAsync() {
    var result = SagaGeneratorAbandonAfterTests.Run("""
      [global::Whizbang.Sagas.Saga("Import", AbandonAfter = "2.00:00:00", IncludeHooks = false)] public partial class ImportSaga { }
      """);

    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.ImportSaga.g.cs")!).Contains(
      "RegisterEvents<ImportSaga.InitiatedEvent>(typeof(ImportSaga.ItemsDispatchedEvent), typeof(ImportSaga.CompletedEvent), typeof(ImportSaga.ResetEvent));");
  }
}
