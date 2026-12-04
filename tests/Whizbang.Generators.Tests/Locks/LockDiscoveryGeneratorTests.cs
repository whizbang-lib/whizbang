// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace Whizbang.Generators.Tests.Locks;

/// <summary>
/// #1390: a [LockDefinition] class gets its Definition and its marker interface, each lock use is registered with its key
/// and operation extractors at module load, and every misuse the generator can see stops the build.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/LockDiscoveryGenerator.cs</code-under-test>
public class LockDiscoveryGeneratorTests {
  private const string DEFINITIONS = """
    using System;
    using Whizbang.Core;
    using Whizbang.Core.Locks;

    namespace MyApp;

    [LockDefinition("family-activation", Order = 20)]
    public sealed partial class FamilyActivationLock;

    [LockDefinition("catalog", Kind = LockKind.ReadWrite, Order = 10, WaitTimeout = "00:00:30")]
    public sealed partial class CatalogLock;

    [LockDefinition("bulk-import-slots", Kind = LockKind.Semaphore, Permits = 4, Order = 30, Scope = LockScope.Global, Lease = "00:10:00",
      OnContention = LockContention.Wait, WaitTimeout = "00:01:00")]
    public sealed partial class BulkImportSlots;

    [LockDefinition("tenant-rollup", Kind = LockKind.Session, Order = 40, Lease = "00:00:30")]
    public sealed partial class TenantRollupLock;
    """;

  private static GeneratorDriverRunResult _run(string uses) => GeneratorTestHelper.RunGenerator<LockDiscoveryGenerator>(DEFINITIONS + uses);

