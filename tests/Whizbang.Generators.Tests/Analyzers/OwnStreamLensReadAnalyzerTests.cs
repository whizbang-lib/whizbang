// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Analyzers;

namespace Whizbang.Generators.Tests.Analyzers;

/// <summary>
/// WHIZ902 (#2640): a receptor reads its own message's stream through a lens. The lens answers with the row as the
/// perspective last wrote it, which may not hold the stream's latest events yet; the stream model folds them in.
/// </summary>
/// <docs>operations/diagnostics/whiz902</docs>
[Category("Analyzers")]
public class OwnStreamLensReadAnalyzerTests {
  private const string PRELUDE = """
using System;
using System.Threading;
using System.Threading.Tasks;
using Whizbang.Core;
using Whizbang.Core.Lenses;

namespace TestApp;

public readonly record struct ListId(Guid Value);
public record AddRow : ICommand {
  [StreamId] public Guid ListId { get; init; }
  public Guid OtherId { get; init; }
}
public record AddTypedRow : ICommand { [StreamId] public ListId ListId { get; init; } }
public class Renamed : ICommand, IHasStreamId { public Guid StreamId { get; set; } }
public record RowsModel { [StreamId] public Guid ListId { get; init; } }

""";

  private static async Task<List<Diagnostic>> _reportedAsync(string body) {
    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<OwnStreamLensReadAnalyzer>(PRELUDE + body);
    return [.. diagnostics.Where(d => d.Id == "WHIZ902")];
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AReceptorReadingItsMessagesStreamThroughTheDefaultScope_ReportsWHIZ902Async() {
    var reported = await _reportedAsync("""
public class AddRowReceptor(ILensQuery<RowsModel> rows) : IReceptor<AddRow> {
  public async ValueTask HandleAsync(AddRow message, CancellationToken cancellationToken = default) {
    _ = await rows.DefaultScope.GetByIdAsync(message.ListId, cancellationToken);
  }
}
""");

    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(reported[0].Severity).IsEqualTo(DiagnosticSeverity.Warning);
    var text = reported[0].GetMessage(CultureInfo.InvariantCulture);
    await Assert.That(text).Contains("AddRowReceptor");
    await Assert.That(text).Contains("AddRow.ListId");
    await Assert.That(text).Contains("IStreamModel<RowsModel>");
    // #2674: the fix the message names keeps the lens's scoping, so following it never widens what the receptor reads
    await Assert.That(text).Contains("scoped to the caller as the lens's default scope is");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_TheLegacyLensRead_ReportsWHIZ902Async() {
    var reported = await _reportedAsync("""
#pragma warning disable CS0618
public class AddRowReceptor(ILensQuery<RowsModel> rows) : IReceptor<AddRow> {
  public async ValueTask HandleAsync(AddRow message, CancellationToken cancellationToken = default) {
    _ = await rows.GetByIdAsync(message.ListId, cancellationToken);
  }
}
""");

    await Assert.That(reported).Count().IsEqualTo(1);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AStronglyTypedStreamIdsValue_ReportsWHIZ902Async() {
    var reported = await _reportedAsync("""
public class AddTypedRowReceptor(ILensQuery<RowsModel> rows) : IReceptor<AddTypedRow> {
  public async ValueTask HandleAsync(AddTypedRow message, CancellationToken cancellationToken = default) {
    _ = await rows.Scope(QueryScope.Global).GetByIdAsync(message.ListId.Value, cancellationToken);
  }
}
""");

    await Assert.That(reported).Count().IsEqualTo(1);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AnIHasStreamIdMessagesStreamId_ReportsWHIZ902Async() {
    var reported = await _reportedAsync("""
public class RenamedReceptor(ILensQuery<RowsModel> rows) : ISyncReceptor<Renamed> {
  public void Handle(Renamed message) {
    _ = rows.DefaultScope.GetByIdAsync(message.StreamId).Result;
  }
}
""");

    await Assert.That(reported).Count().IsEqualTo(1);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_AMultiModelLensRead_NamesTheModelItReadsAsync() {
    var reported = await _reportedAsync("""
public record OtherModel { [StreamId] public Guid Id { get; init; } }

#pragma warning disable CS0618
public class AddRowReceptor(ILensQuery<OtherModel, RowsModel> lens) : IReceptor<AddRow> {
  public async ValueTask HandleAsync(AddRow message, CancellationToken cancellationToken = default) {
    _ = await lens.GetByIdAsync<RowsModel>(message.ListId, cancellationToken);
  }
}
""");

    await Assert.That(reported).Count().IsEqualTo(1);
    await Assert.That(reported[0].GetMessage(CultureInfo.InvariantCulture)).Contains("IStreamModel<RowsModel>");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task Analyzer_ReadsThatAreNotOfTheMessagesOwnStream_ReportNothingAsync() {
    var reported = await _reportedAsync("""
public class AddRowReceptor(ILensQuery<RowsModel> rows) : IReceptor<AddRow> {
  private readonly AddRow _other = new();

  public async ValueTask HandleAsync(AddRow message, CancellationToken cancellationToken = default) {
    _ = await rows.DefaultScope.GetByIdAsync(message.OtherId, cancellationToken);
    _ = await rows.DefaultScope.GetByIdAsync(_other.ListId, cancellationToken);
    _ = await rows.DefaultScope.GetByIdAsync(Guid.Empty, cancellationToken);
    _ = await rows.DefaultScope.GetByIdAsync(new ListId(Guid.Empty).Value, cancellationToken);
    _ = await new Store().GetByIdAsync(message.ListId);
    _ = Helper(message);
  }

  private Task<RowsModel?> Helper(AddRow message) => rows.DefaultScope.GetByIdAsync(message.ListId);
}

public class Store {
  public Task<RowsModel?> GetByIdAsync(Guid id) => Task.FromResult<RowsModel?>(null);
}

public class NotAReceptor(ILensQuery<RowsModel> rows) {
  private readonly Task<RowsModel?> _eager = rows.DefaultScope.GetByIdAsync(Guid.Empty);
  public Task<RowsModel?> HandleAsync(AddRow message) => rows.DefaultScope.GetByIdAsync(message.ListId);
  public Task<RowsModel?> Handle() => rows.DefaultScope.GetByIdAsync(Guid.Empty);
  public Task<RowsModel?> Eager => _eager;
  public Task<RowsModel?> Handle(int unused) => rows.DefaultScope.GetByIdAsync(Guid.Empty);
}
""");

    await Assert.That(reported).IsEmpty()
      .Because("only a lens read of the receptor's own message's stream id, in its handler, can miss that stream's latest events");
  }
}
