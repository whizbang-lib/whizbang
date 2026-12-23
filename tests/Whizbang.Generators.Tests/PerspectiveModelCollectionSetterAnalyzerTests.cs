// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Whizbang.Generators.Tests;

/// <summary>
/// WHIZ206: a collection in a perspective model's document that has no setter, or only an init one, cannot be read by a
/// native AOT build on the Entity Framework driver (#3176).
/// </summary>
/// <remarks>
/// <para>
/// The generated configuration has Entity Framework fill a collection through its property, which masks
/// dotnet/efcore#40023 (a by-value field accessor that throws <c>BadImageFormatException</c>). It can only do that for a
/// collection it may assign outside an object initializer: for a get-only or init-only one it falls back to the backing
/// field. So the author is told to give it a setter, a private one being enough.
/// </para>
/// <para>
/// Only where it matters: a project that builds for native AOT (<c>EnableAotAnalyzer</c>, which <c>PublishAot</c> turns
/// on) and references the Entity Framework driver. A JIT build reads such a collection without the precompiler, and an
/// opaque document is read by the serializer, never member by member.
/// </para>
/// </remarks>
/// <docs>operations/diagnostics/whiz206</docs>
[Category("Analyzers")]
public class PerspectiveModelCollectionSetterAnalyzerTests {
  private static string _source(string members, string types = "") => $$"""
    using System;
    using System.Collections.Generic;
    using System.Collections.Immutable;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;

    namespace TestApp;

    {{types}}

    public record Noted([property: StreamId] Guid Id) : IEvent;

    public class LedgerModel {
      [StreamId] public Guid Id { get; set; }
    {{members}}
    }

    public class LedgerProjection : IPerspectiveFor<LedgerModel, Noted> {
      public LedgerModel Apply(LedgerModel currentData, Noted eventData) => currentData;
    }
    """;

  [RequiresAssemblyFiles]
  private static async Task<List<Diagnostic>> _whiz206Async(
      string source, bool efCore = true, string? enableAotAnalyzer = "true") {
    var compilation = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences(source);
    if (efCore) {
      compilation = compilation.AddReferences(CSharpCompilation.Create("Whizbang.Data.EFCore.Postgres").ToMetadataReference());
    }
    // EnableAotAnalyzer is made compiler-visible by the SDK's trimming and AOT analyzers (PublishAot turns it on), not by
    // the Whizbang packages, so it is added to what they declare rather than looked up among them.
    var options = MSBuildGlobalOptions.For();
    if (enableAotAnalyzer is not null) {
      options["build_property.EnableAotAnalyzer"] = enableAotAnalyzer;
    }
    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveModelCollectionSetterAnalyzer>(
      compilation, globalOptions: options);
    return [.. diagnostics.Where(d => d.Id == "WHIZ206")];
  }

