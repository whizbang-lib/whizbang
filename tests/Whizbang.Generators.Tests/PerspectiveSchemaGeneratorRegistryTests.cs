// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;
using Whizbang.Generators.Shared.Utilities;

namespace Whizbang.Generators.Tests;

/// <summary>
/// Issue #1548: the driver-neutral schema generator emits the perspective registry payload the EF Core driver has
/// always written, and registers it at module load, so the Dapper driver can reconcile <c>wh_perspective_registry</c>
/// at startup. Without it, row retention on Dapper found no registered perspective and enrolled nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/PerspectiveSchemaGenerator.cs</code-under-test>
/// <code-under-test>src/Whizbang.Generators.Shared/Utilities/PerspectiveRegistryPayload.cs</code-under-test>
public partial class PerspectiveSchemaGeneratorRegistryTests {

  private const string NESTED_MODEL_SOURCE = """
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;

    namespace MyApp;

    public record OwnedEvent : IEvent;

    public static class Owner {
      public record Model {
        public string Id { get; init; } = "";
      }
    }

    public static class Holder {
      public class OwnerPerspective : IPerspectiveFor<Owner.Model, OwnedEvent> {
        public Owner.Model Apply(Owner.Model currentData, OwnedEvent eventData) => currentData;
      }
    }
    """;

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_NestedModel_EmitsTheRegistryPayloadInClrFormAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(NESTED_MODEL_SOURCE);

    var generated = GeneratorTestHelper.GetRequiredGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");
    var registryLine = _line(generated, "RegistryJson =");

    await Assert.That(registryLine).Contains("ClrTypeName\\\":\\\"MyApp.Owner+Model\\\"")
      .Because("the registry key is the model's CLR form, '+' for the nesting, the form the runtime looks it up by");
    await Assert.That(registryLine).Contains("PerspectiveName\\\":\\\"MyApp.Holder+OwnerPerspective\\\"")
      .Because("the perspective is named in the CLR form its cursors and snapshots carry");
    await Assert.That(registryLine).Contains("ServiceName\\\":\\\"TestAssembly\\\"")
      .Because("the service is the assembly that declares the perspective, as on the EF Core driver");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_RegistersThePayloadAtModuleLoadAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(NESTED_MODEL_SOURCE);

    var generated = GeneratorTestHelper.GetRequiredGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");

    await Assert.That(generated).Contains("[global::System.Runtime.CompilerServices.ModuleInitializer]");
    await Assert.That(generated)
      .Contains("global::Whizbang.Core.Perspectives.PerspectiveRegistryPayloads.Register(ServiceName, RegistryJson);")
      .Because("the Dapper driver reconciles what the host's assemblies registered, with no registration code of its own");
    await Assert.That(result.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsEmpty();
  }

  /// <summary>
  /// Issue #1874: the generated schema registers each table's model type at module load, so the Dapper driver can
  /// read the names the model declares from the serializer's metadata, with no reflection. Once per table: two
  /// perspectives of one model share its table.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_RegistersEachTablesModelTypeAtModuleLoadAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(NESTED_MODEL_SOURCE + """

      public class SecondOwnerPerspective : IPerspectiveFor<Owner.Model, OwnedEvent> {
        public Owner.Model Apply(Owner.Model currentData, OwnedEvent eventData) => currentData;
      }
      """);

    var generated = GeneratorTestHelper.GetRequiredGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");

    var registrations = generated.Split('\n')
      .Where(l => l.Contains("PerspectiveDocumentModels.Register(", StringComparison.Ordinal)).ToList();
    await Assert.That(registrations.Count).IsEqualTo(1);
    await Assert.That(registrations[0]).Contains("typeof(global::MyApp.Owner.Model)")
      .Because("the model is named as C# names it, so typeof compiles for a nested type");
    await Assert.That(result.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsEmpty();
  }

  /// <summary>
  /// Issue #2799: the generated schema records each table's two names, the read model's and its store's, at module load.
  /// A store shortened with a digest cannot be turned back into its read model's name, and the runtime names the
  /// store's indexes, side tables and schema key after the read model, so it resolves the name from this.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_RegistersEachTablesReadModelAndStoreNamesAtModuleLoadAsync() {
    var contract = "wh_per_" + new string('l', 50);
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(NESTED_MODEL_SOURCE.Replace(
      "  public record Model {", $"  [PerspectiveTable(\"{contract}\")]\n    public record Model {{", StringComparison.Ordinal) + """

      public class SecondOwnerPerspective : IPerspectiveFor<Owner.Model, OwnedEvent> {
        public Owner.Model Apply(Owner.Model currentData, OwnedEvent eventData) => currentData;
      }
      """);

    var generated = GeneratorTestHelper.GetRequiredGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");

    var registrations = generated.Split('\n')
      .Where(l => l.Contains("PerspectiveStoreNames.Register(", StringComparison.Ordinal)).Select(l => l.Trim()).ToList();
    await Assert.That(registrations).IsEquivalentTo([
      $"global::Whizbang.Core.Perspectives.PerspectiveStoreNames.Register(\"{contract}\", \"{PerspectiveTableNaming.StoreName(contract)}\");"])
      .Because("once per table: two perspectives of one model share its store");
    await Assert.That(PerspectiveTableNaming.StoreName(contract)).DoesNotEndWith(PerspectiveTableNaming.STORE_SUFFIX)
      .Because("precondition: the store's name is shortened with a digest");
    await Assert.That(result.Diagnostics.Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_UnnamedAssembly_NamesTheServiceUnknownAsync() {
    var result = GeneratorTestHelper.RunGeneratorOnUnnamedAssembly(new PerspectiveSchemaGenerator(), NESTED_MODEL_SOURCE);

    var generated = GeneratorTestHelper.GetRequiredGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");

    await Assert.That(_line(generated, "RegistryJson =")).Contains("ServiceName\\\":\\\"Unknown\\\"")
      .Because("the EF Core driver names an unnamed assembly's service the same way");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_RegistryTable_IsTheTableTheDdlCreatesAsync() {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveSchemaGenerator>(NESTED_MODEL_SOURCE);

    var generated = GeneratorTestHelper.GetRequiredGeneratedSource(result, "PerspectiveSchemas.g.sql.cs");
    var table = _tableName().Match(_line(generated, "RegistryJson =")).Groups[1].Value;

    await Assert.That(table).IsNotEmpty();
    await Assert.That(generated).Contains($"CREATE TABLE IF NOT EXISTS {table} (")
      .Because("the retention sweeps evict from the registry row's table, so it has to be the one this driver builds");
  }

  private static string _line(string source, string marker) =>
    source.Split('\n').FirstOrDefault(l => l.Contains(marker, StringComparison.Ordinal))
      ?? throw new InvalidOperationException($"The generated schema has no line containing '{marker}'.");

  [GeneratedRegex("TableName\\\\\":\\\\\"([a-z0-9_]+)\\\\\"")]
  private static partial Regex _tableName();
}
