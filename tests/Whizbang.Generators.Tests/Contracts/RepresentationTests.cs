// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Generators.Analyzers;

namespace Whizbang.Generators.Tests.Contracts;

/// <summary>#3373: the message a local type says it stands for, as the build reads it from <c>[RepresentsMessage]</c>.</summary>
/// <docs>fundamentals/events/reading-a-message-as-your-own-type</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/Representation.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class RepresentationTests {
  /// <summary>A message name of null is read as a name with nothing in it, so the type is refused like one with a blank name.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task AMessageNameOfNull_IsABlankNameAsync() {
    var found = (await AnalyzerTestHelper.GetDiagnosticsAsync<RepresentsMessageAnalyzer>("""
        using Whizbang.Core;
        using Whizbang.Core.Attributes;
        namespace TestApp;
        [RepresentsMessage(null)] public record Cart : IEvent;
        """)).Where(static d => d.Id.StartsWith("WHIZ", StringComparison.Ordinal)).ToArray();

    await Assert.That(found.Select(static d => d.Id).ToArray()).IsEquivalentTo(["WHIZ230"]);
    await Assert.That(found[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains("the name is blank.");
  }
}
