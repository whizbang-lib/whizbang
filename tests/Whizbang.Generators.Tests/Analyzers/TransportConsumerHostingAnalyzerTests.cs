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
/// WHIZ502 (#3144): the transport consumer worker is hosted by <c>AddTransportConsumer</c> and nothing else. Hosting it by
/// hand skipped the registrations it depends on, so the host failed container validation on the first missing one, or,
/// once that was registered by hand too, ran without health, readiness or broker filtering.
/// </summary>
[Category("Analyzers")]
public class TransportConsumerHostingAnalyzerTests {

  private const string PRELUDE = """
    using System;
    using Microsoft.Extensions.DependencyInjection;
    using Microsoft.Extensions.Hosting;
    using Whizbang.Core.Startup;
    using Whizbang.Core.Transports;
    using Whizbang.Core.Workers;

    namespace App;

    public static class Registrations {
      static TransportConsumerWorker Build(IServiceProvider sp) => throw new NotImplementedException();

    """;

  private const string POSTLUDE = """

    }
    """;

  [Test]
  [RequiresAssemblyFiles]
  public async Task AddWhizbangWorker_OfTheConsumer_IsReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      public static void Add(IServiceCollection services) {
        services.AddWhizbangWorker<TransportConsumerWorker>();
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(1);
    await Assert.That(diagnostics[0].Id).IsEqualTo("WHIZ502");
    await Assert.That(diagnostics[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture))
      .Contains("AddTransportConsumer").And.Contains("AddWhizbangWorker");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AddWhizbangWorker_WithAFactoryThatBuildsTheConsumer_IsReportedOnceAsync() {
    var diagnostics = await _analyzeAsync("""
      public static void Add(IServiceCollection services) {
        services.AddWhizbangWorker(StartupStage.AcceptingCommands, sp => new TransportConsumerWorker(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!));
      }
      """);

    await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["WHIZ502"])
      .Because("the inferred type argument and the new name the same registration, which is one finding");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AddWhizbangWorker_WithAFactoryMethodGroupReturningTheConsumer_IsReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      public static void Add(IServiceCollection services) {
        services.AddWhizbangWorker(StartupStage.AcceptingCommands, Build);
      }
      """);

    await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["WHIZ502"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AddHostedService_OfTheConsumer_IsReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      public static void Add(IServiceCollection services) {
        services.AddHostedService<TransportConsumerWorker>();
      }
      """);

