// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Sagas.Generators;

namespace Whizbang.Generators.Tests.Sagas;

/// <summary>
/// A saga event's stream id, and the runner code generated for a perspective over it, are the same whether the
/// <c>[Saga]</c> and the perspective share a project or not (#2763).
/// </summary>
/// <remarks>
/// <para>
/// In one project the perspective generators read the compilation before the saga generator has run, so the saga's events
/// are unresolved and recognized by name (#2745). In two projects they read the events the saga generator emitted, from
/// the referenced assembly. Both layouts are built here from the same declaration: the separate one runs the saga generator
/// over the contracts compilation and references its output, as a consumer's contracts package is referenced.
/// </para>
/// <para>
/// The rule is the runtime's (<c>ISagaStreamEvent</c>): a saga event is stored on its saga's stream, <c>SagaId</c>, even
/// when the saga's event base declares a <c>[StreamId]</c> of its own. The generated <c>SagaId</c> says so with
/// <c>[StreamId(Override = true)]</c>, the framework's own way of replacing an inherited stream id (#1833).
/// </para>
/// </remarks>
/// <docs>fundamentals/sagas/whizbang-sagas#stream-key</docs>
[Category("SourceGenerators")]
[Category("Sagas")]
[Category("Perspectives")]
public class SagaEventStreamIdLayoutTests {

  private const string BASE_WITH_STREAM_ID = """
namespace MyApp.Sagas {
  public class AppEventBase : Whizbang.Core.IEvent {
    [Whizbang.Core.StreamId] public System.Guid TenantStreamId { get; set; }
    public System.Guid MessageId { get; set; }
  }

  [Whizbang.Sagas.Saga<AppEventBase>("landing", GenerateService = false, AbandonAfter = "1.00:00:00")]
  public partial class LandingSaga { }
}

""";

  private const string DEFAULT_BASE = """
namespace Whizbang.Sagas {
  public class SagaEventBase : Whizbang.Core.IEvent {
    public System.Guid MessageId { get; set; }
  }
}

namespace MyApp.Sagas {
  [Whizbang.Sagas.Saga("landing", GenerateService = false, AbandonAfter = "1.00:00:00")]
  public partial class LandingSaga { }
}

""";

  private const string PERSPECTIVE = """
namespace MyApp.Projections {
  public class RunModel {
    [Whizbang.Core.StreamId] public System.Guid RunId { get; set; }
  }

  public class RunProjection : Whizbang.Core.Perspectives.IPerspectiveFor<RunModel, MyApp.Sagas.LandingSaga.CompletedEvent> {
    public RunModel Apply(RunModel currentData, MyApp.Sagas.LandingSaga.CompletedEvent @event) => currentData;
  }
}

""";

  private static readonly Dictionary<string, string> _noOptions = [];

  private static readonly string[] _sagaIdExtractor = [
    "private static string ExtractStreamId(global::MyApp.Sagas.LandingSaga.CompletedEvent @event) {",
    "return @event.SagaId.ToString();",
  ];

  private sealed record Layout(GeneratorDriverRunResult Discovery, GeneratorDriverRunResult Runner);

  /// <summary>The saga and the perspective in one project: the perspective generators see the events before they exist.</summary>
  [RequiresAssemblyFiles]
  private static Layout _oneProject(string saga) {
    var compilation = GeneratorTestHelper.CreateCompilation(SagaGeneratorAbandonAfterTests.ATTRIBUTES + saga + PERSPECTIVE);
    return new Layout(
      GeneratorTestHelper.RunGenerator<PerspectiveDiscoveryGenerator>(compilation, _noOptions),
      GeneratorTestHelper.RunGenerator<PerspectiveRunnerGenerator>(compilation, _noOptions));
  }

  /// <summary>The saga in a contracts project the perspective's project references, as built events.</summary>
  [RequiresAssemblyFiles]
  private static Layout _twoProjects(string saga) {
    var contracts = GeneratorTestHelper.CreateCompilation(SagaGeneratorAbandonAfterTests.ATTRIBUTES + saga, "Contracts");
    _ = CSharpGeneratorDriver.Create(new SagaGenerator()).RunGeneratorsAndUpdateCompilation(contracts, out var withEvents, out _);
    var service = GeneratorTestHelper.CreateCompilation(PERSPECTIVE).AddReferences(withEvents.ToMetadataReference());
    return new Layout(
      GeneratorTestHelper.RunGenerator<PerspectiveDiscoveryGenerator>(service, _noOptions),
      GeneratorTestHelper.RunGenerator<PerspectiveRunnerGenerator>(service, _noOptions));
  }

  /// <summary>Every generated stream-id extractor, line by line: what the runner reads each event's stream from.</summary>
  private static string[] _extractors(GeneratorDriverRunResult runner) =>
    [.. runner.Results.SelectMany(r => r.GeneratedSources)
      .SelectMany(s => s.SourceText.ToString().Split('\n'))
      .Select(line => line.Trim())
      .Where(line => line.StartsWith("private static string ExtractStreamId(", StringComparison.Ordinal)
                  || line.StartsWith("return @event.", StringComparison.Ordinal))];

  private static string[] _streamIdErrors(GeneratorDriverRunResult discovery) =>
    [.. discovery.Diagnostics.Where(d => d.Id is "WHIZ030" or "WHIZ031").Select(d => d.Id)];

