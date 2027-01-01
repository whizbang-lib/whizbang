// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Analyzers;

namespace Whizbang.Generators.Tests.Analyzers;

/// <summary>
/// WHIZ049 (#3063): a model maps one pre-upgrade deletion marker to framework state, so a second
/// <c>[SoftDeleteMarker]</c> on it is an error at that member: the backfill would read only the first and the second would
/// be silently ignored.
/// </summary>
[Category("Analyzers")]
public class SoftDeleteMarkerAnalyzerTests {
  private const string ID = "WHIZ049";

  [Test]
  [RequiresAssemblyFiles]
  public async Task ASecondMarker_IsAnError_AtTheSecondMemberAsync() {
    const string source = """
      using System;
      using Whizbang.Core.Attributes;
      namespace Shop;
      public class Order {
        [SoftDeleteMarker] public DateTimeOffset? DeletedAt { get; init; }
        [SoftDeleteMarker] public bool IsDeleted { get; init; }
      }
      """;

    var diagnostics = (await AnalyzerTestHelper.GetDiagnosticsAsync<SoftDeleteMarkerAnalyzer>(source))
      .Where(d => d.Id == ID).ToList();

    await Assert.That(diagnostics).Count().IsEqualTo(1);
    await Assert.That(diagnostics[0].Severity).IsEqualTo(Microsoft.CodeAnalysis.DiagnosticSeverity.Error);
    var location = diagnostics[0].Location;
    await Assert.That(location.SourceTree!.ToString().Substring(location.SourceSpan.Start, location.SourceSpan.Length))
      .IsEqualTo("IsDeleted");
    var message = diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture);
    await Assert.That(message).Contains("Shop.Order");
    await Assert.That(message).Contains("DeletedAt");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task OneMarker_OrNone_IsNotReported_AndAFieldCountsAsAMemberAsync() {
    const string source = """
      using System;
      using Whizbang.Core.Attributes;
      namespace Shop;
      public class Order { [SoftDeleteMarker] public DateTimeOffset? DeletedAt { get; init; } }
      public class Invoice { public bool IsDeleted { get; init; } }
      public class Ticket {
        [SoftDeleteMarker] public bool Closed;
        [SoftDeleteMarker] public bool Archived;
      }
      """;

    var diagnostics = (await AnalyzerTestHelper.GetDiagnosticsAsync<SoftDeleteMarkerAnalyzer>(source))
      .Where(d => d.Id == ID).ToList();

    await Assert.That(diagnostics).Count().IsEqualTo(1).Because("only Ticket declares two");
    var location = diagnostics[0].Location;
    await Assert.That(location.SourceTree!.ToString().Substring(location.SourceSpan.Start, location.SourceSpan.Length))
      .IsEqualTo("Archived");
  }

  // The generator resolves the marker over the base types too, the model's own members first: a marker on a base class
  // plus one on the derived class leaves the base's silently ignored, so the derived class is reported at its marker.
  [Test]
  [RequiresAssemblyFiles]
  public async Task AnInheritedMarker_PlusOneOnTheDerivedModel_IsAnError_AtTheDerivedMarkerAsync() {
    const string source = """
      using System;
      using Whizbang.Core.Attributes;
      namespace Shop;
      public class Entity { [SoftDeleteMarker] public bool IsDeleted { get; init; } }
      public class Order : Entity { [SoftDeleteMarker] public DateTimeOffset? DeletedAt { get; init; } }
      """;

    var diagnostics = (await AnalyzerTestHelper.GetDiagnosticsAsync<SoftDeleteMarkerAnalyzer>(source))
      .Where(d => d.Id == ID).ToList();

    await Assert.That(diagnostics).Count().IsEqualTo(1);
    var location = diagnostics[0].Location;
    await Assert.That(location.SourceTree!.ToString().Substring(location.SourceSpan.Start, location.SourceSpan.Length))
      .IsEqualTo("DeletedAt");
    var message = diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture);
    await Assert.That(message).Contains("Shop.Order");
    await Assert.That(message).Contains("IsDeleted");
  }

  // A model that only inherits its one marker maps that marker and is not reported; neither is its base.
  [Test]
  [RequiresAssemblyFiles]
  public async Task AnInheritedMarker_Alone_IsNotReportedAsync() {
    const string source = """
      using System;
      using Whizbang.Core.Attributes;
      namespace Shop;
      public class Entity { [SoftDeleteMarker] public bool IsDeleted { get; init; } }
      public class Order : Entity { public DateTimeOffset? PlacedAt { get; init; } }
      """;

    var diagnostics = (await AnalyzerTestHelper.GetDiagnosticsAsync<SoftDeleteMarkerAnalyzer>(source))
      .Where(d => d.Id == ID).ToList();

    await Assert.That(diagnostics).IsEmpty();
  }
}
