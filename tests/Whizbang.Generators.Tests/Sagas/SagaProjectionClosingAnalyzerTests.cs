// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using static Whizbang.Generators.Tests.PerspectiveContractTestHarness;

namespace Whizbang.Generators.Tests.Sagas;

/// <summary>
/// WHIZ047 (#2696, the gravity rule of the closing-the-books design): a perspective whose model derives
/// <c>BaseSagaModel</c> applies <c>SagaClosedEvent</c>, <c>SagaCanceledEvent</c> and <c>SagaAbandonedEvent</c>, or the
/// build warns once per event it misses. Correctness never depends on it (the claims are the authority); the warning keeps
/// the consumer's saga row, and a rebuild after the run's progress is reclaimed, showing how the run ended.
/// </summary>
/// <remarks>
/// The saga types are declared inline in their real namespaces, as the saga generator tests declare the attributes: the
/// analyzer keys on metadata names, so a declaration under the right name is what it reads.
/// </remarks>
/// <code-under-test>src/Whizbang.Generators/Analyzers/SagaProjectionClosingAnalyzer.cs</code-under-test>
/// <docs>operations/diagnostics/whiz047</docs>
[Category("Analyzers")]
[Category("Sagas")]
public class SagaProjectionClosingAnalyzerTests {
  private const string ID = "WHIZ047";

  private const string SAGA_MODEL = """
      namespace Whizbang.Sagas.Models {
        public class BaseSagaModel {
          public System.Guid Id { get; set; }
        }
      }

      """;

  private const string CLOSED = """
      namespace Whizbang.Sagas {
        public class SagaClosedEvent : Whizbang.Core.IEvent {
          [Whizbang.Core.StreamId] public System.Guid SagaId { get; init; }
        }
      }

      """;

  private const string CANCELED = """
      namespace Whizbang.Sagas {
        public class SagaCanceledEvent : Whizbang.Core.IEvent {
          [Whizbang.Core.StreamId] public System.Guid SagaId { get; init; }
        }
      }

      """;

  private const string ABANDONED = """
      namespace Whizbang.Sagas {
        public class SagaAbandonedEvent : Whizbang.Core.IEvent {
          [Whizbang.Core.StreamId] public System.Guid SagaId { get; init; }
        }
      }

      """;

  private const string SAGA_TYPES = SAGA_MODEL + CLOSED + CANCELED + ABANDONED;

  private const string APP = """
      #nullable enable
      namespace TestApp {
        using System;
        using Whizbang.Core;
        using Whizbang.Core.Perspectives;
        using Whizbang.Sagas;
        using Whizbang.Sagas.Models;

        public class ImportRun : BaseSagaModel { }

        public class ImportStarted : IEvent {
          [StreamId] public Guid SagaId { get; init; }
        }

      """;

  private const string END = "\n}\n";

  /// <summary>
  /// A saga projection that applies none of the three ends gets one warning per event, at the perspective, each naming
  /// the event, the model and the helper to call from its Apply.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#design-projection-warns</docs>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task SagaProjection_ApplyingNoneOfTheEnds_WarnsOncePerEventAtThePerspectiveAsync() {
    const string source = SAGA_TYPES + APP + """
          public class ImportRunProjection : IPerspectiveFor<ImportRun, ImportStarted> {
            public ImportRun Apply(ImportRun current, ImportStarted @event) => current;
          }
        """ + END;

    var reported = await ReportedAsync(source, ID);

