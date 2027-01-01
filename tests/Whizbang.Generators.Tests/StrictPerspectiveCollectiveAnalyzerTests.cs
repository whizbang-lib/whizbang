// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using static Whizbang.Generators.Tests.PerspectiveContractTestHarness;

namespace Whizbang.Generators.Tests;

/// <summary>
/// WHIZ301 (#2788): a perspective that declares it never shows a stale order cannot have a collective event applied to its
/// model. A collective is written by predicate over many rows at once, outside any stream's cursor, so no row write of it
/// can carry the cursor fence the guarantee rests on. The build refuses the pair, wherever the collective handler is
/// declared; a perspective that keeps the default guarantee, or a collective of another model, is not reported.
/// </summary>
/// <tests>Whizbang.Generators/Analyzers/StrictPerspectiveCollectiveAnalyzer.cs</tests>
[Category("Analyzers")]
[Category("CollectiveEvents")]
public class StrictPerspectiveCollectiveAnalyzerTests {
  private const string ID = "WHIZ301";

  private const string COLLECTIVE_PREAMBLE = PREAMBLE + """
      public record ArchiveOrders : Whizbang.Core.Messaging.CollectiveEventBase { }

      """;

  private static string _perspective(string guarantee, string model = "Order", string extra = "") => $$"""
      {{guarantee}}
      public class OrderView : IPerspectiveFor<{{model}}, OrderPlaced> {
        public {{model}} Apply({{model}} current, OrderPlaced @event) => current;
        {{extra}}
      }
      """;

  private const string STRICT = "[PerspectiveOrderGuarantee(PerspectiveOrderGuarantee.NeverShowsStaleOrder)]";
  private const string HANDLER = """
      public class OrderCollectives {
        [CollectiveApplyFor] public ICollectiveSpec<Order> Apply(ArchiveOrders e) => null!;
      }
      """;

  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task AStrictPerspective_WhoseModelACollectiveIsAppliedTo_IsAnError_NamingThePerspectiveAndTheEventAsync() {
    var reported = await ReportedAsync(COLLECTIVE_PREAMBLE + _perspective(STRICT) + HANDLER, ID);

    await Assert.That(reported.Length).IsEqualTo(1);
    await Assert.That(reported[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(LocatedText(reported[0])).IsEqualTo("Apply").Because("the collective handler is what cannot keep the guarantee");
    var message = reported[0].GetMessage(CultureInfo.InvariantCulture);
    await Assert.That(message).Contains("OrderView");
    await Assert.That(message).Contains("ArchiveOrders");
    await Assert.That(message).Contains("NeverShowsStaleOrder");
  }

  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task AStrictPerspective_DeclaringTheCollectiveHandlerItself_IsAnErrorAsync() {
    var source = COLLECTIVE_PREAMBLE + _perspective(STRICT,
      extra: "[CollectiveApplyFor] public ICollectiveSpec<Order> Archive(ArchiveOrders e) => null!;");

    var reported = await ReportedAsync(source, ID);

    await Assert.That(reported.Length).IsEqualTo(1);
    await Assert.That(LocatedText(reported[0])).IsEqualTo("Archive");
  }

  [Test]
  [Arguments("")]
  [Arguments("[PerspectiveOrderGuarantee(PerspectiveOrderGuarantee.RepairsAfter)]")]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task APerspectiveThatKeepsTheDefaultGuarantee_IsNotReportedAsync(string guarantee) {
    await Assert.That(await ReportedAsync(COLLECTIVE_PREAMBLE + _perspective(guarantee) + HANDLER, ID)).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task AMisShapedCollectiveHandler_IsLeftToWhiz116_NotReportedHereAsync() {
    const string handler = """
        public class OrderCollectives {
          [CollectiveApplyFor] public Order Apply(ArchiveOrders e) => null!;
        }
        """;

    await Assert.That(await ReportedAsync(COLLECTIVE_PREAMBLE + _perspective(STRICT) + handler, ID)).IsEmpty()
      .Because("a handler the framework never binds applies nothing; WHIZ116 says why");
  }

  [Test]
  [RequiresAssemblyFiles]
  [RequiresUnreferencedCode("Finds the analyzers by reflection.")]
  public async Task AStrictPerspective_OfAModelNoCollectiveIsAppliedTo_IsNotReportedAsync() {
    await Assert.That(await ReportedAsync(COLLECTIVE_PREAMBLE + _perspective(STRICT, model: "Invoice") + HANDLER, ID)).IsEmpty();
  }
}
