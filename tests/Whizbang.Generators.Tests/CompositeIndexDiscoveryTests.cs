// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

extern alias shared;

using System.Collections.Immutable;

using Microsoft.CodeAnalysis;

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using CompositeIndexSql = shared::Whizbang.Generators.Shared.Models.CompositeIndexSql;
using JsonIndexDiscovery = shared::Whizbang.Generators.Shared.Models.JsonIndexDiscovery;

namespace Whizbang.Generators.Tests;

/// <summary>
/// What <c>[PerspectiveIndex]</c> discovery makes of each shape of declaration.
/// </summary>
/// <remarks>
/// The end-to-end case proves a well-formed declaration reaches the DDL. These cover the branches it
/// does not: the options read from named arguments, and the four ways a declaration resolves to
/// nothing. The last group matters most, because the safe answer there is to emit no index at all --
/// a composite missing one of its columns is a different index, and one that silently answered fewer
/// filters would be worse than none.
/// </remarks>
/// <code-under-test>src/Whizbang.Generators.Shared/Models/JsonIndexDiscovery.cs</code-under-test>
[Category("SourceGenerators")]
public class CompositeIndexDiscoveryTests {

  /// <summary>Compiles a model carrying <paramref name="declarations"/> and discovers its composites.</summary>
  private static ImmutableArray<shared::Whizbang.Generators.Shared.Models.CompositeIndexInfo> _discover(
      string declarations, string properties) {
    var source = $$"""
      using System;
      using Whizbang.Core.Perspectives;

      namespace Probe;

      {{declarations}}
      public class ProbeModel {
      {{properties}}
      }
      """;

    var compilation = GeneratorTestHelper.CreateCompilation(source);

    // Every case below asserts on an empty or single-element result, which is also what discovery
    // answers for a source that did not compile -- so an unbound attribute would pass all of them
    // while proving nothing. Fail on it here instead.
    var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
    if (errors.Length > 0) {
      throw new InvalidOperationException(
        $"the probe source did not compile: {string.Join("; ", errors.Select(e => e.ToString()))}");
    }

    var model = compilation.GetTypeByMetadataName("Probe.ProbeModel")!;

    return JsonIndexDiscovery.CompositesFrom(model);
  }

  /// <summary>
  /// A strong id in a composite is built over the expression its queries compare, as its own index is (#2560).
  /// </summary>
  /// <remarks>
  /// A strong id had no cast before, so a composite naming one was dropped whole: there is no earlier composite over
  /// another expression to replace.
  /// </remarks>
  [Test]
  public async Task AStrongIdInAComposite_IsBuiltOverTheExpressionItsQueriesCompareAsync() {
    var found = _discover(
      """
      [Whizbang.Core.WhizbangId]
      public readonly partial struct OrderId;

      [PerspectiveIndex("OrderId", "Rank")]
      """,
      """
        public OrderId OrderId { get; init; }
        public int Rank { get; init; }
      """);

    await Assert.That(found).Count().IsEqualTo(1);
    await Assert.That(found[0].Elements[0].Element).IsEqualTo(
      "((CASE WHEN (data ->> 'OrderId') LIKE '{%' THEN jsonb_extract_path_text((data ->> 'OrderId')::jsonb, 'Value') "
      + "ELSE (data ->> 'OrderId') END)::uuid)");
    await Assert.That(found[0].Elements[1].Element).IsEqualTo("((data ->> 'Rank')::integer)");
  }

  [Test]
  public async Task AnExplicitlyNonUniqueDeclaration_IsNotUniqueAsync() {
    var found = _discover(
      """[PerspectiveIndex("Tenant", "Kind", Unique = false)]""",
      """
        public string Tenant { get; init; } = "";
        public string Kind { get; init; } = "";
      """);

    await Assert.That(found).Count().IsEqualTo(1);
    await Assert.That(found[0].Unique).IsFalse()
      .Because("Unique = false is read as written, not as a flag whose presence alone means unique");
  }

