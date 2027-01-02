// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.SourceGuards;

/// <summary>
/// #3536: the shared contracts assembly loads in a browser WebAssembly client as well as on a server, and a change to
/// it never reads as an integrity rules change. These guards hold the project to that: the browser is a supported
/// platform (so a call to an API the browser lacks does not build), nothing is referenced but the dependency-free
/// <c>Whizbang.Rules</c>, the source uses only the listed namespaces and no reflection, and <c>Whizbang.Rules</c>
/// references nothing, so nothing in the contracts can enter the integrity rules' fingerprint or ledger.
/// </summary>
/// <docs>fundamentals/contracts/shared-contracts#what-may-go-in-it</docs>
[Category("Core")]
public partial class ContractsAssemblyGuardTests {
  private const string PROJECT = "src/Whizbang.Contracts/Whizbang.Contracts.csproj";

  /// <summary>The namespaces the contracts' source may import: base library ones a browser has, and the version types.</summary>
  private static readonly string[] _allowedNamespaces = [
    "System",
    "System.Collections.Generic",
    "System.Globalization",
    "System.Security.Cryptography",
    "System.Text",
    "Whizbang.Rules",
  ];

  [GeneratedRegex(@"^\s*(?:global\s+)?using\s+(?:static\s+)?(?<ns>[\w.]+)\s*;", RegexOptions.Multiline)]
  private static partial Regex UsingDirective();

  [GeneratedRegex(@"<(?<kind>ProjectReference|PackageReference)\s+Include=""(?<what>[^""]+)""")]
  private static partial Regex Reference();

  // Reflection, a consumer's types by Type, and what a browser or a pure function must not touch.
  [GeneratedRegex(@"\btypeof\s*\(|\.GetType\s*\(|System\.Reflection|\bActivator\b|\bAssembly\b|\bDateTime(?:Offset)?\.(?:Utc)?Now\b|\bTimeProvider\b|\bEnvironment\.|\bFile\.|\bThread\b|\bTask\.Run\b|\bModuleInitializer\b")]
  private static partial Regex Forbidden();

  [GeneratedRegex(@"//[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
  private static partial Regex Comments();

  [Test]
  public async Task TheProject_SupportsTheBrowser_AndReferencesOnlyTheRulesAsync() {
    var project = SourceTree.Repository.Read("src/Whizbang.Contracts", "*.csproj").Single(f => f.Path == PROJECT).Text;
    var references = Reference().Matches(project).Select(m => $"{m.Groups["kind"].Value} {m.Groups["what"].Value}").ToList();

    await Assert.That(project).Contains("<SupportedPlatform Include=\"browser\" />")
      .Because("with the browser named as a supported platform, a call to an API the browser lacks is a build error (CA1416)");
    await Assert.That(project).Contains("<IsAotCompatible>true</IsAotCompatible>");
    await Assert.That(project).Contains("<IsTrimmable>true</IsTrimmable>");
    await Assert.That(references).IsEquivalentTo(["ProjectReference ../Whizbang.Rules/Whizbang.Rules.csproj"])
      .Because("the contracts reference the version types in Whizbang.Rules and nothing else: no package, no server assembly");
  }

  [Test]
  public async Task TheRulesProject_ReferencesNothing_SoNoContractCanEnterAnIntegrityFingerprintAsync() {
    var rules = SourceTree.Repository.Read("src/Whizbang.Rules", "*.csproj").Single().Text;

    await Assert.That(Reference().Count(rules)).IsEqualTo(0)
      .Because("the reference between the two points one way: the integrity rules cannot see the contracts");
  }

  [Test]
  public async Task TheSource_UsesOnlyTheListedNamespaces_AndNoReflectionClockOrFileAsync() {
    var sources = SourceTree.Repository.Read("src/Whizbang.Contracts", "*.cs");
    await Assert.That(sources.Count).IsGreaterThanOrEqualTo(3).Because("precondition: the scan read the contracts' source");

    var offenders = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var file in sources) {
      var code = Comments().Replace(file.Text, string.Empty);
      foreach (var ns in UsingDirective().Matches(code).Select(m => m.Groups["ns"].Value).Where(ns => !_allowedNamespaces.Contains(ns))) {
        offenders.Add($"{file.Path}: using {ns}");
      }
      foreach (Match match in Forbidden().Matches(code)) {
        offenders.Add($"{file.Path}: {match.Value}");
      }
    }

    await Assert.That(offenders).IsEmpty()
      .Because("the shared contracts are pure functions over names that load in a browser: " + string.Join(", ", offenders));
  }

  [Test]
  public async Task TheGuard_FindsWhatItForbidsAsync() {
    await Assert.That(Forbidden().IsMatch("var t = typeof(Order);")).IsTrue();
    await Assert.That(Forbidden().IsMatch("message.GetType()")).IsTrue();
    // Written in two pieces so that no scan reads this file as reading the clock.
    await Assert.That(Forbidden().IsMatch(string.Join("Utc", "DateTimeOffset.", "Now"))).IsTrue();
    await Assert.That(Forbidden().IsMatch("File.ReadAllText(path)")).IsTrue();
    await Assert.That(Forbidden().IsMatch("return address.ToLowerInvariant();")).IsFalse();
    await Assert.That(UsingDirective().Match("using Microsoft.Extensions.Logging;").Groups["ns"].Value).IsEqualTo("Microsoft.Extensions.Logging");
  }
}
