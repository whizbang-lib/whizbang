// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;

namespace Whizbang.Generators.Tests;

/// <summary>
/// #3427: <c>[LongRunning(LongRunningExecution.Inline, MaxDuration = "...")]</c> is read at compile time and carried
/// on every registry entry of the receptor, for each receptor shape, so the inbox dispatch learns how long the
/// receptor may run from the entries it already holds. A declaration that cannot be used (no maximum, a maximum that
/// is not a positive duration) is a build error at the attribute, WHIZ904, and the receptor is registered without it.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/ReceptorDiscoveryGenerator.cs</code-under-test>
/// <docs>fundamentals/receptors/long-running-receptors</docs>
[Category("SourceGenerators")]
public class ReceptorDiscoveryGeneratorLongRunningTests {
  private const string REGISTRY_FILE = "ReceptorRegistry.g.cs";
  private const string TWO_HOURS = "global::Whizbang.Core.Messaging.LongRunningDeclaration.Inline(global::System.TimeSpan.FromTicks(72000000000L))";

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WithLongRunning_CarriesTheDeclaration_OnEveryReceptorShapeAsync() {
    const string source = """
      using System.Threading;
      using System.Threading.Tasks;
      using Whizbang.Core;
      using Whizbang.Core.Messaging;

      namespace MyApp.Receptors;

      public sealed class RebuildCatalog : ICommand { }
      public sealed class ReindexCatalog : ICommand { }
      public sealed class ExportCatalog : ICommand { }
      public sealed class ImportCatalog : ICommand { }
      public sealed class TouchCatalog : ICommand { }
      public sealed class Noted : IEvent { }

      [LongRunning(LongRunningExecution.Inline, MaxDuration = "02:00:00")]
      public class AsyncVoidWorker : IReceptor<RebuildCatalog> {
        public ValueTask HandleAsync(RebuildCatalog message, CancellationToken ct = default) => ValueTask.CompletedTask;
      }

      [LongRunning(LongRunningExecution.Inline, MaxDuration = "02:00:00")]
      public class AsyncResponseWorker : IReceptor<ReindexCatalog, Noted> {
        public ValueTask<Noted> HandleAsync(ReindexCatalog message, CancellationToken ct = default) => ValueTask.FromResult(new Noted());
      }

      [LongRunning(LongRunningExecution.Inline, MaxDuration = "02:00:00")]
      public class SyncVoidWorker : ISyncReceptor<ExportCatalog> {
        public void Handle(ExportCatalog message) { }
      }

      [LongRunning(LongRunningExecution.Inline, MaxDuration = "02:00:00")]
      public class SyncResponseWorker : ISyncReceptor<ImportCatalog, Noted> {
        public Noted Handle(ImportCatalog message) => new();
      }

      public class QuickWorker : IReceptor<TouchCatalog> {
        public ValueTask HandleAsync(TouchCatalog message, CancellationToken ct = default) => ValueTask.CompletedTask;
      }
      """;

    var result = GeneratorTestHelper.RunGenerator<ReceptorDiscoveryGenerator>(source);

    var registry = GeneratorTestHelper.GetGeneratedSource(result, REGISTRY_FILE);
    await Assert.That(registry).IsNotNull();
    await Assert.That(_declarationsFor(registry!, "AsyncVoidWorker")).IsEquivalentTo([TWO_HOURS]);
    await Assert.That(_declarationsFor(registry!, "AsyncResponseWorker")).IsEquivalentTo([TWO_HOURS]);
    await Assert.That(_declarationsFor(registry!, "SyncVoidWorker")).IsEquivalentTo([TWO_HOURS]);
    await Assert.That(_declarationsFor(registry!, "SyncResponseWorker")).IsEquivalentTo([TWO_HOURS]);
    await Assert.That(_declarationsFor(registry!, "QuickWorker")).IsEmpty()
      .Because("a receptor that declares nothing keeps the default renewal cap, and its entry is as it was");
    await Assert.That(result.Diagnostics.Where(d => d.Id == "WHIZ904")).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles()]
  [Arguments("LongRunningExecution.Inline", "requires MaxDuration")]
  [Arguments("LongRunningExecution.Inline, MaxDuration = \"soon\"", "MaxDuration 'soon' is not a positive TimeSpan")]
  [Arguments("LongRunningExecution.Inline, MaxDuration = \"00:00:00\"", "MaxDuration '00:00:00' is not a positive TimeSpan")]
  [Arguments("LongRunningExecution.Inline, MaxDuration = \"-00:05:00\"", "MaxDuration '-00:05:00' is not a positive TimeSpan")]
  [Arguments("(LongRunningExecution)7, MaxDuration = \"02:00:00\"", "its execution mode is not one this version of the generator knows")]
  public async Task Generator_AnInvalidDeclaration_IsReportedAtTheAttribute_WithItsProblemAsync(string arguments, string problem) {
    var source = $$"""
      using System.Threading;
      using System.Threading.Tasks;
      using Whizbang.Core;
      using Whizbang.Core.Messaging;

      namespace MyApp.Receptors;

      public sealed class RebuildCatalog : ICommand { }

      [LongRunning({{arguments}})]
      public class CatalogWorker : IReceptor<RebuildCatalog> {
        public ValueTask HandleAsync(RebuildCatalog message, CancellationToken ct = default) => ValueTask.CompletedTask;
      }
      """;

    var result = GeneratorTestHelper.RunGenerator<ReceptorDiscoveryGenerator>(source);

    var reported = result.Diagnostics.Single(d => d.Id == "WHIZ904");
    await Assert.That(reported.Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(reported.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("'CatalogWorker'");
    await Assert.That(reported.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains(problem);
    var declaredAt = (await reported.Location.SourceTree!.GetTextAsync()).ToString(reported.Location.SourceSpan);
    await Assert.That(declaredAt).StartsWith("LongRunning(", StringComparison.Ordinal)
      .Because("the error is shown where the declaration is written");
    var registry = GeneratorTestHelper.GetGeneratedSource(result, REGISTRY_FILE);
    await Assert.That(registry).Contains("MyApp.Receptors.CatalogWorker\"")
      .Because("the receptor is still registered");
    await Assert.That(_declarationsFor(registry!, "CatalogWorker")).IsEmpty()
      .Because("the declaration that could not be used is left off its entries");
  }

  /// <summary>The distinct LongRunning values set on the registry entries of one receptor class; none when no entry sets one.</summary>
  private static string[] _declarationsFor(string registry, string receptorClass) {
    const string FLAG = "{ LongRunning = ";
    var marker = $"MyApp.Receptors.{receptorClass}\"";
    var values = new HashSet<string>(StringComparer.Ordinal);
    foreach (var entry in registry.Split("new global::Whizbang.Core.Messaging.ReceptorInfo(")) {
      var flagAt = entry.IndexOf(FLAG, StringComparison.Ordinal);
      if (flagAt < 0 || !entry.Contains(marker, StringComparison.Ordinal)) {
        continue;
      }
      var valueAt = flagAt + FLAG.Length;
      values.Add(entry[valueAt..entry.IndexOf(" }", valueAt, StringComparison.Ordinal)]);
    }
    return [.. values];
  }
}
