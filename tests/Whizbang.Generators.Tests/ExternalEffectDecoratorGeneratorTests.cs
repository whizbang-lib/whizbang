// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;

namespace Whizbang.Generators.Tests;

/// <summary>
/// #2714: the generator writes a decorator for each interface an AddExternalEffect call names, sending every method
/// through the gate and passing properties, indexers and events through; a type it cannot gate is reported.
/// </summary>
/// <code-under-test>src/Whizbang.Generators/ExternalEffectDecoratorGenerator.cs</code-under-test>
public class ExternalEffectDecoratorGeneratorTests {
  private const string SOURCE = """
    using System;
    using System.Threading;
    using System.Threading.Tasks;
    using Microsoft.Extensions.DependencyInjection;
    using Whizbang.Core.OperatingMode;

    namespace MyApp;

    public interface IBase {
      Task<bool> VerifyAsync(string domain);
    }

    public interface IMailClient : IBase {
      Task SendAsync(string @event, CancellationToken cancellationToken);
      Task<int> CountAsync();
      ValueTask PingAsync();
      ValueTask<string?> NameAsync();
      void Log(params string[] lines);
      int Add(int a, int b);
      string Region { get; set; }
      string Mode { get; init; }
      string WriteOnly { set; }
      System.Collections.Generic.List<int> Items();
      string this[int index] { get; }
      event EventHandler? Sent;
      static string Static() => "not gated";
    }

    public static class Startup {
      public static void Configure(IServiceCollection services) {
        services.AddExternalEffect<IMailClient>("billing.email");
        services.AddExternalEffect<IMailClient>("billing.email");
        ExternalEffectServiceCollectionExtensions.AddExternalEffect<IMailClient>(services, "billing.email");
        services.AddExternalEffect<IBase>("partners.verify");
        services.AddSingleton<IMailClient>(_ => null!);
        services.Other<IMailClient>();
      }

      public static IServiceCollection Other<T>(this IServiceCollection services) => services;
    }
    """;

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WritesOneDecoratorPerInterface_ThatCompilesAsync() {
    var (result, output) = GeneratorTestHelper.RunGeneratorWithFullReferences(new ExternalEffectDecoratorGenerator(), SOURCE);
    var generated = GeneratorTestHelper.GetGeneratedSource(result, "ExternalEffectDecorators.g.cs");

    await Assert.That(generated).IsNotNull();
    await Assert.That(generated!.Split("ExternalEffectDecorators.Register<global::MyApp.IMailClient>").Length - 1).IsEqualTo(1);
    // One decorator per interface, in a stable order.
    await Assert.That(generated.IndexOf("Register<global::MyApp.IBase>", StringComparison.Ordinal))
      .IsLessThan(generated.IndexOf("Register<global::MyApp.IMailClient>", StringComparison.Ordinal));
    await Assert.That(generated).Contains("RunTaskAsync(_gate, _capability, \"IMailClient.SendAsync\", () => _inner.SendAsync(@event, cancellationToken), cancellationToken)");
    await Assert.That(generated).Contains("\"IBase.VerifyAsync\"");
    await Assert.That(generated).Contains("RunValueTaskAsync(_gate, _capability, \"IMailClient.PingAsync\"");
    await Assert.That(generated).Contains("global::System.Threading.CancellationToken.None");
    await Assert.That(generated).Contains("params string[] lines");
    await Assert.That(generated).Contains("init => throw new global::System.NotSupportedException");
    await Assert.That(generated).Contains("WriteOnly { set => _inner.WriteOnly = value; }");
    await Assert.That(generated).Contains("return global::Whizbang.Core.OperatingMode.ExternalEffectDecorators.Run(_gate, _capability, \"IMailClient.Items\"");
    await Assert.That(generated).Contains("this[int index] { get => _inner[index]; }");
    await Assert.That(generated).Contains("add => _inner.Sent += value;");
    await Assert.That(generated).DoesNotContain("Static");
    await Assert.That(output.GetDiagnostics().Where(d => d.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error)).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_AnUndecoratableType_IsReportedAsync() {
    const string source = """
      using System.Threading.Tasks;
      using Microsoft.Extensions.DependencyInjection;
      using Whizbang.Core.OperatingMode;

      namespace MyApp;

      public sealed class NotAnInterface;
      public interface IGeneric { Task SendAsync<T>(T item); }
      public interface IByRef { void Read(out int value); }
      public interface IReturnsByRef { ref int Slot(); }
      public interface IReadonlyRef { ref readonly int Peek(); }
      public static class Holder { private interface IHidden { void Go(); } public static void Use(IServiceCollection s) => s.AddExternalEffect<IHidden>("x"); }
      public class Outer {
        protected interface IProtected { void Go(); }
        private protected interface IPrivateProtected { void Go(); }
        public interface INested { void Go(); }
        public static void Use(IServiceCollection s) {
          s.AddExternalEffect<IProtected>("x");
          s.AddExternalEffect<IPrivateProtected>("x");
          s.AddExternalEffect<INested>("x");
        }
      }

      public static class Elsewhere {
        public static string AddExternalEffect<T>(this string s) => s;
      }

      public static class Startup {
        public static void Configure(IServiceCollection services) {
          services.AddExternalEffect<NotAnInterface>("x");
          services.AddExternalEffect<IGeneric>("x");
          services.AddExternalEffect<IByRef>("x");
          services.AddExternalEffect<IReturnsByRef>("x");
          services.AddExternalEffect<IReadonlyRef>("x");
          services.AddExternalEffect<IByRef>();
          "x".AddExternalEffect<int>();
        }
      }
      """;
    // The source does not compile (one call names no capability), so a call whose method cannot be resolved is skipped.
    var (result, _) = GeneratorTestHelper.RunGeneratorWithFullReferences(new ExternalEffectDecoratorGenerator(), source);

    var messages = result.Diagnostics.Where(d => d.Id == "WHIZ182").Select(d => d.GetMessage(System.Globalization.CultureInfo.InvariantCulture)).ToList();
    await Assert.That(messages).Count().IsEqualTo(8);
    await Assert.That(messages.Any(m => m.Contains("it is not an interface", StringComparison.Ordinal))).IsTrue();
    await Assert.That(messages.Any(m => m.Contains("has type parameters", StringComparison.Ordinal))).IsTrue();
    await Assert.That(messages.Count(m => m.Contains("passes by reference", StringComparison.Ordinal))).IsEqualTo(3);
    await Assert.That(messages.Count(m => m.Contains("cannot name it", StringComparison.Ordinal))).IsEqualTo(3);
    // A nested interface generated code can name is decorated.
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "ExternalEffectDecorators.g.cs")).Contains("global::MyApp.Outer.INested");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task Generator_WhenEveryCallIsRefused_WritesNoFileAsync() {
    const string source = """
      using Microsoft.Extensions.DependencyInjection;
      using Whizbang.Core.OperatingMode;

      namespace MyApp;

      public sealed class NotAnInterface;

      public static class Startup {
        public static void Configure(IServiceCollection services) => services.AddExternalEffect<NotAnInterface>("x");
      }
      """;
    var (result, _) = GeneratorTestHelper.RunGeneratorWithFullReferences(new ExternalEffectDecoratorGenerator(), source);

    await Assert.That(result.Diagnostics.Count(d => d.Id == "WHIZ182")).IsEqualTo(1);
    await Assert.That(GeneratorTestHelper.GetGeneratedSource(result, "ExternalEffectDecorators.g.cs")).IsNull();
  }
}