  [Test]
  public async Task ADeclaredNameAndUniqueness_AreReadFromTheDeclarationAsync() {
    var found = _discover(
      """[PerspectiveIndex("Tenant", "Kind", Name = "idx_chosen", Unique = true)]""",
      """
        public string Tenant { get; init; } = "";
        public string Kind { get; init; } = "";
      """);

    await Assert.That(found).Count().IsEqualTo(1);
    await Assert.That(found[0].Name).IsEqualTo("idx_chosen")
      .Because("a declared name has to survive discovery, or naming an index does nothing.");
    await Assert.That(found[0].Unique).IsTrue();
    await Assert.That(CompositeIndexSql.Name(found[0], "probe")).IsEqualTo("idx_chosen")
      .Because("and the declared name wins over the derived one.");
  }

  /// <summary>
  /// A method other than btree reaches the statement, and nothing else does.
  /// </summary>
  /// <remarks>
  /// Btree is the default and is deliberately left unwritten, so an index that never asked for a
  /// method produces the statement it has always produced rather than a differently spelled one
  /// that CREATE INDEX IF NOT EXISTS would treat as the same index anyway.
  /// </remarks>
  [Test]
  public async Task AnIndexMethodReachesTheStatement_AndBtreeStaysUnwrittenAsync() {
    var gin = _discover(
      """[PerspectiveIndex("Payload", Method = PerspectiveIndexMethod.Gin, OperatorClass = "jsonb_path_ops")]""",
      """
        public string Payload { get; init; } = "";
      """);

    await Assert.That(gin).Count().IsEqualTo(1);

    var statement = CompositeIndexSql.CreateStatement(gin[0], "public.wh_per_probe", "probe");
    await Assert.That(statement).Contains("USING gin")
      .Because("a containment filter over a document is the shape btree cannot serve at all");
    await Assert.That(statement).Contains("jsonb_path_ops")
      .Because("the operator class is what makes the index smaller and faster for that shape");

    var plain = _discover("""[PerspectiveIndex("Payload")]""", """
        public string Payload { get; init; } = "";
      """);

    await Assert.That(CompositeIndexSql.CreateStatement(plain[0], "public.wh_per_probe", "probe"))
      .DoesNotContain("USING")
      .Because("an index that never asked for a method has to keep the statement it already had");
  }

  /// <summary>
  /// An expression covers what a property name cannot reach, and follows the named properties.
  /// </summary>
  [Test]
  public async Task AnExpressionIsIndexed_AfterThePropertiesItAccompaniesAsync() {
    var found = _discover(
      """[PerspectiveIndex("Tenant", Expressions = ["(data ->> 'Kind')"])]""",
      """
        public string Tenant { get; init; } = "";
      """);

    await Assert.That(found).Count().IsEqualTo(1);

    var statement = CompositeIndexSql.CreateStatement(found[0], "public.wh_per_probe", "probe");
    await Assert.That(statement).Contains("(data ->> 'Kind')")
      .Because("a value that is not a property of the model has no name to be reached by");

    var tenant = statement.IndexOf("Tenant", StringComparison.Ordinal);
    var kind = statement.IndexOf("(data ->> 'Kind')", StringComparison.Ordinal);
    await Assert.That(tenant).IsLessThan(kind)
      .Because("a composite answers a filter on a leading subset, so the declared order is the "
             + "contract and the properties lead");
  }

  [Test]
  public async Task APromotedPropertysDeclaredColumnName_IsWhatTheIndexUsesAsync() {
    var found = _discover(
      """[PerspectiveIndex("Tenant")]""",
      """
        [PhysicalField(ColumnName = "tenant_key")]
        public Guid Tenant { get; init; }
      """);

    await Assert.That(found).Count().IsEqualTo(1);
    await Assert.That(found[0].Elements[0].Element).IsEqualTo("\"tenant_key\"")
      .Because("the index has to name the column the property was actually promoted to, not the one "
             + "the naming convention would have produced.");
  }

  /// <summary>A promoted property with no declared name falls to the convention.</summary>
  [Test]
  public async Task APromotedPropertyWithoutADeclaredName_UsesTheConventionAsync() {
    var found = _discover(
      """[PerspectiveIndex("TenantId")]""",
      """
        [PhysicalField]
        public Guid TenantId { get; init; }
      """);

    await Assert.That(found[0].Elements[0].Element).IsEqualTo("\"tenant_id\"");
  }

