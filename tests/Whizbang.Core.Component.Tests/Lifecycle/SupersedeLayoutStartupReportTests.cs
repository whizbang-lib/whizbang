// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Lifecycle;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// The startup report names the layout each superseding event type resolved to, and why (#2435), and warns about a
/// configuration entry that names no superseding type of this service.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Lifecycle/SupersedeLayoutStartupReport.cs</code-under-test>
/// <docs>fundamentals/events/superseding-events#startup-report</docs>
public class SupersedeLayoutStartupReportTests {
  public sealed record Kept;
  public sealed record Whole;

  private const string KEPT = "Whizbang.Core.Tests.Lifecycle.SupersedeLayoutStartupReportTests+Kept";

  [Test]
  public async Task Start_NamesEachTypesResolvedLayout_WithItsReason_AndWarnsAboutAnEntryThatNamesNoTypeAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[KEPT] = new SupersedingTypeOptions { Layout = SupersedeLayout.EnvelopeOnly, MarkerReplay = MarkerReplay.Skip };
    options.Types["MyApp.NotDeclaredHere"] = new SupersedingTypeOptions { Layout = SupersedeLayout.RemoveOlder };
    await using var provider = _services(options);
    var logs = provider.GetFakeLogCollector();
    var report = new SupersedeLayoutStartupReport(provider);

    await report.StartAsync(CancellationToken.None);
    await report.StopAsync(CancellationToken.None);

    var lines = logs.GetSnapshot();
    var kept = lines.Single(l => l.Level == LogLevel.Information && l.Message.Contains("+Kept", StringComparison.Ordinal));
    await Assert.That(kept.Message).Contains("EnvelopeOnly").And.Contains("marker replay Skip")
      .And.Contains($"set by Whizbang:EventStore:Superseding:Types:{KEPT}:Layout");
    var whole = lines.Single(l => l.Level == LogLevel.Information && l.Message.Contains("+Whole", StringComparison.Ordinal));
    await Assert.That(whole.Message).Contains("Default").And.Contains("marker replay Deliver").And.Contains("kept whole")
      .Because("a type on the default is told that nothing of it is given up, and what to choose to save space");
    var warning = lines.Single(l => l.Level == LogLevel.Warning);
    await Assert.That(warning.Message).Contains("Whizbang:EventStore:Superseding:Types:MyApp.NotDeclaredHere")
      .And.Contains("names no superseding event type");
  }

  [Test]
  public async Task Start_WithInformationOff_NamesNoType_AndStillWarnsAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types["MyApp.NotDeclaredHere"] = new SupersedingTypeOptions { Layout = SupersedeLayout.RemoveOlder };
    await using var provider = _services(options, LogLevel.Warning);
    var logs = provider.GetFakeLogCollector();

    await new SupersedeLayoutStartupReport(provider).StartAsync(CancellationToken.None);

    await Assert.That(logs.GetSnapshot().Select(l => l.Level)).IsEquivalentTo([LogLevel.Warning]);
  }

  [Test]
  public async Task Start_WithNoLogger_ReportsNothing_AndDoesNotFailAsync() {
    var services = new ServiceCollection();
    services.AddSingleton(SupersedeLayouts.Resolve(new SupersedingLayoutOptions(), [typeof(Whole)], _ => SupersedeLayout.Default));
    await using var provider = services.BuildServiceProvider();

    await new SupersedeLayoutStartupReport(provider).StartAsync(CancellationToken.None);
  }

  /// <summary>
  /// The report the pipeline registers (with the layouts, from configuration) is a hosted service the host starts: it
  /// resolves the layouts from the bound options and reports the entry that names no type of this service.
  /// </summary>
  [Test]
  public async Task TheRegisteredReport_IsStartedAsAHostedService_OverTheLayoutsBoundFromConfigurationAsync() {
    var services = new ServiceCollection();
    services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddFakeLogging());
    services.AddSingleton<Microsoft.Extensions.Configuration.IConfiguration>(
      new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
        ["Whizbang:EventStore:Superseding:Types:MyApp.Documents.EmbeddingUpdated:Layout"] = "EnvelopeOnly",
      }).Build());
    ProcessWideOptionsBinding.AddSupersedingLayouts(services);
    await using var provider = services.BuildServiceProvider();
    var hosted = provider.GetServices<IHostedService>().Single();

    await hosted.StartAsync(CancellationToken.None);
    await hosted.StopAsync(CancellationToken.None);

    await Assert.That(hosted).IsTypeOf<SupersedeLayoutStartupReport>();
    var warning = provider.GetFakeLogCollector().GetSnapshot().Single(l => l.Level == LogLevel.Warning);
    await Assert.That(warning.Message).Contains("Whizbang:EventStore:Superseding:Types:MyApp.Documents.EmbeddingUpdated")
      .And.Contains("names no superseding event type");
  }

  private static ServiceProvider _services(SupersedingLayoutOptions options, LogLevel minimum = LogLevel.Trace) {
    var services = new ServiceCollection();
    services.AddLogging(b => b.SetMinimumLevel(minimum).AddFakeLogging());
    services.AddSingleton(SupersedeLayouts.Resolve(options, [typeof(Kept), typeof(Whole)], _ => SupersedeLayout.Default));
    return services.BuildServiceProvider();
  }
}
