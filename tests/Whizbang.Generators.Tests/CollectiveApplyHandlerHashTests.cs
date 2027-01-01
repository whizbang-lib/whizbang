// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The handler code fingerprint the generator stamps on each collective apply entry (#3028 addendum A.5): trivia changes
/// nothing, any change to the code changes it, and every entry carries it.
/// </summary>
/// <tests>Whizbang.Generators/CollectiveApplyDiscoveryGenerator.cs</tests>
[Category("Generators")]
[Category("CollectiveEvents")]
public class CollectiveApplyHandlerHashTests {
  private static string _hashOf(string method) =>
    CollectiveApplyDiscoveryGenerator.HandlerHashOf(
      CSharpSyntaxTree.ParseText("class C { " + method + " }").GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single());

  [Test]
  public async Task TheHash_IgnoresWhitespaceAndComments_AndFollowsTheCodeAsync() {
    var original = _hashOf("[CollectiveApplyFor] public object Apply(E e) => Spec(e.Value);");
    var reformatted = _hashOf("""
      [CollectiveApplyFor]
      // A comment that changes nothing.
      public   object Apply( E e ) =>
        Spec(e.Value); /* nor this */
      """);
    var changed = _hashOf("[CollectiveApplyFor] public object Apply(E e) => Spec(e.Other);");
    var attributeChanged = _hashOf("[CollectiveApplyFor(BatchSize = 5)] public object Apply(E e) => Spec(e.Value);");

    await Assert.That(original).Matches("^[0-9a-f]{64}$");
    await Assert.That(reformatted).IsEqualTo(original);
    await Assert.That(changed).IsNotEqualTo(original);
    await Assert.That(attributeChanged).IsNotEqualTo(original);
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task EveryEntry_CarriesItsHandlersHash_WithOrWithoutTreatmentsAsync() {
    const string source = """
            using Whizbang.Core.Messaging;
            using Whizbang.Core.Perspectives;

            namespace TestApp;

            public sealed class JobModel { public string Status { get; set; } = ""; }

            public sealed record ArchiveJobsCollectiveEvent(
              CollectiveScope Scope,
              System.Collections.Generic.IReadOnlyList<System.Guid> MatchedStreamIds) : ICollectiveEvent;

            public sealed class JobPerspective {
              [CollectiveApplyFor]
              public ICollectiveSpec<JobModel> Apply(ArchiveJobsCollectiveEvent e) => null!;

              [CollectiveApplyFor(ArchivedRows = AbsentRowTreatment.Skip)]
              public ICollectiveSpec<JobModel> Skip(ArchiveJobsCollectiveEvent e) => null!;
            }

            """;

    var result = GeneratorTestHelper.RunGenerator<CollectiveApplyDiscoveryGenerator>(source);
    var code = GeneratorTestHelper.GetGeneratedSource(result, "CollectiveApplyRegistry.g.cs");

    var hashes = code!.Split("HandlerHash = \"").Skip(1).Select(static part => part[..part.IndexOf('"')]).ToList();
    await Assert.That(hashes.Count).IsEqualTo(2);
    await Assert.That(hashes.TrueForAll(static h => h.Length == 64 && h.All(Uri.IsHexDigit))).IsTrue();
    await Assert.That(code).Contains("ArchivedRowsOverride = (global::Whizbang.Core.Perspectives.AbsentRowTreatment)3");
  }
}
