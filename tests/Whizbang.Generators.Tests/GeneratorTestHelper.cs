// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Helper class for testing source generators.
/// Provides utilities to compile source code and run generators.
/// </summary>
public static class GeneratorTestHelper {
  /// <summary>
  /// Runs a source generator against the provided source code.
  /// </summary>
  /// <typeparam name="TGenerator">The type of generator to run</typeparam>
  /// <param name="source">The C# source code to compile</param>
  /// <param name="additionalFiles">Optional (path, content) pairs surfaced to the generator as AdditionalFiles
  /// (e.g. a .whizbang/pinned-type-ledger.json consumed via AdditionalTextsProvider). Null/empty means none.</param>
  /// <returns>The generator driver result containing generated sources and diagnostics</returns>
  [RequiresAssemblyFiles()]
  public static GeneratorDriverRunResult RunGenerator<TGenerator>(
      string source, (string path, string? content)[]? additionalFiles = null)
      where TGenerator : IIncrementalGenerator, new() {

    // Parse the source code
    var syntaxTree = CSharpSyntaxTree.ParseText(source);

    var references = _defaultReferences();

    // Create compilation
    var compilation = CSharpCompilation.Create(
        assemblyName: "TestAssembly",
        syntaxTrees: [syntaxTree],
        references: references,
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );

    // Create generator instance
    var generator = new TGenerator();

    // Create generator driver, surfacing any AdditionalFiles (e.g. the pinned-type ledger) to the generator.
    var driver = additionalFiles is { Length: > 0 }
        ? CSharpGeneratorDriver.Create(
            generators: [generator.AsSourceGenerator()],
            additionalTexts: [.. additionalFiles.Select(f => (AdditionalText)new TestAdditionalText(f.path, f.content))])
        : CSharpGeneratorDriver.Create([generator.AsSourceGenerator()], additionalTexts: null, parseOptions: null, optionsProvider: null);

    // Run the generator
    driver = (CSharpGeneratorDriver)driver.RunGenerators(compilation);

    // Get the results
    return driver.GetRunResult();
  }