    await Assert.That(reported.Length).IsEqualTo(3);
    await Assert.That(reported.All(d => d.Severity == DiagnosticSeverity.Warning)).IsTrue()
      .Because("correctness never depends on the projection: the claims are the authority, so this warns rather than fails");
    await Assert.That(reported.All(d => LocatedText(d) == "ImportRunProjection")).IsTrue();
    var messages = reported.Select(d => d.GetMessage(CultureInfo.InvariantCulture)).ToList();
    await Assert.That(messages.Count(m => m.Contains("'SagaClosedEvent'") && m.Contains("SagaApplyHelper.TrackClosed"))).IsEqualTo(1);
    await Assert.That(messages.Count(m => m.Contains("'SagaCanceledEvent'") && m.Contains("SagaApplyHelper.TrackCanceled"))).IsEqualTo(1);
    await Assert.That(messages.Count(m => m.Contains("'SagaAbandonedEvent'") && m.Contains("SagaApplyHelper.TrackAbandoned"))).IsEqualTo(1);
    await Assert.That(messages.All(m => m.Contains("'ImportRunProjection'") && m.Contains("'ImportRun'"))).IsTrue();
  }

  /// <summary>A saga projection that applies two of the ends is warned about the one it misses, and only that one.</summary>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task SagaProjection_MissingOnlyTheAbandonment_WarnsAboutTheAbandonmentAloneAsync() {
    const string source = SAGA_TYPES + APP + """
          public class ImportRunProjection : IPerspectiveFor<ImportRun, ImportStarted, SagaClosedEvent, SagaCanceledEvent> {
            public ImportRun Apply(ImportRun current, ImportStarted @event) => current;
            public ImportRun Apply(ImportRun current, SagaClosedEvent @event) => current;
            public ImportRun Apply(ImportRun current, SagaCanceledEvent @event) => current;
          }
        """ + END;

    var reported = await ReportedAsync(source, ID);

    await Assert.That(reported.Length).IsEqualTo(1);
    var message = reported[0].GetMessage(CultureInfo.InvariantCulture);
    await Assert.That(message).Contains("'SagaAbandonedEvent'");
    await Assert.That(message).Contains("SagaApplyHelper.TrackAbandoned");
    await Assert.That(message).Contains("IPerspectiveFor<ImportRun, ...>");
  }

  /// <summary>
  /// A saga projection that applies all three ends, through either interface family, is not reported.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task SagaProjection_ApplyingEveryEnd_IsNotReportedAsync() {
    const string source = SAGA_TYPES + APP + """
          public class ImportRunProjection
              : IPerspectiveFor<ImportRun, ImportStarted, SagaClosedEvent>,
                IPerspectiveWithActionsFor<ImportRun, SagaCanceledEvent, SagaAbandonedEvent> {
            public ImportRun Apply(ImportRun current, ImportStarted @event) => current;
            public ImportRun Apply(ImportRun current, SagaClosedEvent @event) => current;
            public ApplyResult<ImportRun> Apply(ImportRun current, SagaCanceledEvent @event) => current;
            public ApplyResult<ImportRun> Apply(ImportRun current, SagaAbandonedEvent @event) => current;
          }
        """ + END;

    await Assert.That(await ReportedAsync(source, ID)).IsEmpty();
  }

  /// <summary>A global perspective over a saga model that applies every end is not reported either.</summary>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task GlobalSagaProjection_ApplyingEveryEnd_IsNotReportedAsync() {
    const string source = SAGA_TYPES + APP + """
          public class ImportRunsByTenant
              : IGlobalPerspectiveFor<ImportRun, Guid, SagaClosedEvent, SagaCanceledEvent, SagaAbandonedEvent> {
            public Guid GetPartitionKey(SagaClosedEvent @event) => @event.SagaId;
            public Guid GetPartitionKey(SagaCanceledEvent @event) => @event.SagaId;
            public Guid GetPartitionKey(SagaAbandonedEvent @event) => @event.SagaId;
            public ImportRun Apply(ImportRun current, SagaClosedEvent @event) => current;
            public ImportRun Apply(ImportRun current, SagaCanceledEvent @event) => current;
            public ImportRun Apply(ImportRun current, SagaAbandonedEvent @event) => current;
          }
        """ + END;

    await Assert.That(await ReportedAsync(source, ID)).IsEmpty();
  }

  /// <summary>
  /// A model that derives <c>BaseSagaModel</c> through a class of the application's own is still a saga run.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task SagaProjection_ModelDerivingTheBaseIndirectly_IsReportedAsync() {
    const string source = SAGA_TYPES + APP + """
          public class TenantRun : BaseSagaModel { }
          public class TenantImportRun : TenantRun { }
          public class TenantImportProjection : IPerspectiveFor<TenantImportRun, SagaClosedEvent, SagaCanceledEvent> {
            public TenantImportRun Apply(TenantImportRun current, SagaClosedEvent @event) => current;
            public TenantImportRun Apply(TenantImportRun current, SagaCanceledEvent @event) => current;
          }
        """ + END;

    var reported = await ReportedAsync(source, ID);

    await Assert.That(reported.Length).IsEqualTo(1);
    await Assert.That(reported[0].GetMessage(CultureInfo.InvariantCulture)).Contains("'SagaAbandonedEvent'");
  }

  /// <summary>A perspective over a model that is not a saga run is none of this rule's business.</summary>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task Projection_OfAModelThatIsNotASagaRun_IsNotReportedAsync() {
    const string source = SAGA_TYPES + APP + """
          public class Order {
            [StreamId] public Guid Id { get; set; }
          }
          public class OrderProjection : IPerspectiveFor<Order, ImportStarted> {
            public Order Apply(Order current, ImportStarted @event) => current;
          }
        """ + END;

    await Assert.That(await ReportedAsync(source, ID)).IsEmpty();
  }

  /// <summary>
  /// An end listed only through the <c>IPerspectiveBase</c> marker has no Apply the runner calls (WHIZ117), so it is not
  /// applied and this rule reports it as well.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task SagaProjection_EndListedOnlyByAMarker_IsReportedAsync() {
    const string source = SAGA_TYPES + APP + """
          public class ImportRunProjection
              : IPerspectiveFor<ImportRun, SagaClosedEvent, SagaCanceledEvent>, IPerspectiveBase<ImportRun, SagaAbandonedEvent> {
            public ImportRun Apply(ImportRun current, SagaClosedEvent @event) => current;
            public ImportRun Apply(ImportRun current, SagaCanceledEvent @event) => current;
          }
        """ + END;

    var reported = await ReportedAsync(source, ID);

    await Assert.That(reported.Length).IsEqualTo(1);
    await Assert.That(reported[0].GetMessage(CultureInfo.InvariantCulture)).Contains("'SagaAbandonedEvent'");
  }

  /// <summary>
  /// An abstract perspective is not run, so it is not reported; the concrete one that derives it is, once.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task AbstractSagaProjection_IsNotReported_ItsConcreteDerivedOneIsAsync() {
    const string source = SAGA_TYPES + APP + """
          public abstract class RunProjectionBase : IPerspectiveFor<ImportRun, SagaClosedEvent, SagaCanceledEvent> {
            public ImportRun Apply(ImportRun current, SagaClosedEvent @event) => current;
            public ImportRun Apply(ImportRun current, SagaCanceledEvent @event) => current;
          }
          public class ImportRunProjection : RunProjectionBase { }
        """ + END;

    var reported = await ReportedAsync(source, ID);

    await Assert.That(reported.Length).IsEqualTo(1);
    await Assert.That(LocatedText(reported[0])).IsEqualTo("ImportRunProjection");
  }

  /// <summary>
  /// Only a class is a perspective the runner constructs: a struct or an interface that implements a perspective
  /// interface over a saga model is left to the perspective contract's own rules.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task StructOrInterfaceOverASagaModel_IsNotReportedAsync() {
    const string source = SAGA_TYPES + APP + """
          public interface IImportRunPerspective : IPerspectiveFor<ImportRun, ImportStarted> { }
          public struct ImportRunStructProjection : IPerspectiveFor<ImportRun, ImportStarted> {
            public ImportRun Apply(ImportRun current, ImportStarted @event) => current;
          }
        """ + END;

    await Assert.That(await ReportedAsync(source, ID)).IsEmpty();
  }

  /// <summary>
  /// A compilation that does not reference the sagas package has no saga runs, and the rule does nothing in it.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task Compilation_WithoutTheSagaModel_ReportsNothingAsync() {
    const string source = CLOSED + CANCELED + ABANDONED + """
        namespace Whizbang.Sagas.Models {
          public class SomethingElse { }
        }
        namespace TestApp {
          using System;
          using Whizbang.Core;
          using Whizbang.Core.Perspectives;
          public class ImportRun {
            [StreamId] public Guid Id { get; set; }
          }
          public class ImportStarted : IEvent {
            [StreamId] public Guid SagaId { get; init; }
          }
          public class ImportRunProjection : IPerspectiveFor<ImportRun, ImportStarted> {
            public ImportRun Apply(ImportRun current, ImportStarted @event) => current;
          }
        }
        """;

    await Assert.That(await ReportedAsync(source, ID)).IsEmpty();
  }

  /// <summary>
  /// A sagas package that does not declare one of the ends (one from before it existed) is held only to the ends it
  /// declares: the rule never asks for an event the application cannot name.
  /// </summary>
  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task SagasPackage_WithoutTheAbandonment_IsHeldOnlyToTheEndsItDeclaresAsync() {
    const string source = SAGA_MODEL + CLOSED + CANCELED + APP + """
          public class ImportRunProjection : IPerspectiveFor<ImportRun, ImportStarted> {
            public ImportRun Apply(ImportRun current, ImportStarted @event) => current;
          }
        """ + END;

    var reported = await ReportedAsync(source, ID);

    await Assert.That(reported.Length).IsEqualTo(2);
    await Assert.That(reported.Any(d => d.GetMessage(CultureInfo.InvariantCulture).Contains("SagaAbandonedEvent"))).IsFalse();
  }
}
