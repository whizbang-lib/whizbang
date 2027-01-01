// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.CodeFixes;
using Whizbang.Sagas.Generators;

namespace Whizbang.Generators.Tests.Sagas;

/// <summary>
/// Every saga declares how long a run may go without an outcome (#2693, decision 13 of the closing-the-books design): a
/// <c>[Saga]</c> without <c>AbandonAfter</c>, or with one that is not a positive duration, fails the build with WHIZ038,
/// and a valid one is parsed at build time and registered from a module initializer. The code fix inserts a placeholder
/// that is itself not a duration, so the build stays red until a real timeframe is written.
/// </summary>
/// <remarks>
/// The attributes are declared inline, as in <c>SagaRecoveryReceptorDiscoveryTests</c>: the generator keys on metadata
/// names, so a declaration in the right namespace is what it reads.
/// </remarks>
/// <code-under-test>src/Whizbang.Sagas.Generators/SagaGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators.CodeFixes/SagaAbandonAfterCodeFixProvider.cs</code-under-test>
[Category("SourceGenerators")]
[Category("Sagas")]
public class SagaGeneratorAbandonAfterTests {

  internal const string ATTRIBUTES = """
namespace Whizbang.Sagas {
  [System.AttributeUsage(System.AttributeTargets.Class)]
  public sealed class SagaAttribute : System.Attribute {
    public SagaAttribute(string sagaName) { SagaName = sagaName; }
    public string SagaName { get; }
    public bool IncludeHooks { get; init; } = true;
    public bool GenerateService { get; init; } = true;
    public string? AbandonAfter { get; init; }
    public SagaProgressDisposition Progress { get; init; }
  }

  [System.AttributeUsage(System.AttributeTargets.Class)]
  public sealed class SagaAttribute<TBase> : System.Attribute where TBase : class {
    public SagaAttribute(string sagaName) { SagaName = sagaName; }
    public string SagaName { get; }
    public bool IncludeHooks { get; init; } = true;
    public bool GenerateService { get; init; } = true;
    public string? AbandonAfter { get; init; }
    public SagaProgressDisposition Progress { get; init; }
  }

  public enum SagaProgressDisposition { Delete = 0, Archive = 1, Keep = 2 }

  [System.Flags]
  public enum SagaContinuationTriggers { None = 0, Completed = 1, CompletedWithFailures = 2, Failed = 4, Canceled = 8, Abandoned = 16, RanToTheEnd = 3 }

  [System.AttributeUsage(System.AttributeTargets.Class, AllowMultiple = true)]
  public sealed class ContinuesWithAttribute : System.Attribute {
    public ContinuesWithAttribute(string sagaName, SagaContinuationTriggers trigger = SagaContinuationTriggers.RanToTheEnd) { }
  }

  public enum SagaOutcome { Commit = 1, Rollback = 2 }

  [System.AttributeUsage(System.AttributeTargets.Class)]
  public sealed class SignalsOutcomeAttribute : System.Attribute {
    public SagaOutcome OnCompletedWithFailures { get; init; } = SagaOutcome.Rollback;
  }
}

""";

  private const string MISSING =
    "Saga 'Import' must declare AbandonAfter: how long a run may go without an outcome before it is abandoned and rolled back (for example AbandonAfter = \"1.00:00:00\" for one day)";

  internal static GeneratorDriverRunResult Run(string sagas) =>
    GeneratorTestHelper.RunGenerator<SagaGenerator>(ATTRIBUTES + "namespace MyApp.Sagas {\n" + sagas + "\n}\n");

  private static Diagnostic[] _whiz038(GeneratorDriverRunResult result) => [.. result.Diagnostics.Where(d => d.Id == "WHIZ038")];

  /// <summary>
  /// A saga with no <c>AbandonAfter</c> fails the build with WHIZ038, an error pointing at its <c>[Saga]</c> attribute,
  /// and its types are still generated so the build reports the one thing to fix.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandon-timeframe-required</docs>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_SagaWithoutAbandonAfter_ReportsTheErrorAsync() {
    var result = Run("""[global::Whizbang.Sagas.Saga("Import")] public partial class ImportSaga { }""");

