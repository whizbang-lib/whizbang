// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Tests.SourceGuards;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2362: every integrity message the framework builds carries its sender's rules. A receiver halts the pair on a
/// message without them, so a send site that forgot the fingerprint would halt every pair it talks to. This guard reads
/// every source file and fails on a construction of the four carriers whose initializer does not set it. It reads the
/// source tree, so it lives with the other source guards in the component project, not with the unit tests (#1264).
/// </summary>
[Category("Messaging")]
public partial class RuleFingerprintStampGuardTests {
  [GeneratedRegex(@"new (RequestIntegrityManifest|IntegrityManifest|IntegrityCheckpoint|RequestRedeliveryCommand)\s*\{")]
  private static partial Regex Construction();

  [Test]
  public async Task EveryIntegrityMessageTheFrameworkBuilds_CarriesItsRulesAsync() {
    var offenders = new List<string>();
    var constructions = 0;
    foreach (var file in SourceTree.Repository.Read("src", "*.cs")) {
      foreach (Match match in Construction().Matches(file.Text)) {
        constructions++;
        if (!_initializer(file.Text, match.Index + match.Length).Contains("RuleFingerprint =", StringComparison.Ordinal)) {
          offenders.Add($"{file.Path}: new {match.Groups[1].Value}");
        }
      }
    }

    await Assert.That(constructions).IsGreaterThanOrEqualTo(13).Because("positive control: the scan found the send sites");
    await Assert.That(offenders).IsEmpty()
      .Because("these integrity messages carry no rule fingerprint, so every receiver would halt the pair: "
        + string.Join("; ", offenders));
  }

  /// <summary>The initializer's text from just after its opening brace to its matching closing brace.</summary>
  private static string _initializer(string text, int start) {
    var depth = 1;
    for (var i = start; i < text.Length; i++) {
      depth += text[i] switch { '{' => 1, '}' => -1, _ => 0 };
      if (depth == 0) {
        return text[start..i];
      }
    }
    return text[start..];
  }
}