  /// <summary>
  /// Runs a source generator over one source file at <paramref name="filePath"/>, compiled with the build's path map
  /// (<c>-pathmap</c>, which ContinuousIntegrationBuild sets so the repository root reads <c>/_/</c>). Two builds of
  /// one commit from different directories must produce the same output (#2484).
  /// </summary>
  [RequiresAssemblyFiles()]
  public static GeneratorDriverRunResult RunGenerator<TGenerator>(
      string source, string filePath, IEnumerable<KeyValuePair<string, string>> pathMap)
      where TGenerator : IIncrementalGenerator, new() {
    var syntaxTree = CSharpSyntaxTree.ParseText(source, path: filePath);
    var resolver = new SourceFileResolver([], baseDirectory: null, [.. pathMap]);
    var compilation = CSharpCompilation.Create(
        assemblyName: "TestAssembly",
        syntaxTrees: [syntaxTree],
        references: _defaultReferences(),
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary).WithSourceReferenceResolver(resolver));
    var driver = CSharpGeneratorDriver.Create([new TGenerator().AsSourceGenerator()], additionalTexts: null, parseOptions: null, optionsProvider: null);
    return driver.RunGenerators(compilation).GetRunResult();
  }

  /// <summary>
  /// Runs a source generator against the provided source code with custom analyzer options.
  /// </summary>
  /// <typeparam name="TGenerator">The type of generator to run</typeparam>
  /// <param name="source">The C# source code to compile</param>
  /// <param name="globalOptions">Global analyzer options (e.g., MSBuild properties)</param>
  /// <returns>The generator driver result containing generated sources and diagnostics</returns>
  [RequiresAssemblyFiles()]
  public static GeneratorDriverRunResult RunGenerator<TGenerator>(
      string source,
      Dictionary<string, string> globalOptions)
      where TGenerator : IIncrementalGenerator, new() {

    // Parse the source code
    var syntaxTree = CSharpSyntaxTree.ParseText(source);

    // Get references to assemblies we need
    var references = new List<MetadataReference>();

    // Add reference to System.Runtime and other basic assemblies
    var assemblyPath = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
    references.Add(SharedMetadataReferences.FromFile(typeof(object).Assembly.Location));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Runtime.dll")));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Collections.dll")));
    // ImmutableList<T> and friends: without it a source naming one compiles to an error type, and a test about how
    // an immutable collection is judged passes without the type ever being resolved (#2112).
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Collections.Immutable.dll")));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Linq.dll")));
    // IQueryable lives in these two, not in System.Linq. Without them a source using it still parses,
    // so a generator test over a queryable-returning surface finds no symbol and reports nothing
    // generated, which reads exactly like a generator that declined to emit.
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Linq.Expressions.dll")));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Linq.Queryable.dll")));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.ComponentModel.Primitives.dll")));

    // Add reference to System.Text.Json (for [JsonPolymorphic], [JsonDerivedType], etc.)
    references.Add(SharedMetadataReferences.FromFile(typeof(System.Text.Json.JsonSerializer).Assembly.Location));

    // Add reference to Whizbang.Core (for ICommand, IEvent, etc.)
    try {
      var coreAssembly = System.Reflection.Assembly.Load("Whizbang.Core");
      references.Add(SharedMetadataReferences.FromFile(coreAssembly.Location));
    } catch {
      var coreAssemblyPath = Path.Combine(
          Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!,
          "Whizbang.Core.dll"
      );
      if (File.Exists(coreAssemblyPath)) {
        references.Add(SharedMetadataReferences.FromFile(coreAssemblyPath));
      }
    }

    // Create compilation
    var compilation = CSharpCompilation.Create(
        assemblyName: "TestAssembly",
        syntaxTrees: [syntaxTree],
        references: references,
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );

    // Create generator instance
    var generator = new TGenerator();

    // Create options provider
    var optionsProvider = new TestAnalyzerConfigOptionsProvider(globalOptions);

    // Create generator driver with options provider
    var driver = CSharpGeneratorDriver.Create(
        generators: [generator.AsSourceGenerator()],
        optionsProvider: optionsProvider
    );

    // Run the generator
    driver = (CSharpGeneratorDriver)driver.RunGenerators(compilation);

    // Get the results
    return driver.GetRunResult();
  }

  /// <summary>
  /// Runs a source generator over a compilation the test built itself (for one that references an assembly the
  /// standard helpers do not), with the given global options.
  /// </summary>
  public static GeneratorDriverRunResult RunGenerator<TGenerator>(
      CSharpCompilation compilation, Dictionary<string, string> globalOptions)
      where TGenerator : IIncrementalGenerator, new() =>
    CSharpGeneratorDriver.Create(
        generators: [new TGenerator().AsSourceGenerator()],
        optionsProvider: new TestAnalyzerConfigOptionsProvider(globalOptions))
      .RunGenerators(compilation)
      .GetRunResult();

  /// <summary>Minimal in-memory <see cref="AdditionalText"/> for supplying AdditionalFiles content in tests.</summary>
  private sealed class TestAdditionalText(string path, string? content) : AdditionalText {
    public override string Path { get; } = path;
    public override SourceText? GetText(System.Threading.CancellationToken cancellationToken = default)
      => content is null ? null : SourceText.From(content);
  }

  /// <summary>
  /// Gets the generated source by file name from the generator result.
  /// Checks both GeneratedSources (for all files including SQL, JSON, etc.) and GeneratedTrees (C# syntax trees).
  /// </summary>
  /// <remarks>
  /// Null means the generators ran and did not write that file. A run in which a generator threw has no answer to
  /// that question, because a generator that throws emits nothing, so it throws naming the file and carrying what
  /// the generator threw (#1942): returned as null, it read as "not generated" and failed later as a
  /// <see cref="NullReferenceException"/> that had discarded the cause.
  /// </remarks>
  public static string? GetGeneratedSource(GeneratorDriverRunResult result, string fileName) {
    ArgumentNullException.ThrowIfNull(result);
    _throwIfAnyGeneratorFailed(result, $"so the run has no {fileName}");

    // First try GeneratedSources (works for all file types including SQL, JSON, etc.)
    foreach (var generatorResult in result.Results) {
      var source = generatorResult.GeneratedSources
          .FirstOrDefault(s => Path.GetFileName(s.HintName) == fileName);
      if (source.SourceText != null) {
        return source.SourceText.ToString();
      }
    }

    // Fall back to GeneratedTrees (C# syntax trees only)
    return result.GeneratedTrees
        .FirstOrDefault(t => Path.GetFileName(t.FilePath) == fileName)
        ?.ToString();
  }

  /// <summary>
  /// The code a generated perspective runner runs: the runner file and the runner base it derives from, which holds the
  /// runner logic every perspective shares and is Whizbang.Core source (#2401, #2469). Null when the run wrote no such
  /// runner.
  /// </summary>
  /// <remarks>
  /// For an assertion about that shared logic, which a runner used to repeat in full. An assertion about what one
  /// perspective varies reads the runner file alone, through <see cref="GetGeneratedSource"/>.
  /// </remarks>
  public static string? GetRunnerSource(GeneratorDriverRunResult result, string runnerFileName) {
    var runner = GetGeneratedSource(result, runnerFileName);
    return runner is null ? null : runner + "\n" + RunnerBaseSource();
  }

  /// <summary>
  /// The source of Whizbang.Core's perspective runner base (#2469), the runner logic every generated runner derives,
  /// embedded into this assembly at build time so no test reads a file at run time.
  /// </summary>
  public static string RunnerBaseSource() {
    using var stream = typeof(GeneratorTestHelper).Assembly.GetManifestResourceStream("WhizbangCore/PerspectiveRunnerBase.cs")
        ?? throw new InvalidOperationException("The runner base source is not embedded (see Whizbang.Generators.Tests.csproj).");
    using var reader = new StreamReader(stream);
    return reader.ReadToEnd();
  }

  /// <summary>
  /// Gets a generated source the test needs, failing with a message that names it when the run did not write it.
  /// </summary>
  /// <remarks>
  /// For a test that reads into the file it asks for: a missing file then fails here, naming the file and listing
  /// what the run did write, instead of as a <see cref="NullReferenceException"/> wherever the test first touches it.
  /// </remarks>
  public static string GetRequiredGeneratedSource(GeneratorDriverRunResult result, string fileName) {
    var source = GetGeneratedSource(result, fileName);
    if (source is not null) {
      return source;
    }
    var written = result.Results
      .SelectMany(r => r.GeneratedSources)
      .Select(s => Path.GetFileName(s.HintName))
      .Order(StringComparer.Ordinal)
      .ToList();
    throw new InvalidOperationException(
      $"The generators ran without error and wrote no {fileName}. They wrote: "
      + (written.Count == 0 ? "nothing." : string.Join(", ", written) + "."));
  }

  /// <summary>
  /// Gets all generated sources from the generator result.
  /// </summary>
  public static IEnumerable<(string FileName, string Source)> GetAllGeneratedSources(GeneratorDriverRunResult result) {
    return result.GeneratedTrees
        .Select(t => (Path.GetFileName(t.FilePath), t.ToString()));
  }

  /// <summary>
  /// Creates a simple compilation from source code for testing Roslyn symbol APIs.
  /// </summary>
  /// <param name="source">The C# source code to compile</param>
  /// <param name="assemblyName">Optional assembly name (defaults to "TestAssembly")</param>
  /// <returns>A CSharpCompilation that can be used to get type symbols</returns>
  public static CSharpCompilation CreateCompilation(string source, string assemblyName = "TestAssembly") {
    // Parse the source code
    var syntaxTree = CSharpSyntaxTree.ParseText(source);

    // Get references to basic assemblies
    var references = new List<MetadataReference>();
    var assemblyPath = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
    references.Add(SharedMetadataReferences.FromFile(typeof(object).Assembly.Location));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Runtime.dll")));
    // ImmutableList<T> and friends, which are not in the core library: without the reference a source naming one
    // compiles to an error type, and a test about how it is judged passes without the type ever being resolved (#2112).
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Collections.Immutable.dll")));
    // Whizbang.Core too, so a source can carry the framework's own attributes rather than a
    // look-alike declared beside it. Discovery matches an attribute by its display name, so a
    // hand-rolled copy passes while proving nothing about the real one.
    _addWhizbangCore(references);

    // Create compilation
    return CSharpCompilation.Create(
        assemblyName: assemblyName,
        syntaxTrees: [syntaxTree],
        references: references,
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );
  }

  /// <summary>Adds a reference to Whizbang.Core, by name first and then from beside the tests.</summary>
  private static void _addWhizbangCore(List<MetadataReference> references) {
    try {
      var coreAssembly = System.Reflection.Assembly.Load("Whizbang.Core");
      references.Add(SharedMetadataReferences.FromFile(coreAssembly.Location));
    } catch (FileNotFoundException) {
      var coreAssemblyPath = Path.Combine(
          Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!,
          "Whizbang.Core.dll"
      );
      if (File.Exists(coreAssemblyPath)) {
        references.Add(SharedMetadataReferences.FromFile(coreAssemblyPath));
      }
    }
  }

  /// <summary>
  /// Runs a generator over a compilation that has no assembly name, against the full set of
  /// references the test process carries (framework, EF Core, Whizbang).
  /// </summary>
  /// <remarks>
  /// <see cref="Compilation.AssemblyName"/> is nullable: a host can create a compilation without
  /// one, and every generator that derives a namespace or a type key from it carries a fallback.
  /// The ordinary helpers always name the assembly, so only this one reaches those fallbacks.
  /// </remarks>
  [RequiresAssemblyFiles()]
  public static GeneratorDriverRunResult RunGeneratorOnUnnamedAssembly(
      IIncrementalGenerator generator, string source, (string path, string? content)[]? additionalFiles = null) {
    ArgumentNullException.ThrowIfNull(generator);
    var compilation = CSharpCompilation.Create(
        assemblyName: null,
        syntaxTrees: [CSharpSyntaxTree.ParseText(source)],
        references: _fullFrameworkReferences(),
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );
    var driver = CSharpGeneratorDriver.Create(
        generators: [generator.AsSourceGenerator()],
        additionalTexts: [.. (additionalFiles ?? []).Select(f => (AdditionalText)new TestAdditionalText(f.path, f.content))]);
    var result = driver.RunGenerators(compilation).GetRunResult();
    _throwIfAnyGeneratorFailed(result);
    return result;
  }

  /// <summary>
  /// Runs a source generator and returns the ERROR diagnostics of the resulting compilation
  /// (original source + every generated tree). Unlike <see cref="GeneratorDriverRunResult.Diagnostics"/>,
  /// which only carries the generator's own diagnostics, this surfaces downstream compile errors in the
  /// GENERATED code — e.g. a populator that assigns a <c>Guid?</c> value to a <c>string?</c> property.
  /// References the full shared-framework assembly set (plus Whizbang.Core) so a clean baseline compiles
  /// and the only remaining errors come from the generated output.
  /// </summary>
  [RequiresAssemblyFiles()]
  public static ImmutableArray<Diagnostic> GetGeneratedCompilationErrors<TGenerator>(
      string source, (string path, string? content)[]? additionalFiles = null)
      where TGenerator : IIncrementalGenerator, new() =>
    GetGeneratedCompilationErrors([new TGenerator()], source, additionalFiles);

  /// <summary>
  /// The same, for several generators at once.
  /// </summary>
  /// <remarks>
  /// A generator whose output references a sibling generator's output does not compile on its own: the
  /// harness has to run the siblings too, or the caller is left comparing one broken compile against
  /// another and calling the absence of a difference a pass. Running the real set instead lets a test
  /// assert the thing it means, which is that the generated code compiles.
  /// </remarks>
  [RequiresAssemblyFiles()]
  public static ImmutableArray<Diagnostic> GetGeneratedCompilationErrors(
      IReadOnlyList<IIncrementalGenerator> generators,
      string source,
      (string path, string? content)[]? additionalFiles = null) {
    ArgumentNullException.ThrowIfNull(generators);

    var syntaxTree = CSharpSyntaxTree.ParseText(source);
    var compilation = CSharpCompilation.Create(
        assemblyName: "TestAssembly",
        syntaxTrees: [syntaxTree],
        references: _fullFrameworkReferences(),
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );

    var driver = CSharpGeneratorDriver.Create(
        generators: [.. generators.Select(static g => g.AsSourceGenerator())],
        additionalTexts: [.. (additionalFiles ?? [])
            .Select(f => (AdditionalText)new TestAdditionalText(f.path, f.content))]);
    var ran = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out _);

    _throwIfAnyGeneratorFailed(ran.GetRunResult());

    return [.. outputCompilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)];
  }

  /// <summary>
  /// Runs one generator over a named compilation against the full reference set (framework, Whizbang.Core) and
  /// any further references, and returns the run result with the compilation it produced.
  /// </summary>
  /// <remarks>
  /// A test of a second assembly compiles the first with the generator, emits it, and passes the image here, so
  /// the second sees the first's types as metadata, the way a consumer sees a package.
  /// </remarks>
  /// <param name="generator">The generator to run.</param>
  /// <param name="source">The compilation's only source file.</param>
  /// <param name="assemblyName">The compilation's assembly name.</param>
  /// <param name="additionalReferences">References beyond the full set, or null.</param>
  /// <returns>The run result and the compilation with the generated sources added.</returns>
  [RequiresAssemblyFiles()]
  public static (GeneratorDriverRunResult Result, Compilation Output) RunGeneratorWithFullReferences(
      IIncrementalGenerator generator,
      string source,
      string assemblyName = "TestAssembly",
      IEnumerable<MetadataReference>? additionalReferences = null) {
    ArgumentNullException.ThrowIfNull(generator);
    return RunGeneratorsWithFullReferences([generator], source, assemblyName, additionalReferences);
  }

  /// <summary>
  /// The same, for several generators at once, so a generator whose output references a sibling's (a strong id's
  /// <c>From</c>, say) is compiled with that sibling's output too.
  /// </summary>
  /// <param name="generators">The generators to run.</param>
  /// <param name="source">The compilation's only source file.</param>
  /// <param name="assemblyName">The compilation's assembly name.</param>
  /// <param name="additionalReferences">References beyond the full set, or null.</param>
  /// <param name="additionalFiles">Additional files the generators read (a pinned-type ledger, say), or null.</param>
  /// <returns>The run result and the compilation with the generated sources added.</returns>
  [RequiresAssemblyFiles()]
  public static (GeneratorDriverRunResult Result, Compilation Output) RunGeneratorsWithFullReferences(
      IReadOnlyList<IIncrementalGenerator> generators,
      string source,
      string? assemblyName = "TestAssembly",
      IEnumerable<MetadataReference>? additionalReferences = null,
      (string path, string? content)[]? additionalFiles = null) {
    ArgumentNullException.ThrowIfNull(generators);
    var references = _fullFrameworkReferences();
    references.AddRange(additionalReferences ?? []);
    var compilation = CSharpCompilation.Create(
        assemblyName: assemblyName,
        syntaxTrees: [CSharpSyntaxTree.ParseText(source)],
        references: references,
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
    );
    var ran = CSharpGeneratorDriver.Create(
            generators: [.. generators.Select(static g => g.AsSourceGenerator())],
            additionalTexts: [.. (additionalFiles ?? []).Select(f => (AdditionalText)new TestAdditionalText(f.path, f.content))])
        .RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
    var result = ran.GetRunResult();
    _throwIfAnyGeneratorFailed(result);
    return (result, output);
  }

  /// <summary>
  /// A compilation of several source files against the full reference set (framework, Whizbang.Core), for a test whose
  /// subject spans files (a partial type) or that emits one assembly for another to reference.
  /// </summary>
  /// <param name="assemblyName">The compilation's assembly name.</param>
  /// <param name="sources">The source files, one syntax tree each.</param>
  /// <returns>The compilation.</returns>
  [RequiresAssemblyFiles()]
  public static CSharpCompilation CreateCompilationWithFullReferences(string assemblyName, params string[] sources) =>
    CSharpCompilation.Create(
        assemblyName: assemblyName,
        syntaxTrees: [.. sources.Select(static source => CSharpSyntaxTree.ParseText(source))],
        references: _fullFrameworkReferences(),
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

  /// <summary>
  /// Turns a generator that threw into a loud failure instead of a clean compile.
  /// </summary>
  /// <remarks>
  /// A generator that throws emits nothing, and the driver keeps the exception in its own run result
  /// rather than in the compilation, so the compilation handed back is the one the caller started with
  /// and its error list is empty. Every caller of this helper reads an empty error list as "the
  /// generated code is valid", so without this the two states -- nothing was wrong, and nothing ran --
  /// are the same answer. A develop run failed with one half of a comparison reporting zero errors
  /// against the other's three, and the harness had discarded the only record of why.
  /// </remarks>
  private static void _throwIfAnyGeneratorFailed(GeneratorDriverRunResult result) =>
    _throwIfAnyGeneratorFailed(result,
      "so the compilation carries no errors and would otherwise have been reported as a clean compile");

  /// <summary>The same, saying what the caller would otherwise have concluded from the empty run.</summary>
  private static void _throwIfAnyGeneratorFailed(GeneratorDriverRunResult result, string consequence) {
    foreach (var generatorResult in result.Results) {
      if (generatorResult.Exception is null) {
        continue;
      }
      var name = generatorResult.Generator.GetGeneratorType().Name;
      throw new InvalidOperationException(
        $"The generator {name} threw instead of generating. It emitted no source, {consequence}.",
        generatorResult.Exception);
    }
  }

  /// <summary>
  /// Compiles <paramref name="source"/> with <paramref name="generator"/> the way a consumer build does, with the
  /// interceptors feature turned on for <paramref name="interceptorsNamespace"/> and the given MSBuild global options
  /// (null: none set, the default configuration), emits the result and loads it.
  /// </summary>
  /// <param name="generator">The generator to run.</param>
  /// <param name="source">The compilation's only source file.</param>
  /// <param name="interceptorsNamespace">The namespace the build enables interceptors in.</param>
  /// <param name="globalOptions">MSBuild global options, or null for none.</param>
  /// <returns>The loaded assembly.</returns>
  /// <exception cref="InvalidOperationException">The compilation, generated code included, does not compile.</exception>
  [RequiresAssemblyFiles()]
  public static System.Reflection.Assembly CompileAndLoadWithInterceptors(
      IIncrementalGenerator generator,
      string source,
      string interceptorsNamespace,
      Dictionary<string, string>? globalOptions = null) {
    ArgumentNullException.ThrowIfNull(generator);
    var parseOptions = CSharpParseOptions.Default
      .WithLanguageVersion(LanguageVersion.Preview)
      .WithFeatures([new KeyValuePair<string, string>("InterceptorsNamespaces", interceptorsNamespace)]);
    var compilation = CSharpCompilation.Create(
        assemblyName: "InterceptedProbe" + Guid.CreateVersion7().ToString("N"),
        syntaxTrees: [CSharpSyntaxTree.ParseText(source, parseOptions, path: "/probe/Probe.cs")],
        references: _fullFrameworkReferences(),
        options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    var driver = CSharpGeneratorDriver.Create(
        generators: [generator.AsSourceGenerator()],
        parseOptions: parseOptions,
        optionsProvider: new TestAnalyzerConfigOptionsProvider(globalOptions ?? []));
    var ran = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _);
    _throwIfAnyGeneratorFailed(ran.GetRunResult());
    using var image = new MemoryStream();
    var emitted = output.Emit(image);
    if (!emitted.Success) {
      throw new InvalidOperationException(
        "The intercepted probe does not compile: "
        + string.Join(Environment.NewLine, emitted.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)));
    }
    return System.Reflection.Assembly.Load(image.ToArray());
  }

  /// <summary>
  /// Builds a reference set covering the entire shared framework (via the trusted-platform-assemblies list)
  /// plus Whizbang.Core, so a snippet + its generated code can be compiled without hunting facade assemblies.
  /// </summary>
  private static List<MetadataReference> _fullFrameworkReferences() {
    var references = new List<MetadataReference>();

    var trustedAssemblies = (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? string.Empty;
    references.AddRange(trustedAssemblies.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
      .Where(File.Exists)
      .Select(path => SharedMetadataReferences.FromFile(path)));

    // Whizbang.Core is a project reference (not a platform assembly) — add it explicitly for the
    // message/attribute types the generated populator and registry reference.
    try {
      var coreAssembly = System.Reflection.Assembly.Load("Whizbang.Core");
      references.Add(SharedMetadataReferences.FromFile(coreAssembly.Location));
    } catch {
      var coreAssemblyPath = Path.Combine(
          Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!,
          "Whizbang.Core.dll"
      );
      if (File.Exists(coreAssemblyPath)) {
        references.Add(SharedMetadataReferences.FromFile(coreAssemblyPath));
      }
    }

    return references;
  }

  /// <summary>
  /// Test implementation of AnalyzerConfigOptionsProvider for passing MSBuild properties to generators.
  /// </summary>
  private sealed class TestAnalyzerConfigOptionsProvider(Dictionary<string, string> globalOptions) : AnalyzerConfigOptionsProvider {
    private readonly Dictionary<string, string> _globalOptions = globalOptions;

    public override AnalyzerConfigOptions GlobalOptions =>
        new TestAnalyzerConfigOptions(_globalOptions);

    public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) =>
        TestAnalyzerConfigOptions.Empty;

    public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) =>
        TestAnalyzerConfigOptions.Empty;
  }

  /// <summary>
  /// Test implementation of AnalyzerConfigOptions.
  /// </summary>
  private sealed class TestAnalyzerConfigOptions(Dictionary<string, string> options) : AnalyzerConfigOptions {
    private readonly Dictionary<string, string> _options = options;

    public static readonly TestAnalyzerConfigOptions Empty =
        new([]);

    public override bool TryGetValue(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value) {
      return _options.TryGetValue(key, out value!);
    }
  }

  /// <summary>
  /// The references every default generator run compiles against: the runtime, System.Text.Json and the Whizbang
  /// assemblies the generators look for.
  /// </summary>
  [RequiresAssemblyFiles()]
  private static List<MetadataReference> _defaultReferences() {
    var references = new List<MetadataReference>();

    // Add reference to System.Runtime and other basic assemblies
    var assemblyPath = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
    references.Add(SharedMetadataReferences.FromFile(typeof(object).Assembly.Location));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Runtime.dll")));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Collections.dll")));
    // ImmutableList<T> and friends: without it a source naming one compiles to an error type, and a test about how
    // an immutable collection is judged passes without the type ever being resolved (#2112).
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Collections.Immutable.dll")));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Linq.dll")));
    // IQueryable lives in these two, not in System.Linq. Without them a source using it still parses,
    // so a generator test over a queryable-returning surface finds no symbol and reports nothing
    // generated, which reads exactly like a generator that declined to emit.
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Linq.Expressions.dll")));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.Linq.Queryable.dll")));
    references.Add(SharedMetadataReferences.FromFile(Path.Combine(assemblyPath, "System.ComponentModel.Primitives.dll")));

    // Add reference to System.Text.Json (for [JsonPolymorphic], [JsonDerivedType], etc.)
    references.Add(SharedMetadataReferences.FromFile(typeof(System.Text.Json.JsonSerializer).Assembly.Location));

    // Add reference to Whizbang.Core (for ICommand, IEvent, etc.)
    // Load by name since it's referenced by this test project
    try {
      var coreAssembly = System.Reflection.Assembly.Load("Whizbang.Core");
      references.Add(SharedMetadataReferences.FromFile(coreAssembly.Location));
    } catch {
      // If assembly can't be loaded, try to find it in current directory
      var coreAssemblyPath = Path.Combine(
          Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!,
          "Whizbang.Core.dll"
      );
      if (File.Exists(coreAssemblyPath)) {
        references.Add(SharedMetadataReferences.FromFile(coreAssemblyPath));
      }
    }

    // Add reference to Whizbang.Transports.HotChocolate (for GraphQLLensAttribute)
    try {
      var hotChocolateAssembly = System.Reflection.Assembly.Load("Whizbang.Transports.HotChocolate");
      references.Add(SharedMetadataReferences.FromFile(hotChocolateAssembly.Location));
    } catch {
      var hotChocolateAssemblyPath = Path.Combine(
          Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!,
          "Whizbang.Transports.HotChocolate.dll"
      );
      if (File.Exists(hotChocolateAssemblyPath)) {
        references.Add(SharedMetadataReferences.FromFile(hotChocolateAssemblyPath));
      }
    }

    // Add reference to Whizbang.Transports.FastEndpoints (for RestLensAttribute)
    try {
      var fastEndpointsAssembly = System.Reflection.Assembly.Load("Whizbang.Transports.FastEndpoints");
      references.Add(SharedMetadataReferences.FromFile(fastEndpointsAssembly.Location));
    } catch {
      var fastEndpointsAssemblyPath = Path.Combine(
          Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!,
          "Whizbang.Transports.FastEndpoints.dll"
      );
      if (File.Exists(fastEndpointsAssemblyPath)) {
        references.Add(SharedMetadataReferences.FromFile(fastEndpointsAssemblyPath));
      }
    }

    // Add reference to Whizbang.Transports.Mutations (for CommandEndpointAttribute)
    try {
      var mutationsAssembly = System.Reflection.Assembly.Load("Whizbang.Transports.Mutations");
      references.Add(SharedMetadataReferences.FromFile(mutationsAssembly.Location));
    } catch {
      var mutationsAssemblyPath = Path.Combine(
          Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location)!,
          "Whizbang.Transports.Mutations.dll"
      );
      if (File.Exists(mutationsAssemblyPath)) {
        references.Add(SharedMetadataReferences.FromFile(mutationsAssemblyPath));
      }
    }
    return references;
  }
}
