// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Analyzers;

namespace Whizbang.Generators.Tests.Analyzers;

/// <summary>
/// WHIZ901 (#2640): a request for the stream model of a model that has none. The generator registers one only for the
/// model of exactly one perspective keyed by a single stream, so any other request would fail when it is resolved.
/// </summary>
/// <docs>operations/diagnostics/whiz901</docs>
[Category("Analyzers")]
public class StreamModelRequestAnalyzerTests {
  private const string PRELUDE = """
using System;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace TestApp;

public record RowAdded : IEvent { [StreamId] public Guid ListId { get; init; } public string Owner { get; init; } = ""; }
public record RowsModel { [StreamId] public Guid ListId { get; init; } }
public class RowsPerspective : IPerspectiveFor<RowsModel, RowAdded> {
  public RowsModel Apply(RowsModel currentData, RowAdded @event) => currentData;
}

public record OwnerModel { [StreamId] public Guid Id { get; init; } }
public class OwnerPerspective : IGlobalPerspectiveFor<OwnerModel, string, RowAdded> {
  public string GetPartitionKey(RowAdded @event) => @event.Owner;
  public OwnerModel Apply(OwnerModel currentData, RowAdded @event) => currentData;
}

public record SharedModel { [StreamId] public Guid ListId { get; init; } }
public class FirstShared : IPerspectiveFor<SharedModel, RowAdded> {
  public SharedModel Apply(SharedModel currentData, RowAdded @event) => currentData;
}
public class SecondShared : IPerspectiveWithActionsFor<SharedModel, RowAdded> {
  public ApplyResult<SharedModel> Apply(SharedModel currentData, RowAdded @event) => currentData;
}

public record UnkeyedModel { public Guid ListId { get; init; } }
public class UnkeyedPerspective : IPerspectiveFor<UnkeyedModel, RowAdded> {
  public UnkeyedModel Apply(UnkeyedModel currentData, RowAdded @event) => currentData;
}

public record NoPerspectiveModel { [StreamId] public Guid ListId { get; init; } }

public static class Services {
  public static T Resolve<T>() => default!;
}

public abstract class AbstractPerspective : IPerspectiveFor<NoPerspectiveModel, RowAdded> {
  public abstract NoPerspectiveModel Apply(NoPerspectiveModel currentData, RowAdded @event);
}

""";

  private static async Task<List<string>> _messagesAsync(string body) {
    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<StreamModelRequestAnalyzer>(PRELUDE + body);
    var reported = diagnostics.Where(d => d.Id == "WHIZ901").ToList();
    foreach (var diagnostic in reported) {
      await Assert.That(diagnostic.Severity).IsEqualTo(DiagnosticSeverity.Warning);
    }
    return [.. reported.Select(d => d.GetMessage(CultureInfo.InvariantCulture))];
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_TheModelOfOneSingleStreamPerspective_ReportsNothingAsync() {
    var messages = await _messagesAsync("""
public class Reader(IStreamModel<RowsModel> rows) {
  private readonly IStreamModel<RowsModel> _rows = rows;
  public IStreamModel<RowsModel> Rows => _rows;
}
""");

    await Assert.That(messages).IsEmpty();
  }

  /// <summary>A model that gets its [StreamId] from a base class has a runner (#2746), so its stream model resolves.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AModelWithAnInheritedStreamId_ReportsNothingAsync() {
    var messages = await _messagesAsync("""
public record RowBase { [StreamId] public Guid ListId { get; init; } }
public record DerivedModel : RowBase;
public class DerivedPerspective : IPerspectiveFor<DerivedModel, RowAdded> {
  public DerivedModel Apply(DerivedModel currentData, RowAdded @event) => currentData;
}
public class Reader(IStreamModel<DerivedModel> rows) {
  public IStreamModel<DerivedModel> Rows { get; } = rows;
}
""");

    await Assert.That(messages).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AGlobalPerspectivesModel_ReportsWHIZ901NamingThePerspectiveAsync() {
    var messages = await _messagesAsync("""
public class Reader(IStreamModel<OwnerModel> owners) {
  public IStreamModel<OwnerModel> Owners { get; } = owners;
}
""");

    await Assert.That(messages).Count().IsEqualTo(2)
      .Because("the constructor parameter and the property each ask for it");
    await Assert.That(messages[0]).Contains("OwnerModel");
    await Assert.That(messages[0]).Contains("OwnerPerspective");
    await Assert.That(messages[0]).Contains("global");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AModelTwoPerspectivesMaintain_ReportsWHIZ901NamingBothAsync() {
    var messages = await _messagesAsync("""
public class Reader {
  private IStreamModel<SharedModel>? _shared;
  public void Set(IStreamModel<SharedModel> shared) => _shared = shared;
}
""");

    await Assert.That(messages).Count().IsEqualTo(2);
    await Assert.That(messages[0]).Contains("FirstShared");
    await Assert.That(messages[0]).Contains("SecondShared");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AModelWithNoStreamId_ReportsWHIZ901Async() {
    var messages = await _messagesAsync("""
public class Reader(IStreamModel<UnkeyedModel> rows) { }
""");

    await Assert.That(messages).Count().IsEqualTo(1);
    await Assert.That(messages[0]).Contains("[StreamId]");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AModelOfNoPerspective_ReportsWHIZ901Async() {
    var messages = await _messagesAsync("""
public class Reader {
  public object Read() => Services.Resolve<IStreamModel<NoPerspectiveModel>>();
}
""");

    await Assert.That(messages).Count().IsEqualTo(1);
    await Assert.That(messages[0]).Contains("no perspective");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AModelDeclaredInAnotherAssembly_IsLeftToThatAssemblyAsync() {
    var messages = await _messagesAsync("""
public class Reader(IStreamModel<System.Text.StringBuilder> other, IServiceProvider services) {
  public object? Read() => services.GetService(typeof(string));
  public T Get<T>() where T : notnull => Services.Resolve<T>();
}
""");

    await Assert.That(messages).IsEmpty()
      .Because("a model declared elsewhere is registered by the assembly that holds its perspective");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_ACompilationWithoutWhizbang_ReportsNothingAsync() {
    var compilation = CSharpCompilation.Create(
      "NoWhizbang",
      [CSharpSyntaxTree.ParseText("public class Plain { public System.Collections.Generic.List<int> Items { get; } = []; }")],
      [SharedMetadataReferences.FromFile(typeof(object).Assembly.Location)]);

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<StreamModelRequestAnalyzer>(compilation);

    await Assert.That(diagnostics.Where(d => d.Id == "WHIZ901")).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AProgramOfTopLevelStatements_AnalyzesWithoutFailingAsync() {
    // The entry point the compiler declares for top-level statements has a parameter (args) declared nowhere in the
    // source; the analyzer once read that parameter's location and threw on every application written this way.
    var library = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences(PRELUDE + """
public class Reader(IStreamModel<NoPerspectiveModel> rows);
""");
    var program = library
      .AddSyntaxTrees(CSharpSyntaxTree.ParseText("System.Console.WriteLine(args.Length);", (CSharpParseOptions)library.SyntaxTrees.First().Options))
      .WithOptions(library.Options.WithOutputKind(OutputKind.ConsoleApplication));

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<StreamModelRequestAnalyzer>(program);

    await Assert.That(diagnostics.Where(d => d.Id == "AD0001")).IsEmpty();
    await Assert.That(diagnostics.Count(d => d.Id == "WHIZ901")).IsEqualTo(1)
      .Because("the rest of the program is still analyzed");
  }
}
