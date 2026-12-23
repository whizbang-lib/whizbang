// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Whizbang.TestAnalyzers.Tests;

/// <summary>
/// WHIZ615 (#3275): a test fixture that builds a Testcontainers resource itself gets Testcontainers' defaults: a resource
/// reaper started once per process under a name fixed for the process, a start whose failure leaves the resource
/// behind, and readiness that is whatever the builder's wait strategy says. One reaper start that failed on a loaded
/// Docker host failed every later container of the process. The build rejects the direct build in every test project, so
/// a new fixture starts its containers through <c>ReaperFreeContainers</c> like every other one. The sources compile
/// against the Testcontainers this repository pins, so the rule is tested on the real builder types.
/// </summary>
public class ReaperFreeContainerAnalyzerTests {
  private const string USINGS = """
    using System.Threading.Tasks;
    using DotNet.Testcontainers.Builders;
    using DotNet.Testcontainers.Containers;
    using Testcontainers.Azurite;

    """;

  private static Task<ImmutableArray<Diagnostic>> _analyzeAsync(string source) =>
    AnalyzerHarness.AnalyzeAsync(new ReaperFreeContainerAnalyzer(), USINGS + source);

  private static string _message(Diagnostic diagnostic) => diagnostic.GetMessage(CultureInfo.InvariantCulture);

  [Test]
  public async Task AContainerBuilderBuiltDirectly_ReportsWhiz615Async() {
    var diagnostics = await _analyzeAsync("""
      public static class Fixture {
        public static IContainer Start() => new ContainerBuilder("redis:7").Build();
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(1);
    await Assert.That(diagnostics[0].Id).IsEqualTo("WHIZ615");
    await Assert.That(diagnostics[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(_message(diagnostics[0])).Contains("ContainerBuilder").And.Contains("ReaperFreeContainers");
  }

  [Test]
  public async Task AModuleBuilderBuiltDirectly_IsReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      public static class Fixture {
        public static AzuriteContainer Start() => new AzuriteBuilder("mcr.microsoft.com/azure-storage/azurite:latest").WithCommand("--skipApiVersionCheck").Build();
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(1);
    await Assert.That(_message(diagnostics[0])).Contains("AzuriteBuilder");
  }

  [Test]
  public async Task ABuilderHeldInAVariable_IsReportedWhereItIsBuiltAsync() {
    var diagnostics = await _analyzeAsync("""
      public static class Fixture {
        public static IContainer Start() {
          var builder = new ContainerBuilder("redis:7").WithPortBinding(6379, true);
          var container = builder.Build();
          return container;
        }
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(1);
    await Assert.That(diagnostics[0].Location.GetLineSpan().StartLinePosition.Line).IsEqualTo(7)
      .Because("the diagnostic sits on the Build call, the line to change, not on the builder's construction");
  }

  [Test]
  public async Task ANetworkBuiltDirectly_IsReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      using DotNet.Testcontainers.Networks;
      public static class Fixture {
        public static INetwork Create() => new NetworkBuilder().Build();
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(1);
    await Assert.That(_message(diagnostics[0])).Contains("NetworkBuilder");
  }

  [Test]
  public async Task ABuildThroughTheBuilderInterface_IsReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      using Docker.DotNet.Models;
      public static class Fixture {
        public static IContainer Start(IAbstractBuilder<ContainerBuilder, IContainer, CreateContainerParameters> builder) => builder.Build();
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ABuilderHandedToTheHelperUnbuilt_IsNotReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      public static class ReaperFreeContainers {
        public static Task<IContainer> StartAsync(ContainerBuilder builder) => Task.FromResult<IContainer>(null!);
      }
      public static class Fixture {
        public static Task<IContainer> StartAsync() => ReaperFreeContainers.StartAsync(new ContainerBuilder("redis:7").WithPortBinding(6379, true));
      }
      """);

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  public async Task ABuildMethodOfAnotherBuilder_IsNotReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      public sealed class ReportBuilder { public string Build() => ""; }
      public static class Fixture {
        public static string Report() => new System.Text.StringBuilder().Append(new ReportBuilder().Build()).ToString();
      }
      """);

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  public async Task ACompilationWithoutTestcontainers_IsNotAnalyzedAsync() {
    var diagnostics = await AnalyzerHarness.AnalyzeWithoutAsync(new ReaperFreeContainerAnalyzer(), """
      public sealed class ContainerBuilder { public object Build() => new(); }
      public static class Fixture { public static object Start() => new ContainerBuilder().Build(); }
      """, excludedAssemblyPrefix: "Testcontainers");

    await Assert.That(diagnostics).IsEmpty()
      .Because("a look-alike builder outside Testcontainers is not a Testcontainers resource");
  }
}