  /// <summary>A property the model does not have means no index.</summary>
  /// <remarks>
  /// Dropped whole rather than emitted without it. This is also the case that is not yet reported as
  /// a build diagnostic, which the attribute's documentation says plainly.
  /// </remarks>
  [Test]
  public async Task AnUnknownProperty_MeansNoIndexAsync() {
    var found = _discover(
      """[PerspectiveIndex("Tenant", "Misspelled")]""",
      """
        public string Tenant { get; init; } = "";
      """);

    await Assert.That(found).IsEmpty()
      .Because("a composite missing one of its columns is a different index, so emitting it partially "
             + "would answer fewer filters than declared while looking correct.");
  }

  /// <summary>A property whose type cannot carry an index means no index either.</summary>
  [Test]
  public async Task APropertyWhoseTypeCannotBeIndexed_MeansNoIndexAsync() {
    var found = _discover(
      """[PerspectiveIndex("Tenant", "Payload")]""",
      """
        public string Tenant { get; init; } = "";
        public object Payload { get; init; } = new();
      """);

    await Assert.That(found).IsEmpty()
      .Because("an index has to be built from an immutable expression, and a type with no cast has "
             + "none -- so there is nothing to build the element from.");
  }

  [Test]
  public async Task ADeclarationNamingNoProperties_MeansNoIndexAsync() {
    var found = _discover(
      "[PerspectiveIndex]",
      """
        public string Tenant { get; init; } = "";
      """);

    await Assert.That(found).IsEmpty()
      .Because("an index over no properties is not an index; emitting one would be a syntax error in "
             + "the middle of the schema pass.");
  }

  [Test]
  public async Task AModelWithNoDeclarations_HasNoCompositesAsync() {
    var found = _discover(string.Empty, """
        public string Tenant { get; init; } = "";
      """);

    await Assert.That(found).IsEmpty();
  }

  /// <summary>
  /// A null model answers with nothing, which every one of these helpers has to do.
  /// </summary>
  /// <remarks>
  /// The semantic model returns null for a type it could not resolve, which happens for real:
  /// mid-edit source in the IDE, or a model referencing a type from an assembly that failed to load.
  /// </remarks>
  /// <summary>A declaration whose arguments do not bind names no properties, so it is no index.</summary>
  /// <remarks>
  /// An analyzer runs on source mid-edit, where <c>[PerspectiveIndex(1, 2)]</c> is a compile error the
  /// author has not fixed yet. The compiler still resolves the attribute class but binds no constructor,
  /// so the declaration carries no arguments at all. Discovery reads that as "names nothing" and skips
  /// it, rather than indexing nothing or failing the whole compilation.
  /// </remarks>
  [Test]
  public async Task ADeclarationWhoseArgumentsDoNotBind_IsNoIndexAsync() {
    var compilation = GeneratorTestHelper.CreateCompilation("""
      using Whizbang.Core.Perspectives;

      namespace Probe;

      [PerspectiveIndex(1, 2)]
      public class ProbeModel {
        public string Tenant { get; init; } = "";
      }
      """);
    var model = compilation.GetTypeByMetadataName("Probe.ProbeModel")!;
    var declaration = model.GetAttributes().Single();

    await Assert.That(declaration.AttributeClass!.Name).IsEqualTo("PerspectiveIndexAttribute");
    await Assert.That(declaration.ConstructorArguments).IsEmpty()
      .Because("this is the shape under test: the class resolves, the constructor does not");
    await Assert.That(JsonIndexDiscovery.CompositesFrom(model)).IsEmpty();
  }

  [Test]
  public async Task ANullModel_HasNoCompositesAsync() {
    await Assert.That(JsonIndexDiscovery.CompositesFrom(null)).IsEmpty();
  }

  /// <summary>And a null declaration has no name rather than throwing.</summary>
  [Test]
  public async Task ANullDeclaration_HasNoNameAsync() {
    await Assert.That(CompositeIndexSql.Name(null!, "probe")).IsEmpty()
      .Because("the renderer is reached from a generator, where throwing fails a whole compilation "
             + "rather than skipping one index.");
  }
}