    await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["WHIZ502"]);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AddSingleton_OfIHostedService_BuildingTheConsumer_IsReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      public static void Add(IServiceCollection services) {
        services.AddSingleton<IHostedService>(sp => Build(sp));
        services.AddSingleton<IHostedService>(sp => new TransportConsumerWorker(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!));
      }
      """);

    await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["WHIZ502"])
      .Because("a factory that builds the worker with new is hosting it; one that calls a method returning it is not visible as such, and the first line is not reported");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ServiceDescriptor_NamingTheConsumer_IsReportedOnceAsync() {
    var diagnostics = await _analyzeAsync("""
      public static void Add(IServiceCollection services) {
        services.Add(ServiceDescriptor.Singleton<IHostedService, TransportConsumerWorker>());
        services.Add(new ServiceDescriptor(typeof(IHostedService), typeof(TransportConsumerWorker), ServiceLifetime.Singleton));
        new HostServices().Add(new ServiceDescriptor(typeof(IHostedService), typeof(TransportConsumerWorker), ServiceLifetime.Singleton));
      }
      """, """
      public sealed class HostServices : System.Collections.Generic.List<ServiceDescriptor>, IServiceCollection;
      """);

    await Assert.That(diagnostics.Select(d => d.Id)).IsEquivalentTo(["WHIZ502", "WHIZ502", "WHIZ502"])
      .Because("each registration is one finding, at the innermost call that names the worker");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ConstructingTheConsumerOutsideARegistration_IsNotReportedAsync() {
    // A test that drives the worker directly builds it with new; that hosts nothing.
    var diagnostics = await _analyzeAsync("""
      public static TransportConsumerWorker Make() =>
        new TransportConsumerWorker(null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!, null!);

      public static void Add(IServiceCollection services) {
        services.AddSingleton(new TransportConsumerOptions());
        services.AddWhizbangWorker<OtherWorker>();
        var names = new System.Collections.Generic.List<int>();
        names.Add(System.Linq.Enumerable.Count(names));
        _ = System.Linq.Enumerable.Any(names);
      }
      """, """
      public sealed class OtherWorker : BackgroundService {
        protected override System.Threading.Tasks.Task ExecuteAsync(System.Threading.CancellationToken stoppingToken) => System.Threading.Tasks.Task.CompletedTask;
      }
      """);

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ACompilationWithoutWhizbangCore_IsNotAnalyzedAsync() {
    var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
      "NoCore",
      [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public class C { }")],
      [SharedMetadataReferences.FromFile(typeof(object).Assembly.Location)]);

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<TransportConsumerHostingAnalyzer>(compilation);

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ACompilationWithoutServiceCollections_IsNotAnalyzedAsync() {
    // Whizbang.Core without the dependency injection abstractions: nothing to register the worker in.
    var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
      "NoDi",
      [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText("public class C { }")],
      [SharedMetadataReferences.FromFile(typeof(object).Assembly.Location),
       SharedMetadataReferences.FromFile(typeof(Whizbang.Core.Workers.TransportConsumerWorker).Assembly.Location)]);

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<TransportConsumerHostingAnalyzer>(compilation);

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ACompilationWithAServiceCollectionButNoDescriptor_IsNotAnalyzedAsync() {
    var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
      "NoDescriptor",
      [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
        "namespace Microsoft.Extensions.DependencyInjection { public interface IServiceCollection { } }")],
      [SharedMetadataReferences.FromFile(typeof(object).Assembly.Location),
       SharedMetadataReferences.FromFile(typeof(Whizbang.Core.Workers.TransportConsumerWorker).Assembly.Location)]);

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<TransportConsumerHostingAnalyzer>(compilation);

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task TheAssemblyThatDefinesTheWorker_IsNotAnalyzedAsync() {
    // Whizbang.Core's own AddTransportConsumer builds the worker in a factory; it is the registration the rule points to.
    var source = """
      using System;
      using Microsoft.Extensions.DependencyInjection;
      using Microsoft.Extensions.Hosting;
      namespace Whizbang.Core.Workers {
        public sealed class TransportConsumerWorker : BackgroundService {
          protected override System.Threading.Tasks.Task ExecuteAsync(System.Threading.CancellationToken stoppingToken) => System.Threading.Tasks.Task.CompletedTask;
        }
        public static class Own {
          public static void Add(IServiceCollection services) => services.AddHostedService<TransportConsumerWorker>();
        }
      }
      """;
    var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
      "Whizbang.Core",
      [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)],
      _references(includeCore: false),
      new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<TransportConsumerHostingAnalyzer>(compilation);

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task APragmaSuppressesIt_ForAFixtureThatSubstitutesTheWorkersCollaboratorsAsync() {
    var diagnostics = await _analyzeAsync("""
      public static void Add(IServiceCollection services) {
      #pragma warning disable WHIZ502
        services.AddHostedService<TransportConsumerWorker>();
      #pragma warning restore WHIZ502
      }
      """);

    await Assert.That(diagnostics).IsEmpty();
  }

  [RequiresAssemblyFiles]
  private static async Task<List<Diagnostic>> _analyzeAsync(string members, string extraTypes = "") {
    var source = PRELUDE + members + POSTLUDE + extraTypes;
    var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
      "App",
      [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(source)],
      _references(includeCore: true),
      new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
    await Assert.That(errors).IsEmpty().Because("the source must bind, or the analyzer is measured on error types");

    var diagnostics = await AnalyzerTestHelper.GetDiagnosticsAsync<TransportConsumerHostingAnalyzer>(compilation);
    return [.. diagnostics.Where(d => d.Id == "WHIZ502")];
  }

  [RequiresAssemblyFiles]
  private static List<MetadataReference> _references(bool includeCore) {
    var runtime = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
    var references = new List<MetadataReference> {
      SharedMetadataReferences.FromFile(typeof(object).Assembly.Location),
      SharedMetadataReferences.FromFile(Path.Combine(runtime, "System.Runtime.dll")),
      SharedMetadataReferences.FromFile(Path.Combine(runtime, "netstandard.dll")),
      SharedMetadataReferences.FromFile(Path.Combine(runtime, "System.ComponentModel.dll")),
      SharedMetadataReferences.FromFile(typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection).Assembly.Location),
      SharedMetadataReferences.FromFile(typeof(Microsoft.Extensions.DependencyInjection.ServiceCollectionHostedServiceExtensions).Assembly.Location),
      SharedMetadataReferences.FromFile(typeof(Microsoft.Extensions.Hosting.IHostedService).Assembly.Location),
      SharedMetadataReferences.FromFile(typeof(Microsoft.Extensions.Logging.ILogger<>).Assembly.Location),
      SharedMetadataReferences.FromFile(typeof(Microsoft.Extensions.Options.IOptions<>).Assembly.Location),
      SharedMetadataReferences.FromFile(typeof(System.Text.Json.JsonSerializerOptions).Assembly.Location),
      SharedMetadataReferences.FromFile(Path.Combine(runtime, "System.Collections.dll")),
      SharedMetadataReferences.FromFile(Path.Combine(runtime, "System.Linq.dll")),
    };
    if (includeCore) {
      references.Add(SharedMetadataReferences.FromFile(typeof(Whizbang.Core.Workers.TransportConsumerWorker).Assembly.Location));
    }
    return references;
  }
}