    var error = _whiz038(result).Single();
    await Assert.That(error.Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(error.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo(MISSING);
    await Assert.That(error.Descriptor.Title.ToString(System.Globalization.CultureInfo.InvariantCulture)).IsEqualTo("Saga declares no abandon timeframe");
    await Assert.That((await error.Location.SourceTree!.GetTextAsync()).ToString(error.Location.SourceSpan)).StartsWith("global::Whizbang.Sagas.Saga(\"Import\")");
    var generated = GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.ImportSaga.g.cs");
    await Assert.That(generated).Contains("class InitiatedEvent");
    await Assert.That(generated).DoesNotContain("SagaAbandonRegistry").Because("there is no timeframe to register");
  }

  /// <summary>A declared value that is not a duration in the invariant <c>d.hh:mm:ss</c> form is the second message.</summary>
  /// <param name="declared">The declared value.</param>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandon-timeframe-required</docs>
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("two days")]
  [Arguments("d.hh:mm:ss")]
  [Arguments("1 day")]
  public async Task Generator_AbandonAfterNotADuration_ReportsTheErrorAsync(string declared) {
    var result = Run($$"""[global::Whizbang.Sagas.Saga("Import", AbandonAfter = "{{declared}}")] public partial class ImportSaga { }""");

    await Assert.That(_whiz038(result).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .IsEqualTo($"Saga 'Import' AbandonAfter '{declared}' is not a duration in the form d.hh:mm:ss");
  }

  /// <summary>A duration of zero or less is the third message.</summary>
  /// <param name="declared">The declared value.</param>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandon-timeframe-required</docs>
  [Test]
  [RequiresAssemblyFiles]
  [Arguments("00:00:00")]
  [Arguments("-1.00:00:00")]
  public async Task Generator_AbandonAfterZeroOrNegative_ReportsTheErrorAsync(string declared) {
    var result = Run($$"""[global::Whizbang.Sagas.Saga("Import", AbandonAfter = "{{declared}}")] public partial class ImportSaga { }""");

    await Assert.That(_whiz038(result).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .IsEqualTo("Saga 'Import' AbandonAfter must be greater than zero");
  }

  /// <summary>
  /// A valid timeframe is parsed at build time into ticks and registered from a module initializer, whatever else the
  /// attribute says, including for a saga with no generated service; the generic form registers the same way.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandon-timeframe-required</docs>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_AbandonAfter_IsRegisteredByTheModuleInitializerAsync() {
    var result = Run("""
      [global::Whizbang.Sagas.Saga("Import", IncludeHooks = true, AbandonAfter = "2.00:00:00", GenerateService = false)] public partial class ImportSaga { }
      public class Base { }
      [global::Whizbang.Sagas.Saga<Base>("Approve", AbandonAfter = "00:30:00")] public partial class ApproveSaga { }
      """);

    await Assert.That(result.Diagnostics).IsEmpty();
    var import = GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.ImportSaga.g.cs")!;
    // The registration itself is the module initializer, not merely beside one: other registrations in the same file
    // carry the attribute too.
    var registration = import.IndexOf("internal static void RegisterAbandonAfter()", StringComparison.Ordinal);
    await Assert.That(registration).IsGreaterThan(0);
    await Assert.That(import[..registration].TrimEnd()).EndsWith("[global::System.Runtime.CompilerServices.ModuleInitializer]");
    await Assert.That(import).Contains(
      "global::Whizbang.Sagas.SagaAbandonRegistry.Register(\"Import\", global::System.TimeSpan.FromTicks(" + TimeSpan.FromDays(2).Ticks + "L));");
    await Assert.That(import).DoesNotContain("class Service").Because("GenerateService = false still registers the timeframe");
    var approve = GeneratorTestHelper.GetGeneratedSource(result, "MyApp.Sagas.ApproveSaga.g.cs")!;
    await Assert.That(approve).Contains("Register(\"Approve\", global::System.TimeSpan.FromTicks(" + TimeSpan.FromMinutes(30).Ticks + "L));");
    await Assert.That(approve).Contains(": global::MyApp.Sagas.Base, global::Whizbang.Sagas.ISagaInitiatedEvent");
  }

  /// <summary>
  /// The code fix inserts <c>AbandonAfter = "d.hh:mm:ss"</c>; the placeholder is not a duration, so the build stays red
  /// with WHIZ038's second message until a real timeframe replaces it, and goes green once one does.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-abandon-timeframe-required</docs>
  [Test]
  [RequiresAssemblyFiles]
  public async Task CodeFix_InsertsThePlaceholder_AndTheBuildStaysRedUntilItIsSetAsync() {
    const string saga = """[global::Whizbang.Sagas.Saga("Import", IncludeHooks = false)] public partial class ImportSaga { }""";
    var diagnostic = _whiz038(Run(saga)).Single();

    var fixedSaga = await _applyFixAsync(saga, diagnostic);

    await Assert.That(fixedSaga).Contains("Saga(\"Import\", IncludeHooks = false, AbandonAfter = \"d.hh:mm:ss\")");
    await Assert.That(_whiz038(Run(fixedSaga)).Single().GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .IsEqualTo("Saga 'Import' AbandonAfter 'd.hh:mm:ss' is not a duration in the form d.hh:mm:ss");
    await Assert.That(_whiz038(Run(fixedSaga.Replace("d.hh:mm:ss", "1.00:00:00", StringComparison.Ordinal)))).IsEmpty();
  }

  /// <summary>
  /// The fix is offered only where it can add the declaration: not for an attribute that already names AbandonAfter
  /// (its value is fixed by hand), and not for a location outside an attribute. An attribute written with no argument
  /// list gets one.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task CodeFix_OfferedOnlyWhereItCanAddTheDeclarationAsync() {
    var provider = new SagaAbandonAfterCodeFixProvider();
    const string declared = """[global::Whizbang.Sagas.Saga("Import", AbandonAfter = "x")] public partial class ImportSaga { }""";
    const string bare = "[Whizbang.Sagas.Saga] public partial class ImportSaga { }";

    await Assert.That(provider.FixableDiagnosticIds).IsEquivalentTo(["WHIZ038"]);
    await Assert.That(provider.GetFixAllProvider()).IsEqualTo(WellKnownFixAllProviders.BatchFixer);
    await Assert.That(await _actionsAsync(declared, _ => _whiz038(Run(declared)).Single().Location)).IsEmpty();
    await Assert.That(await _actionsAsync(declared, root => root.DescendantNodes().OfType<ClassDeclarationSyntax>().Last().Identifier.GetLocation())).IsEmpty();
    var bareFixed = await _applyFixAsync(bare, Diagnostic.Create(
      new DiagnosticDescriptor("WHIZ038", "t", "m", "c", DiagnosticSeverity.Error, true),
      await _attributeLocationAsync(bare)));
    await Assert.That(bareFixed).Contains("Whizbang.Sagas.Saga(AbandonAfter = \"d.hh:mm:ss\")");
  }

  private static async Task<Location> _attributeLocationAsync(string saga) {
    var root = await CSharpSyntaxTree.ParseText(_wrap(saga)).GetRootAsync();
    return root.DescendantNodes().OfType<AttributeSyntax>().Last().GetLocation();
  }

  private static string _wrap(string saga) => ATTRIBUTES + "namespace MyApp.Sagas {\n" + saga + "\n}\n";

  private static async Task<List<CodeAction>> _actionsAsync(string saga, Func<SyntaxNode, Location> at) {
    var document = _document(saga);
    var root = (await document.GetSyntaxRootAsync())!;
    var actions = new List<CodeAction>();
    var diagnostic = Diagnostic.Create(new DiagnosticDescriptor("WHIZ038", "t", "m", "c", DiagnosticSeverity.Error, true), at(root));
    await new SagaAbandonAfterCodeFixProvider().RegisterCodeFixesAsync(
      new CodeFixContext(document, diagnostic, (action, _) => actions.Add(action), CancellationToken.None));
    return actions;
  }

  /// <summary>Applies the fix to the saga declaration and returns the declaration as the fix left it.</summary>
  private static async Task<string> _applyFixAsync(string saga, Diagnostic diagnostic) {
    var document = _document(saga);
    var actions = new List<CodeAction>();
    // The diagnostic came from a run over the same text, so its span lands on the same attribute in this document.
    var located = Diagnostic.Create(diagnostic.Descriptor, Location.Create((await document.GetSyntaxTreeAsync())!, diagnostic.Location.SourceSpan));
    await new SagaAbandonAfterCodeFixProvider().RegisterCodeFixesAsync(
      new CodeFixContext(document, located, (action, _) => actions.Add(action), CancellationToken.None));
    var operations = await actions.Single().GetOperationsAsync(CancellationToken.None);
    var changed = operations.OfType<ApplyChangesOperation>().Single().ChangedSolution.GetDocument(document.Id)!;
    var text = (await changed.GetTextAsync()).ToString();
    var start = text.IndexOf("namespace MyApp.Sagas {\n", StringComparison.Ordinal) + "namespace MyApp.Sagas {\n".Length;
    return text[start..text.LastIndexOf("\n}", StringComparison.Ordinal)];
  }

  [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope", Justification = "The workspace lives as long as the document the test reads.")]
  private static Document _document(string saga) {
    var workspace = new AdhocWorkspace();
    return workspace.AddProject("Sagas", LanguageNames.CSharp)
      .WithMetadataReferences([SharedMetadataReferences.FromFile(typeof(object).Assembly.Location)])
      .AddDocument("Sagas.cs", SourceText.From(_wrap(saga)));
  }
}
