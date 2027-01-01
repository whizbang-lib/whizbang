// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Analyzers;

namespace Whizbang.Generators.Tests.Analyzers;

/// <summary>
/// WHIZ903 (#2640): [AwaitPerspectiveSync] on a receptor of a command. A local send never waits before it and the inbox
/// holds it until the perspective catches up; the stream model reads the stream's latest events without waiting.
/// </summary>
/// <docs>operations/diagnostics/whiz903</docs>
[Category("Analyzers")]
public class PerspectiveSyncOnCommandReceptorAnalyzerTests {
  private const string PRELUDE = """
using System;
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Perspectives.Sync;

namespace TestApp;

public record RowAdded : IEvent { [StreamId] public Guid ListId { get; init; } }
public record AddRow : ICommand { [StreamId] public Guid ListId { get; init; } }
public record RowsModel { [StreamId] public Guid ListId { get; init; } }
public class RowsPerspective : IPerspectiveFor<RowsModel, RowAdded> {
  public RowsModel Apply(RowsModel currentData, RowAdded @event) => currentData;
}

""";

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_OnACommandReceptor_ReportsWHIZ903AtTheAttributeAsync() {
    const string source = PRELUDE + """
[AwaitPerspectiveSync(typeof(RowsPerspective))]
public class AddRowReceptor : IReceptor<AddRow, RowAdded> {
  public ValueTask<RowAdded> HandleAsync(AddRow message, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(new RowAdded { ListId = message.ListId });
}
""";

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveSyncOnCommandReceptorAnalyzer>(source);

    var reported = diagnostics.Where(d => d.Id == "WHIZ903").ToList();
    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(reported[0].Severity).IsEqualTo(DiagnosticSeverity.Warning);
    var message = reported[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture);
    await Assert.That(message).Contains("AddRowReceptor");
    await Assert.That(message).Contains("AddRow");
    await Assert.That(message).Contains("IStreamModel<RowsModel>");
    await Assert.That(reported[0].Location.SourceTree!.ToString().Substring(reported[0].Location.SourceSpan.Start, 20))
      .IsEqualTo("AwaitPerspectiveSync");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_OnAVoidCommandReceptor_ReportsWHIZ903Async() {
    const string source = PRELUDE + """
[AwaitPerspectiveSync(typeof(RowsPerspective), EventTypes = [typeof(RowAdded)])]
public class AddRowReceptor : IReceptor<AddRow> {
  public ValueTask HandleAsync(AddRow message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
""";

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveSyncOnCommandReceptorAnalyzer>(source);

    await Assert.That(diagnostics.Count(d => d.Id == "WHIZ903")).IsEqualTo(1);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_OnAnEventReceptor_ReportsNothingAsync() {
    const string source = PRELUDE + """
[AwaitPerspectiveSync(typeof(RowsPerspective))]
public class RowAddedReceptor : IReceptor<RowAdded> {
  public ValueTask HandleAsync(RowAdded message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
""";

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveSyncOnCommandReceptorAnalyzer>(source);

    await Assert.That(diagnostics.Where(d => d.Id == "WHIZ903")).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_OnAReceptorOfEveryEvent_ReportsNothingAsync() {
    // A receptor of IEvent itself receives events, which a perspective applies, so waiting for one is meaningful
    const string source = PRELUDE + """
[AwaitPerspectiveSync(typeof(RowsPerspective))]
public class EveryEventReceptor : IReceptor<IEvent> {
  public ValueTask HandleAsync(IEvent message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
""";

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveSyncOnCommandReceptorAnalyzer>(source);

    await Assert.That(diagnostics.Where(d => d.Id == "WHIZ903")).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_OnASyncCommandReceptor_ReportsWHIZ903Async() {
    const string source = PRELUDE + """
[AwaitPerspectiveSync(typeof(RowsPerspective))]
public class AddRowReceptor : ISyncReceptor<AddRow> {
  public void Handle(AddRow message) { }
}
""";

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveSyncOnCommandReceptorAnalyzer>(source);

    await Assert.That(diagnostics.Count(d => d.Id == "WHIZ903")).IsEqualTo(1);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_ACommandReceptorWithoutTheAttribute_OrAClassThatIsNoReceptor_ReportsNothingAsync() {
    const string source = PRELUDE + """
[Obsolete("unrelated attribute")]
public class AddRowReceptor : IReceptor<AddRow> {
  public ValueTask HandleAsync(AddRow message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}

[AwaitPerspectiveSync(typeof(RowsPerspective))]
public class NotAReceptor { }
""";

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveSyncOnCommandReceptorAnalyzer>(source);

    await Assert.That(diagnostics.Where(d => d.Id == "WHIZ903")).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_APerspectiveTypeThatIsNoPerspective_NamesItsModelGenericallyAsync() {
    const string source = PRELUDE + """
[AwaitPerspectiveSync(typeof(string))]
public class AddRowReceptor : IReceptor<AddRow> {
  public ValueTask HandleAsync(AddRow message, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;
}
""";

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<PerspectiveSyncOnCommandReceptorAnalyzer>(source);

    var reported = diagnostics.Single(d => d.Id == "WHIZ903");
    await Assert.That(reported.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("IStreamModel<TModel>");
  }
}