  private static string _locatedAt(Diagnostic diagnostic) =>
    diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan);

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnInitOnlyList_IsReportedAtItsProperty_AdvisingASetterAsync() {
    var reported = await _whiz206Async(_source("public List<string> Tags { get; init; } = [];"));

    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(reported[0].Severity).IsEqualTo(DiagnosticSeverity.Warning);
    await Assert.That(_locatedAt(reported[0])).IsEqualTo("Tags");
    var message = reported[0].GetMessage(CultureInfo.InvariantCulture);
    await Assert.That(message).Contains("'Tags'");
    await Assert.That(message).Contains("'LedgerModel'");
    await Assert.That(message).Contains("init-only");
    await Assert.That(message).Contains("{ get; set; }")
      .Because("the warning names the shape that fixes it");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AGetOnlyList_IsReportedAsGetOnlyAsync() {
    var reported = await _whiz206Async(_source("""
        private readonly List<string> _tags = [];
        public List<string> Tags => _tags;
      """));

    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(reported[0].GetMessage(CultureInfo.InvariantCulture)).Contains("get-only");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ACollectionUnderANestedObjectOrInACollectionElement_IsNamedByItsPathAsync() {
    var reported = await _whiz206Async(_source(
      """
        public Address Ship { get; init; } = new();
        public List<LineItem> Items { get; set; } = [];
      """,
      """
      public class Address { public List<string> Lines { get; init; } = []; }
      public class LineItem { public IReadOnlyList<string> Notes { get; init; } = []; }
      """));

    var messages = reported.ConvertAll(d => d.GetMessage(CultureInfo.InvariantCulture));
    await Assert.That(messages).Count().IsEqualTo(2);
    await Assert.That(messages.Exists(m => m.Contains("'Ship.Lines'"))).IsTrue();
    await Assert.That(messages.Exists(m => m.Contains("'Items.Notes'"))).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ACollectionWithASetterOfAnyVisibility_ArraysAndDictionaries_AreNotReportedAsync() {
    var reported = await _whiz206Async(_source("""
        public List<string> Tags { get; set; } = [];
        public List<string> Labels { get; private set; } = [];
        public string[] Codes { get; init; } = [];
        public Dictionary<string, string> Attributes { get; init; } = new();
        public string Name { get; init; } = "";
      """));

    await Assert.That(reported).IsEmpty()
      .Because("Entity Framework fills an array and a dictionary as one value, never through a field accessor it reads");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnOpaqueModel_IsNotReportedAsync() {
    var reported = await _whiz206Async(_source(
      """
        public Shape? Main { get; set; }
        public List<string> Tags { get; init; } = [];
      """,
      "public abstract class Shape { public string Name { get; set; } = \"\"; }"));

    await Assert.That(reported).IsEmpty()
      .Because("a polymorphic model is stored as one serialized document, which Entity Framework never looks inside");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AFieldPromotedToAJsonbColumn_IsNotReportedAsync() {
    var reported = await _whiz206Async(_source("""
        [PhysicalField(ColumnType = "jsonb")]
        public List<string> Tags { get; init; } = [];
      """));

    await Assert.That(reported).IsEmpty()
      .Because("a field promoted to a jsonb column is left out of the document and read from its column");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AJitBuild_IsNotReportedAsync() {
    var withoutAot = await _whiz206Async(_source("public List<string> Tags { get; init; } = [];"), enableAotAnalyzer: null);
    var aotOff = await _whiz206Async(_source("public List<string> Tags { get; init; } = [];"), enableAotAnalyzer: "false");

    await Assert.That(withoutAot).IsEmpty()
      .Because("only a precompiled query reaches the field accessor; a JIT build reads the collection correctly");
    await Assert.That(aotOff).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AProjectWithoutTheEntityFrameworkDriver_IsNotReportedAsync() {
    var reported = await _whiz206Async(_source("public List<string> Tags { get; init; } = [];"), efCore: false);

    await Assert.That(reported).IsEmpty()
      .Because("the Dapper driver serializes every model whole");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AModelTwoPerspectivesProject_IsReportedOnceAsync() {
    var source = _source("public List<string> Tags { get; init; } = [];") + """

      public class SecondProjection : IPerspectiveFor<LedgerModel, Noted> {
        public LedgerModel Apply(LedgerModel currentData, Noted eventData) => currentData;
      }
      """;

    var reported = await _whiz206Async(source);

    await Assert.That(reported).Count().IsEqualTo(1);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AModelFromAReferencedAssembly_IsReportedAtThePerspectiveAsync() {
    var models = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences("""
      using System.Collections.Generic;
      namespace Models;
      public class LedgerModel {
        public List<string> Tags { get; init; } = [];
      }
      """).WithAssemblyName("Models").WithOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    await using var image = new MemoryStream();
    var emitted = models.Emit(image);
    await Assert.That(emitted.Success).IsTrue().Because("the model assembly has to compile to be referenced");
    var compilation = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences("""
        using System;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;
        using Models;
        namespace TestApp;
        public record Noted([property: StreamId] Guid Id) : IEvent;
        public class LedgerProjection : IPerspectiveFor<LedgerModel, Noted> {
          public LedgerModel Apply(LedgerModel currentData, Noted eventData) => currentData;
        }
        """)
      .AddReferences(MetadataReference.CreateFromImage(image.ToArray()),
        CSharpCompilation.Create("Whizbang.Data.EFCore.Postgres").ToMetadataReference());

    var options = MSBuildGlobalOptions.For();
    options["build_property.EnableAotAnalyzer"] = "true";
    var reported = (await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveModelCollectionSetterAnalyzer>(
      compilation, globalOptions: options)).Where(d => d.Id == "WHIZ206").ToList();

    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(_locatedAt(reported[0])).IsEqualTo("LedgerProjection")
      .Because("a property with no source in this compilation is reported at the perspective that projects its model");
  }
}
