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

/// <summary>The names a member says it had, as the build reads them from <c>[FormerName]</c>.</summary>
/// <docs>fundamentals/events/message-contract-versions</docs>
/// <code-under-test>src/Whizbang.Generators/Contracts/MemberVersions.cs</code-under-test>
[Category("SourceGenerators")]
[Category("MessageContracts")]
public class MemberVersionsTests {
  /// <summary>A former name of null is read as a name with nothing in it, so it is refused like any other blank one.</summary>
  [Test]
  [RequiresAssemblyFiles]
  public async Task AFormerNameOfNull_IsABlankNameAsync() {
    var found = (await AnalyzerTestHelper.GetDiagnosticsAsync<MessageContractAnalyzer>("""
        using Whizbang.Core;
        using Whizbang.Core.Attributes;
        namespace TestApp;
        public record Cart : IEvent;
        public record Line { [FormerName(null)] public int Units { get; init; } }
        """)).Where(static d => d.Id == "WHIZ235").ToArray();

    await Assert.That(found.Length).IsEqualTo(1);
    await Assert.That(found[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(found[0].GetMessage(CultureInfo.InvariantCulture)).Contains("the name is blank.");
  }
}