  private static List<Diagnostic> _diagnostics(GeneratorDriverRunResult result, string id) => [.. result.Diagnostics.Where(d => d.Id == id)];

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ADefinition_GetsItsDefinitionAndMarker_AndTheUsesAreRegistered_AndItAllCompilesAsync() {
    const string uses = """

      [TakesLock<FamilyActivationLock>(Key = nameof(FamilyId), OperationId = nameof(ActivationId))]
      public sealed record MakeItemActive(Guid ActivationId, Guid ItemId, Guid FamilyId) : ICommand;

      [TakesLock<BulkImportSlots>(KeyIsScope = true, Permits = 2)]
      public sealed record StartBulkImport(Guid ImportId) : ICommand;

      [TakesLock<CatalogLock>(Mode = LockMode.Shared, Key = nameof(CatalogId), OnContention = LockContention.Wait)]
      public sealed record RepriceCatalog(Guid? PricingRunId, string CatalogId) : ICommand;

      [ReleasesLock<FamilyActivationLock>(OperationId = nameof(ActivationId))]
      public sealed record ItemActivationCompleted(Guid ActivationId) : IEvent;

      [ReleasesLock<FamilyActivationLock>]
      public sealed record ItemActivationAbandoned(Guid ItemId) : IEvent;

      [RequiresLock<FamilyActivationLock>(OperationId = nameof(ActivationId))]
      public sealed record WriteFamilyRecord(Guid ActivationId) : ICommand;
      """;
    var (result, output) = GeneratorTestHelper.RunGeneratorWithFullReferences(new LockDiscoveryGenerator(), DEFINITIONS + uses);

    var family = GeneratorTestHelper.GetGeneratedSource(result, "FamilyActivationLock.LockDefinition.g.cs");
    var slots = GeneratorTestHelper.GetGeneratedSource(result, "BulkImportSlots.LockDefinition.g.cs");
    var session = GeneratorTestHelper.GetGeneratedSource(result, "TenantRollupLock.LockDefinition.g.cs");
    var registrations = GeneratorTestHelper.GetGeneratedSource(result, "LockRegistrations.g.cs");

    await Assert.That(family).Contains("partial class FamilyActivationLock : global::Whizbang.Core.Locks.IOperationLock");
    await Assert.That(family).Contains("\"family-activation\", (global::Whizbang.Core.Locks.LockKind)0, 20");
    await Assert.That(slots).Contains("(global::Whizbang.Core.Locks.LockKind)2, 30, (global::Whizbang.Core.Locks.LockScope)1, 4, global::System.TimeSpan.FromTicks(6000000000L)");
    await Assert.That(session).Contains(": global::Whizbang.Core.Locks.ISessionLock");
    await Assert.That(registrations).Contains("LockDefinitionRegistry.Register(global::MyApp.CatalogLock.Definition);");
    await Assert.That(registrations).Contains("LockKeys.Of(((global::MyApp.MakeItemActive)m).FamilyId)");
    await Assert.That(registrations).Contains("(global::System.Guid?)((global::MyApp.MakeItemActive)m).ActivationId");
    await Assert.That(registrations).Contains("LockTakeUse(global::MyApp.BulkImportSlots.Definition, null, null, (global::Whizbang.Core.Locks.LockMode)1, 2");
    await Assert.That(registrations).Contains("new global::Whizbang.Core.Locks.LockEndUse(global::MyApp.FamilyActivationLock.Definition, null)");
    await Assert.That(registrations).Contains("typeof(global::MyApp.WriteFamilyRecord)");
    await Assert.That(result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
    await Assert.That(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_NothingToDo_GeneratesNothingAsync() {
    var result = GeneratorTestHelper.RunGenerator<LockDiscoveryGenerator>("namespace MyApp; [System.Obsolete] public sealed class Plain;");

    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "LockRegistrations.g.cs")).IsNull();
    await Assert.That(result.Diagnostics).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ADefinitionInTheGlobalNamespace_HasNoNamespaceAsync() {
    var result = GeneratorTestHelper.RunGenerator<LockDiscoveryGenerator>(
      "using Whizbang.Core.Locks; [LockDefinition(\"top\", Order = 1)] public sealed partial class TopLock;");

    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "TopLock.LockDefinition.g.cs")).DoesNotContain("namespace");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ADefinitionThatIsNotPartial_IsReportedAsync() {
    var result = GeneratorTestHelper.RunGenerator<LockDiscoveryGenerator>("""
      using Whizbang.Core.Locks;
      namespace MyApp;
      [LockDefinition("a", Order = 1)] public sealed class NotPartial;
      public static class Holder { [LockDefinition("b", Order = 2)] public sealed partial class Nested; }
      [LockDefinition("c", Order = 3)] public sealed partial class Generic<T>;
      """);

    await Assert.That(_diagnostics(result, "WHIZ183").Count).IsEqualTo(3);
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "LockRegistrations.g.cs")).IsNull();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AnInvalidDefinition_IsReportedWithItsProblemAsync() {
    var result = GeneratorTestHelper.RunGenerator<LockDiscoveryGenerator>("""
      using Whizbang.Core.Locks;
      namespace MyApp;
      [LockDefinition(" ", Order = 1)] public sealed partial class Blank;
      [LockDefinition("p0", Kind = LockKind.Semaphore, Permits = 0, Order = 2)] public sealed partial class NoPermits;
      [LockDefinition("p2", Permits = 2, Order = 3)] public sealed partial class PermitsOnExclusive;
      [LockDefinition("l", Lease = "soon", Order = 4)] public sealed partial class BadLease;
      [LockDefinition("w", WaitTimeout = "-00:00:01", Order = 5)] public sealed partial class BadWait;
      """);

    var messages = _diagnostics(result, "WHIZ184").ConvertAll(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    await Assert.That(messages.Count).IsEqualTo(5);
    await Assert.That(messages.Any(m => m.Contains("blank", StringComparison.Ordinal))).IsTrue();
    await Assert.That(messages.Any(m => m.Contains("no permits", StringComparison.Ordinal))).IsTrue();
    await Assert.That(messages.Any(m => m.Contains("only a semaphore", StringComparison.Ordinal))).IsTrue();
    await Assert.That(messages.Any(m => m.Contains("Lease 'soon'", StringComparison.Ordinal))).IsTrue();
    await Assert.That(messages.Any(m => m.Contains("WaitTimeout '-00:00:01'", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_TwoDefinitionsWithOneName_AreReportedAsync() {
    var result = GeneratorTestHelper.RunGenerator<LockDiscoveryGenerator>("""
      using Whizbang.Core.Locks;
      namespace MyApp;
      [LockDefinition("same", Order = 1)] public sealed partial class One;
      [LockDefinition("same", Order = 2)] public sealed partial class Two;
      """);

    await Assert.That(_diagnostics(result, "WHIZ185").Count).IsEqualTo(1);
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_TwoDefinitionsWithOneOrder_AreReportedAsync() {
    var result = GeneratorTestHelper.RunGenerator<LockDiscoveryGenerator>("""
      using Whizbang.Core.Locks;
      namespace MyApp;
      [LockDefinition("one", Order = 7)] public sealed partial class One;
      [LockDefinition("two", Order = 7)] public sealed partial class Two;
      """);

    await Assert.That(_diagnostics(result, "WHIZ186").Count).IsEqualTo(1);
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AnInvalidUse_IsReportedWithItsProblemAsync() {
    var result = _run("""

      public sealed class Undefined : ILockDefinition { public static LockDefinition Definition => null!; }
      public sealed class NotALock : IOperationLock { public static LockDefinition Definition => null!; }

      [TakesLock<NotALock>(Key = nameof(Id))] public sealed record NoDefinition(Guid Id) : ICommand;
      [TakesLock<FamilyActivationLock>] public sealed record NoKey(Guid Id) : ICommand;
      [TakesLock<FamilyActivationLock>(Key = "Missing")] public sealed record MissingKey(Guid Id) : ICommand;
      [TakesLock<FamilyActivationLock>(Key = nameof(Id), OperationId = "Missing")] public sealed record MissingOperation(Guid Id) : ICommand;
      [TakesLock<FamilyActivationLock>(Key = nameof(Id), OperationId = nameof(Name))] public sealed record TextOperation(Guid Id, string Name) : ICommand;
      [TakesLock<TenantRollupLock>(Key = nameof(Id))] public sealed record SessionTaken(Guid Id) : ICommand;
      [TakesLock<FamilyActivationLock>(Key = nameof(Id), Mode = LockMode.Shared)] public sealed record SharedExclusive(Guid Id) : ICommand;
      [TakesLock<BulkImportSlots>(KeyIsScope = true, Permits = 5)] public sealed record TooManyPermits(Guid Id) : ICommand;
      [TakesLock<FamilyActivationLock>(Key = nameof(Id), WaitTimeout = "never")] public sealed record BadWait(Guid Id) : ICommand;
      [TakesLock<FamilyActivationLock>(Key = nameof(Id))] public sealed record AnEvent(Guid Id) : IEvent;
      public static class Holder { [TakesLock<FamilyActivationLock>(Key = nameof(Id))] private sealed record Hidden(Guid Id) : ICommand; }
      """);

    var problems = _diagnostics(result, "WHIZ187").ConvertAll(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    string[] expected = ["has no [LockDefinition]", "name the Key property", "Key names 'Missing'", "OperationId names 'Missing'",
      "not a Guid", "session lock", "only a read-write lock", "Permits 5", "WaitTimeout 'never'", "an event already happened", "cannot name it"];
    foreach (var fragment in expected) {
      await Assert.That(problems.Any(p => p.Contains(fragment, StringComparison.Ordinal))).IsTrue().Because(fragment);
    }
    var registrations = GeneratorTestHelper.GetGeneratedSource(result, "LockRegistrations.g.cs");
    await Assert.That(registrations).DoesNotContain("NoKey");
    await Assert.That(registrations).DoesNotContain("AnEvent");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AWaitWithNoTimeout_IsReportedAsync() {
    var result = _run("""

      [TakesLock<FamilyActivationLock>(Key = nameof(Id), OnContention = LockContention.Wait)] public sealed record Waits(Guid Id) : ICommand;
      [TakesLock<FamilyActivationLock>(Key = nameof(Id), OnContention = LockContention.Wait, WaitTimeout = "00:00:05")] public sealed record Timed(Guid Id) : ICommand;
      [TakesLock<BulkImportSlots>(KeyIsScope = true)] public sealed record DefinitionWaits(Guid Id) : ICommand;
      """);

    await Assert.That(_diagnostics(result, "WHIZ188").Count).IsEqualTo(1);
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "LockRegistrations.g.cs")).Contains("global::System.TimeSpan.FromTicks(50000000L)");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_MixedContention_IsAWarningAsync() {
    var result = _run("""

      [TakesLock<FamilyActivationLock>(Key = nameof(Id))]
      [TakesLock<BulkImportSlots>(KeyIsScope = true)]
      public sealed record Mixed(Guid Id) : ICommand;
      """);

    var warning = _diagnostics(result, "WHIZ189").Single();
    await Assert.That(warning.Severity).IsEqualTo(DiagnosticSeverity.Warning);
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "LockRegistrations.g.cs")).Contains("typeof(global::MyApp.Mixed)");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_TakingOneLockSharedAndExclusive_IsReportedAsync() {
    var result = _run("""

      [TakesLock<CatalogLock>(Key = nameof(A), Mode = LockMode.Shared)]
      [TakesLock<CatalogLock>(Key = nameof(B))]
      public sealed record Upgrades(Guid A, Guid B) : ICommand;
      """);

    await Assert.That(_diagnostics(result, "WHIZ190").Count).IsEqualTo(1);
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AFencedStepTakingALowerOrder_IsReportedAsync() {
    var result = _run("""

      [RequiresLock<FamilyActivationLock>]
      [TakesLock<CatalogLock>(Key = nameof(A))]
      public sealed record Lower(Guid A) : ICommand;

      [RequiresLock<FamilyActivationLock>]
      [TakesLock<BulkImportSlots>(KeyIsScope = true)]
      public sealed record Higher(Guid A) : ICommand;
      """);

    await Assert.That(_diagnostics(result, "WHIZ191").Count).IsEqualTo(1);
  }

  [Test]
  public async Task IsLockUseCandidate_MatchesTheThreeGenericAttributes_QualifiedOrNot_AndNothingElseAsync() {
    static bool Candidate(string source) => CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
      .Any(n => LockDiscoveryGenerator.IsLockUseCandidate(n));

    await Assert.That(Candidate("[TakesLock<L>] record A;")).IsTrue();
    await Assert.That(Candidate("[Whizbang.Core.Locks.ReleasesLock<L>] class A {}")).IsTrue();
    await Assert.That(Candidate("[global::Whizbang.Core.Locks.RequiresLockAttribute<L>] struct A {}")).IsTrue();
    await Assert.That(Candidate("[global::TakesLock<L>] class A {}")).IsTrue();
    await Assert.That(Candidate("[Obsolete] class A {}")).IsFalse();
    await Assert.That(Candidate("[Other<L>] class A {}")).IsFalse();
    await Assert.That(Candidate("class A {}")).IsFalse();
  }

  // -----------------------------------------------------------------------------------------------------------------
  // Sagas (#1390, 5)
  // -----------------------------------------------------------------------------------------------------------------

  /// <summary>A stand-in for the saga contracts' attribute, which this test project does not reference.</summary>
  private const string SAGA_ATTRIBUTE = """

    namespace Whizbang.Sagas {
      [System.AttributeUsage(System.AttributeTargets.Class)]
      public sealed class SagaAttribute(string sagaName) : System.Attribute { public string SagaName { get; } = sagaName; }
    }
    """;

  /// <summary>The shared definitions in a block namespace, with the sagas inside it and the saga attribute beside it.</summary>
  private static string _sagaSource(string sagas) =>
    DEFINITIONS.Replace("namespace MyApp;", "namespace MyApp {", StringComparison.Ordinal) + sagas + "\n}\n" + SAGA_ATTRIBUTE;

  private static GeneratorDriverRunResult _runSaga(string sagas) => GeneratorTestHelper.RunGenerator<LockDiscoveryGenerator>(_sagaSource(sagas));

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ASagaHoldingLocks_RegistersItsLifetimeAndStepRangeLocks_AndItCompilesAsync() {
    const string sagas = """

      [Whizbang.Sagas.Saga("BulkImport")]
      [HoldsLock<FamilyActivationLock>(Key = SagaLockKey.Scope)]
      [HoldsLock<CatalogLock>(Mode = LockMode.Shared, OnLost = SagaLockLoss.Continue)]
      [HoldsLock<BulkImportSlots>(Key = SagaLockKey.SagaId, Permits = 2, FromStep = "Restructure", ThroughStep = "Reindex",
        OnContention = LockContention.Wait, WaitTimeout = "00:00:05")]
      public partial class BulkImportSaga;
      """;
    var (result, output) = GeneratorTestHelper.RunGeneratorWithFullReferences(new LockDiscoveryGenerator(), _sagaSource(sagas));

    var registrations = GeneratorTestHelper.GetGeneratedSource(result, "LockRegistrations.g.cs");
    await Assert.That(registrations).Contains("SagaLockRegistry.Register(\"BulkImport\", [");
    await Assert.That(registrations).Contains("new global::Whizbang.Core.Locks.SagaLockUse(global::MyApp.FamilyActivationLock.Definition, (global::Whizbang.Core.Locks.SagaLockKey)2, (global::Whizbang.Core.Locks.LockMode)1, 1, null, null");
    await Assert.That(registrations).Contains("new global::Whizbang.Core.Locks.SagaLockUse(global::MyApp.CatalogLock.Definition, (global::Whizbang.Core.Locks.SagaLockKey)0, (global::Whizbang.Core.Locks.LockMode)0, 1, null, null, (global::Whizbang.Core.Locks.LockContention)0, null, (global::Whizbang.Core.Locks.SagaLockLoss)1)");
    await Assert.That(registrations).Contains("SagaLockUse(global::MyApp.BulkImportSlots.Definition, (global::Whizbang.Core.Locks.SagaLockKey)1, (global::Whizbang.Core.Locks.LockMode)1, 2, \"Restructure\", \"Reindex\", (global::Whizbang.Core.Locks.LockContention)2, global::System.TimeSpan.FromTicks(50000000L)");
    await Assert.That(output.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error)).IsEmpty();
  }

  [Test]
  [Arguments("[HoldsLock<CatalogLock>] public partial class NotASaga;", "has no [Saga]")]
  [Arguments("[Whizbang.Sagas.Saga(\"S\")] [HoldsLock<CatalogLock>(FromStep = \"A\")] public partial class S1;", "FromStep and ThroughStep")]
  [Arguments("[Whizbang.Sagas.Saga(\"S\")] [HoldsLock<CatalogLock>(ThroughStep = \"A\")] public partial class S1;", "FromStep and ThroughStep")]
  [Arguments("[Whizbang.Sagas.Saga(\"S\")] [HoldsLock<FamilyActivationLock>(Mode = LockMode.Shared)] public partial class S1;", "only a read-write lock is taken shared")]
  [Arguments("[Whizbang.Sagas.Saga(\"S\")] [HoldsLock<BulkImportSlots>(Permits = 5)] public partial class S1;", "Permits 5")]
  [Arguments("[Whizbang.Sagas.Saga(\"S\")] [HoldsLock<CatalogLock>(WaitTimeout = \"soon\")] public partial class S1;", "WaitTimeout 'soon'")]
  [Arguments("[Whizbang.Sagas.Saga(\"S\")] [HoldsLock<FamilyActivationLock>(OnContention = LockContention.Wait)] public partial class S1;", "names no WaitTimeout")]
  [Arguments("[Whizbang.Sagas.Saga(\"S\")] [HoldsLock<CatalogLock>] [HoldsLock<CatalogLock>(FromStep = \"A\", ThroughStep = \"B\")] public partial class S1;", "holds CatalogLock twice")]
  [Arguments("[Whizbang.Sagas.Saga(\"S\")] [HoldsLock<NotALock>] public partial class S1; public sealed class NotALock : IOperationLock { public static LockDefinition Definition => null!; }", "has no [LockDefinition]")]
  public async Task Generator_AnInvalidSagaLock_IsReportedAndNotRegisteredAsync(string saga, string reason) {
    var result = _runSaga(saga);

    var reported = _diagnostics(result, "WHIZ192");
    await Assert.That(reported.Count).IsGreaterThanOrEqualTo(1);
    await Assert.That(reported.Any(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture).Contains(reason, StringComparison.Ordinal))).IsTrue();
    await Assert.That(result.GeneratedTrees.Any(t => t.ToString().Contains("SagaLockRegistry.Register", StringComparison.Ordinal))).IsFalse();
  }

  [Test]
  public async Task Generator_AStepRangeLockOrderedBelowALifetimeLock_IsReportedAsync() {
    var result = _runSaga("""

      [Whizbang.Sagas.Saga("Out")]
      [HoldsLock<FamilyActivationLock>]
      [HoldsLock<CatalogLock>(FromStep = "A", ThroughStep = "B")]
      public partial class OutOfOrder;

      [Whizbang.Sagas.Saga("In")]
      [HoldsLock<CatalogLock>]
      [HoldsLock<FamilyActivationLock>(FromStep = "A", ThroughStep = "B")]
      public partial class InOrder;
      """);

    var reported = _diagnostics(result, "WHIZ193");
    await Assert.That(reported.Count).IsEqualTo(1);
    await Assert.That(reported[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("OutOfOrder");
  }

  [Test]
  public async Task Generator_TwoStepRangesSharingAStep_WithTheLaterOneOrderedLower_IsReportedAsync() {
    var result = _runSaga("""

      [Whizbang.Sagas.Saga("Ranges")]
      [HoldsLock<FamilyActivationLock>(FromStep = "A", ThroughStep = "B")]
      [HoldsLock<CatalogLock>(FromStep = "B", ThroughStep = "C")]
      public partial class Ranges;

      [Whizbang.Sagas.Saga("Apart")]
      [HoldsLock<FamilyActivationLock>(FromStep = "A", ThroughStep = "B")]
      [HoldsLock<CatalogLock>(FromStep = "C", ThroughStep = "D")]
      public partial class Apart;
      """);

    var reported = _diagnostics(result, "WHIZ193");
    await Assert.That(reported.Count).IsEqualTo(1);
    await Assert.That(reported[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("Ranges");
  }

  [Test]
  public async Task Generator_AnotherLibrarysAttributeOfTheSameName_IsNotALockUseAsync() {
    var result = _runSaga("""

      namespace Other {
        [System.AttributeUsage(System.AttributeTargets.Class)]
        public sealed class TakesLockAttribute<T> : System.Attribute;

        [TakesLock<int>]
        public sealed record NotLocked(System.Guid Id);
      }
      """);

    await Assert.That(result.Diagnostics.Where(static d => d.Id is "WHIZ187" or "WHIZ192")).IsEmpty();
    await Assert.That(result.GeneratedTrees.Any(t => t.ToString().Contains("NotLocked", StringComparison.Ordinal))).IsFalse();
  }

  [Test]
  public async Task IsSagaLockCandidate_MatchesHoldsLock_QualifiedOrNot_AndNothingElseAsync() {
    static bool Candidate(string source) => CSharpSyntaxTree.ParseText(source).GetRoot().DescendantNodes()
      .Any(n => LockDiscoveryGenerator.IsLockUseCandidate(n));

    await Assert.That(Candidate("[HoldsLock<L>] partial class A;")).IsTrue();
    await Assert.That(Candidate("[Whizbang.Core.Locks.HoldsLockAttribute<L>] class A {}")).IsTrue();
    await Assert.That(Candidate("[Holds<L>] class A {}")).IsFalse();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_ADefinitionWithNoName_IsReportedAsBlankAsync() {
    var result = GeneratorTestHelper.RunGenerator<LockDiscoveryGenerator>("""
      using Whizbang.Core.Locks;
      namespace MyApp;
      [LockDefinition(Order = 1)] public sealed partial class Unnamed;
      [LockDefinition(null, Order = 2)] public sealed partial class NullNamed;
      """);

    var messages = _diagnostics(result, "WHIZ184").ConvertAll(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    await Assert.That(messages.Count).IsEqualTo(2);
    await Assert.That(messages.All(m => m.Contains("blank", StringComparison.Ordinal))).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_PropertiesItCannotRead_AndAGenericMessage_AreReported_AndInheritedOrNullableOnesAreUsedAsync() {
    var result = _run("""

      [TakesLock<FamilyActivationLock>(Key = nameof(Id))] public sealed record Generic<T>(Guid Id, T Value) : ICommand;
      [TakesLock<FamilyActivationLock>(Key = nameof(Id), OperationId = nameof(Ids))] public sealed record ArrayOperation(Guid Id, Guid[] Ids) : ICommand;
      [TakesLock<FamilyActivationLock>(Key = "Shared")] public sealed record StaticKey(Guid Id) : ICommand { public static string Shared => ""; }
      [TakesLock<FamilyActivationLock>(Key = nameof(Id), OperationId = "Run")]
      public sealed class WriteOnlyOperation : ICommand { public Guid Id { get; init; } public Guid Run { set { } } }
      public abstract record InheritedBase(Guid Run, string Key) : ICommand;
      [TakesLock<FamilyActivationLock>(Key = "Key", OperationId = "Run")] public sealed record Inherited(Guid Other) : InheritedBase(Other, "k");
      [TakesLock<FamilyActivationLock>(Key = nameof(Id), OperationId = nameof(Run))] public sealed record NullableOperation(Guid Id, Guid? Run) : ICommand;
      """);

    var problems = _diagnostics(result, "WHIZ187").ConvertAll(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture));
    string[] expected = ["cannot name it", "'Ids' is a", "Key names 'Shared'", "OperationId names 'Run'"];
    foreach (var fragment in expected) {
      await Assert.That(problems.Any(p => p.Contains(fragment, StringComparison.Ordinal))).IsTrue().Because(fragment);
    }
    await Assert.That(problems.Any(p => p.Contains("Inherited", StringComparison.Ordinal) || p.Contains("NullableOperation", StringComparison.Ordinal))).IsFalse();
    var registrations = GeneratorTestHelper.GetGeneratedSource(result, "LockRegistrations.g.cs");
    await Assert.That(registrations).Contains("typeof(global::MyApp.Inherited)");
    await Assert.That(registrations).Contains("typeof(global::MyApp.NullableOperation)");
  }
}