  /// <summary>
  /// A saga whose event base declares its own <c>[StreamId]</c>: in both layouts the event's stream id is <c>SagaId</c>,
  /// nothing is reported, and the runner reads it from the same property.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task SagaWithAnEventBaseStreamId_IsStoredOnSagaId_InBothLayoutsAsync() {
    var one = _oneProject(BASE_WITH_STREAM_ID);
    var two = _twoProjects(BASE_WITH_STREAM_ID);

    await Assert.That(_streamIdErrors(two.Discovery)).IsEmpty()
      .Because("the generated SagaId replaces the base's stream id on purpose; a saga event belongs to its saga");
    await Assert.That(_streamIdErrors(one.Discovery)).IsEmpty();
    await Assert.That(_extractors(two.Runner)).IsEquivalentTo(_sagaIdExtractor);
    await Assert.That(_extractors(one.Runner)).IsEquivalentTo(_extractors(two.Runner))
      .Because("one saga declaration means one stream id, and one generated runner, whatever the layout");
  }

  /// <summary>A saga on the default event base: the same stream id and the same runner code in both layouts.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task SagaOnTheDefaultEventBase_GeneratesTheSameRunner_InBothLayoutsAsync() {
    var one = _oneProject(DEFAULT_BASE);
    var two = _twoProjects(DEFAULT_BASE);

    await Assert.That(_streamIdErrors(one.Discovery)).IsEmpty();
    await Assert.That(_streamIdErrors(two.Discovery)).IsEmpty();
    await Assert.That(_extractors(two.Runner)).Contains("return @event.SagaId.ToString();");
    await Assert.That(_extractors(one.Runner)).IsEquivalentTo(_extractors(two.Runner));
  }

  /// <summary>
  /// The generated <c>SagaId</c> replaces an inherited stream id with <c>Override = true</c>, and is a plain stream id
  /// where the base has none to replace.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_SagaIdOverridesTheEventBasesStreamId_OnlyWhereTheBaseHasOneAsync() {
    var withBase = GeneratorTestHelper.GetGeneratedSource(
      GeneratorTestHelper.RunGenerator<SagaGenerator>(SagaGeneratorAbandonAfterTests.ATTRIBUTES + BASE_WITH_STREAM_ID), "MyApp.Sagas.LandingSaga.g.cs")!;
    var plain = GeneratorTestHelper.GetGeneratedSource(
      GeneratorTestHelper.RunGenerator<SagaGenerator>(SagaGeneratorAbandonAfterTests.ATTRIBUTES + DEFAULT_BASE), "MyApp.Sagas.LandingSaga.g.cs")!;

    await Assert.That(withBase).Contains("[global::Whizbang.Core.StreamId(Override = true)] public global::System.Guid SagaId { get; set; }");
    await Assert.That(withBase).DoesNotContain("[global::Whizbang.Core.StreamId] public global::System.Guid SagaId");
    await Assert.That(plain).Contains("[global::Whizbang.Core.StreamId] public global::System.Guid SagaId { get; set; }");
    await Assert.That(plain).DoesNotContain("Override = true");
  }

  /// <summary>
  /// The base's stream id is found wherever it is declared: on a type the event base derives from, or on a constructor
  /// parameter. A generic declaration whose base has none at any level gets the plain stream id.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task Generator_FindsTheBasesStreamId_AtAnyLevel_OnAPropertyOrAParameterAsync() {
    const string inherited = """
namespace MyApp.Sagas {
  public class RootEvent : Whizbang.Core.IEvent {
    public RootEvent() { }
    public RootEvent([Whizbang.Core.StreamId] System.Guid tenantStreamId) { }
  }
  public class AppEventBase : RootEvent { }

  [Whizbang.Sagas.Saga<AppEventBase>("landing", GenerateService = false, AbandonAfter = "1.00:00:00")]
  public partial class LandingSaga { }
}
""";
    const string none = """
namespace MyApp.Sagas {
  public class RootEvent : Whizbang.Core.IEvent { public System.Guid MessageId { get; set; } }
  public class AppEventBase : RootEvent { }

  [Whizbang.Sagas.Saga<AppEventBase>("landing", GenerateService = false, AbandonAfter = "1.00:00:00")]
  public partial class LandingSaga { }
}
""";

    var overriding = GeneratorTestHelper.GetGeneratedSource(
      GeneratorTestHelper.RunGenerator<SagaGenerator>(SagaGeneratorAbandonAfterTests.ATTRIBUTES + inherited), "MyApp.Sagas.LandingSaga.g.cs")!;
    var plain = GeneratorTestHelper.GetGeneratedSource(
      GeneratorTestHelper.RunGenerator<SagaGenerator>(SagaGeneratorAbandonAfterTests.ATTRIBUTES + none), "MyApp.Sagas.LandingSaga.g.cs")!;

    await Assert.That(overriding).Contains("[global::Whizbang.Core.StreamId(Override = true)] public global::System.Guid SagaId");
    await Assert.That(plain).Contains("[global::Whizbang.Core.StreamId] public global::System.Guid SagaId");
    await Assert.That(plain).DoesNotContain("Override = true");
  }
}
