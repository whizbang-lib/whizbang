// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Generators;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// WHIZ813: a perspective model's nested object or collection renamed with <c>[JsonPropertyName]</c>, which Entity
/// Framework ignores on a complex property, is an error at build time (#3139).
/// </summary>
/// <docs>operations/diagnostics/whiz813</docs>
[Category("Unit")]
[Category("Shard1")]
public class PerspectiveModelRenamedComplexMemberAnalyzerTests {
  private static string _source(string modelMembers, string perspective = "IPerspectiveFor<TestModel, TestEvent>") => $$"""
    using System;
    using System.Collections.Generic;
    using System.Text.Json.Serialization;

    namespace Whizbang.Core.Perspectives {
        public interface IPerspectiveFor<TModel> { }
        public interface IPerspectiveFor<TModel, TEvent1> : IPerspectiveFor<TModel> { }
    }

    namespace TestNamespace {
        public class Address { public string Street { get; set; } = ""; }
        public abstract class Shape { }

        public class TestModel {
    {{modelMembers}}
        }

        public record TestEvent(Guid Id);

        public class TestPerspective : Whizbang.Core.Perspectives.{{perspective}} {
            public TestModel Apply(TestModel? model, TestEvent evt) => model ?? new();
        }
    }
    """;

  [Test]
  public async Task ANestedObjectRenamedByAttribute_IsAnErrorAtTheMemberAsync() {
    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveModelRenamedComplexMemberAnalyzer>(
      _source("""        [JsonPropertyName("adr")] public Address Address { get; set; } = new();"""));

    await Assert.That(diagnostics).Count().IsEqualTo(1);
    await Assert.That(diagnostics[0].Id).IsEqualTo("WHIZ813");
    await Assert.That(diagnostics[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    var message = diagnostics[0].GetMessage(CultureInfo.InvariantCulture);
    await Assert.That(message).Contains("'Address' on perspective model 'TestModel'", StringComparison.Ordinal);
    await Assert.That(message).Contains("stores, reads and queries it as 'Address' while the atomic upsert writes 'adr'",
      StringComparison.Ordinal);
    await Assert.That(diagnostics[0].Location.SourceSpan.IsEmpty).IsFalse().Because("reported at the member, where it can be suppressed");
  }

  [Test]
  public async Task AScalarRenamedByAttribute_IsNotReportedAsync() {
    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveModelRenamedComplexMemberAnalyzer>(
      _source("""        [JsonPropertyName("nt")] public string Note { get; set; } = "";"""));

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  public async Task AModelStoredAsOneValue_IsNotReported_BecauseOnlyTheSerializerReadsItAsync() {
    // A polymorphic member routes the whole document to the opaque form, which Entity Framework reads through the
    // serializer: one set of names.
    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveModelRenamedComplexMemberAnalyzer>(_source("""
              [JsonPropertyName("adr")] public Address Address { get; set; } = new();
              public Shape? Shape { get; set; }
      """));

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  public async Task AModelOfTwoPerspectives_IsReportedOnceAsync() {
    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveModelRenamedComplexMemberAnalyzer>(
      _source("""        [JsonPropertyName("adr")] public Address Address { get; set; } = new();""") + """

      namespace TestNamespace {
          public class SecondPerspective : Whizbang.Core.Perspectives.IPerspectiveFor<TestModel, TestEvent> { }
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(1)
      .Because("the diagnostic is the member's: reported where it is declared, however many perspectives use the model");
  }

  [Test]
  public async Task ATypeThatIsNotAPerspective_IsNotReportedAsync() {
    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveModelRenamedComplexMemberAnalyzer>(
      _source("""        [JsonPropertyName("adr")] public Address Address { get; set; } = new();""", perspective: "IPerspectiveFor<TestModel>")
        .Replace("public class TestPerspective : Whizbang.Core.Perspectives.IPerspectiveFor<TestModel>", "public class TestPerspective", StringComparison.Ordinal));

    await Assert.That(diagnostics).IsEmpty();
  }
}
