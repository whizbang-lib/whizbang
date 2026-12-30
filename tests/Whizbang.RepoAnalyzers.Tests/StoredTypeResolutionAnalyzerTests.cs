// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;

namespace Whizbang.RepoAnalyzers.Tests;

/// <summary>
/// WHIZ617: a stored or received type name becomes a type only through the shared resolver, a type marked
/// <c>[TypeNameAuthority]</c>. Six places each looked names up their own way, and a rename was understood by some of them:
/// events were skipped on read, messages discarded on receipt and queued work deleted at startup.
/// </summary>
public class StoredTypeResolutionAnalyzerTests {
  private const string PRELUDE = """
    using System;
    namespace Whizbang.Core.Serialization {
      public static class JsonContextRegistry {
        public static object? GetTypeInfoByName(string name, object options) => null;
        public static bool TryGetTypeByName(string name, out Type? type) { type = null; return false; }
        public static bool TryGetTypeByFullName(string name, out Type? type) { type = null; return false; }
        public static bool TryGetNameByDiscriminator(string name, out string? stored) { stored = null; return false; }
        public static object CreateCombinedOptions() => new();
      }
    }
    namespace Other {
      public static class JsonContextRegistry {
        public static object? GetTypeInfoByName(string name, object options) => null;
      }
    }
    [AttributeUsage(AttributeTargets.Class)]
    sealed class TypeNameAuthorityAttribute : Attribute { }

    """;

  [Test]
  public async Task Descriptor_IsARepositoryRuleReportedAsAnErrorAsync() {
    var descriptor = new StoredTypeResolutionAnalyzer().SupportedDiagnostics.Single();

    await Assert.That(descriptor.Id).IsEqualTo("WHIZ617");
    await Assert.That(descriptor.DefaultSeverity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(descriptor.IsEnabledByDefault).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles()]
  [Arguments("_ = Whizbang.Core.Serialization.JsonContextRegistry.GetTypeInfoByName(name, new object());")]
  [Arguments("_ = Whizbang.Core.Serialization.JsonContextRegistry.TryGetTypeByName(name, out _);")]
  [Arguments("_ = Whizbang.Core.Serialization.JsonContextRegistry.TryGetTypeByFullName(name, out _);")]
  [Arguments("_ = Whizbang.Core.Serialization.JsonContextRegistry.TryGetNameByDiscriminator(name, out _);")]
  [Arguments("Func<string, object, object?> lookup = Whizbang.Core.Serialization.JsonContextRegistry.GetTypeInfoByName;")]
  public async Task ALookupOutsideTheResolver_IsReportedAsync(string statement) {
    var diagnostics = await _analyzeAsync($$"""
      class C { static void M(string name) { {{statement}} } }
      """);

    await Assert.That(diagnostics.Count(d => d.Id == "WHIZ617")).IsEqualTo(1)
      .Because("the lookup knows only the names it was given, so each caller decides for itself what a rename means");
    await Assert.That(diagnostics[0].GetMessage(System.Globalization.CultureInfo.InvariantCulture)).Contains("StoredTypeResolver")
      .Because("the message names what to use instead");
  }

  [Test]
  [RequiresAssemblyFiles()]
  [Arguments("[TypeNameAuthority] class C { static void M(string name) { _ = Whizbang.Core.Serialization.JsonContextRegistry.TryGetTypeByName(name, out _); } }")]
  [Arguments("[TypeNameAuthority] class C { class Nested { static void M(string name) { _ = Whizbang.Core.Serialization.JsonContextRegistry.TryGetTypeByName(name, out _); } } }")]
  [Arguments("class C { static void M() { _ = Whizbang.Core.Serialization.JsonContextRegistry.CreateCombinedOptions(); } }")]
  [Arguments("class C { static void M(string name) { _ = Other.JsonContextRegistry.GetTypeInfoByName(name, new object()); } }")]
  [Arguments("class C { static string M() => nameof(Whizbang.Core.Serialization.JsonContextRegistry.GetTypeInfoByName); }")]
  public async Task TheResolverItself_AndAnythingThatIsNotALookup_IsNotReportedAsync(string source) =>
    await Assert.That(await _analyzeAsync(source)).IsEmpty();

  private static async Task<IReadOnlyList<Diagnostic>> _analyzeAsync(string source) {
    var errors = RepoAnalyzerTestHelper.CreateCompilation(PRELUDE + source).GetDiagnostics()
      .Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.ToString()).ToList();
    if (errors.Count > 0) {
      throw new InvalidOperationException("The snippet does not compile: " + string.Join("; ", errors));
    }
    return await RepoAnalyzerTestHelper.GetDiagnosticsAsync<StoredTypeResolutionAnalyzer>(PRELUDE + source);
  }
}
