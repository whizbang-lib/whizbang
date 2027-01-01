// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// A perspective over the events a <c>[Saga]</c> declaration generates, in the same project as the declaration
/// (#2745).
///
/// <para>Source generators never observe each other's output: the saga generator emits the nested event classes, and
/// <see cref="PerspectiveDiscoveryGenerator"/>, reading the same pre-generation compilation, sees each of them as an
/// unresolved type with no <c>[StreamId]</c>. It reported WHIZ030 for every one, so a consumer had to move the saga
/// declaration into a separate project to build at all. These tests keep both in one compilation, exactly as a
/// single-project consumer has them.</para>
/// </summary>
/// <docs>fundamentals/sagas/whizbang-sagas</docs>
[Category("SourceGenerators")]
[Category("Perspectives")]
[Category("Saga")]
public class PerspectiveDiscoverySagaEventTests {

  /// <summary>
  /// The saga attribute surface plus the default event base, declared inline so the test compiles without a reference
  /// to Whizbang.Sagas. The attribute is matched by metadata name, so an in-source declaration is indistinguishable
  /// from the shipped one.
  /// </summary>
  private const string SAGA_SURFACE = """
using System;
using Whizbang.Core;
using Whizbang.Core.Perspectives;

namespace Whizbang.Sagas {
  public class SagaEventBase : IEvent {
    public Guid MessageId { get; set; }
  }

  [AttributeUsage(AttributeTargets.Class)]
  public sealed class SagaAttribute : Attribute {
    public SagaAttribute(string name) { Name = name; }
    public string Name { get; }
  }

  [AttributeUsage(AttributeTargets.Class)]
  public sealed class SagaAttribute<TEventBase> : Attribute where TEventBase : class, IEvent, new() {
    public SagaAttribute(string name) { Name = name; }
    public string Name { get; }
  }
}

namespace ConsumerApp.Sagas {
  public class RunModel {
    [StreamId] public Guid RunId { get; set; }
  }
}

""";

  private static string _source(string body) => SAGA_SURFACE + body;

  private static Diagnostic[] _whiz030(GeneratorDriverRunResult result) =>
    [.. result.Diagnostics.Where(d => d.Id == "WHIZ030")];

  [Test]
  [RequiresAssemblyFiles()]
  public async Task PerspectiveOverSagaGeneratedEvents_InTheSameProject_DoesNotReportWHIZ030Async() {
    var source = _source("""
namespace ConsumerApp.Sagas {
  [Whizbang.Sagas.Saga("landing")]
  public partial class LandingSaga { }

  public class RunProjection : IPerspectiveFor<RunModel, LandingSaga.InitiatedEvent, LandingSaga.ItemCompletedEvent> {
    public RunModel Apply(RunModel currentData, LandingSaga.InitiatedEvent @event) => currentData;
    public RunModel Apply(RunModel currentData, LandingSaga.ItemCompletedEvent @event) => currentData;
  }
}
""");

    var result = GeneratorTestHelper.RunGenerator<PerspectiveDiscoveryGenerator>(source);

    await Assert.That(_whiz030(result)).IsEmpty()
      .Because("the saga generator emits these events with a [StreamId] SagaId; the perspective generator cannot see "
             + "them, and reporting them as missing one is a build error the framework causes (#2745)");
    var registrations = GeneratorTestHelper.GetGeneratedSource(result, "PerspectiveRegistrations.g.cs");
    await Assert.That(registrations).IsNotNull();
    await Assert.That(registrations!).Contains("global::ConsumerApp.Sagas.LandingSaga.InitiatedEvent");
    await Assert.That(registrations).Contains("\"ConsumerApp.Sagas.LandingSaga+InitiatedEvent, TestAssembly\"")
      .Because("the event's association is stored under its runtime name, the one a separate-project build records");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task PerspectiveOverEventsOfASagaDeclaredWithTheGenericAttribute_DoesNotReportWHIZ030Async() {
    var source = _source("""
namespace ConsumerApp.Sagas {
  public class AppEventBase : IEvent { public Guid MessageId { get; set; } }

  [Whizbang.Sagas.Saga<AppEventBase>("landing")]
  public partial class LandingSaga { }

  public class RunProjection : IPerspectiveFor<RunModel, LandingSaga.CompletedEvent> {
    public RunModel Apply(RunModel currentData, LandingSaga.CompletedEvent @event) => currentData;
  }
}
""");

    var result = GeneratorTestHelper.RunGenerator<PerspectiveDiscoveryGenerator>(source);

    await Assert.That(_whiz030(result)).IsEmpty()
      .Because("which attribute overload declared the saga must not change whether its events can be projected");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task UnresolvedEventNestedInAClassThatIsNotASaga_StillReportsWHIZ030Async() {
    var source = _source("""
namespace ConsumerApp.Sagas {
  [System.Obsolete("not a saga")]
  public partial class LandingWorkflow { }

  public class RunProjection : IPerspectiveFor<RunModel, LandingWorkflow.InitiatedEvent> {
    public RunModel Apply(RunModel currentData, LandingWorkflow.InitiatedEvent @event) => currentData;
  }
}
""");

    var result = GeneratorTestHelper.RunGenerator<PerspectiveDiscoveryGenerator>(source);

    var whiz030 = _whiz030(result);
    await Assert.That(whiz030).Count().IsEqualTo(1)
      .Because("only a [Saga] class gets generated events; any other unresolved event is still missing its stream id");
    await Assert.That(whiz030[0].GetMessage(CultureInfo.InvariantCulture)).Contains("InitiatedEvent");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task UnresolvedEventInASagaThatTheSagaGeneratorDoesNotEmit_StillReportsWHIZ030Async() {
    var source = _source("""
namespace ConsumerApp.Sagas {
  [Whizbang.Sagas.Saga("landing")]
  public partial class LandingSaga { }

  public class RunProjection : IPerspectiveFor<RunModel, LandingSaga.ShippedEvent> {
    public RunModel Apply(RunModel currentData, LandingSaga.ShippedEvent @event) => currentData;
  }
}
""");

    var result = GeneratorTestHelper.RunGenerator<PerspectiveDiscoveryGenerator>(source);

    var whiz030 = _whiz030(result);
    await Assert.That(whiz030).Count().IsEqualTo(1)
      .Because("a name the saga generator never emits is not one of its events, whatever class it is nested in");
    await Assert.That(whiz030[0].GetMessage(CultureInfo.InvariantCulture)).Contains("ShippedEvent");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task UnresolvedTopLevelEventWithASagaEventName_StillReportsWHIZ030Async() {
    var source = _source("""
namespace ConsumerApp.Sagas {
  public class RunProjection : IPerspectiveFor<RunModel, InitiatedEvent> {
    public RunModel Apply(RunModel currentData, InitiatedEvent @event) => currentData;
  }
}
""");

    var result = GeneratorTestHelper.RunGenerator<PerspectiveDiscoveryGenerator>(source);

    await Assert.That(_whiz030(result)).Count().IsEqualTo(1)
      .Because("a saga event is always nested in its saga; a top-level type of the same name is not one");
  }
}
