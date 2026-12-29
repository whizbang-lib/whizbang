// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Tests.SourceGuards;

namespace Whizbang.Core.Tests.Security;

/// <summary>
/// Source-level guard for the scope a message carries on its hop (#1854). Every dispatch path builds it through
/// one helper (<c>HopScope</c>), and the cross-path parity table (<c>HopScopeDispatchParityTests</c>) covers the
/// paths. A site that builds a hop scope its own way is how scope extensions and claims were dropped at the
/// first hop, so this reads the source tree and fails on a new one:
/// <list type="bullet">
/// <item><description>only <c>HopScope</c> serializes a scope for a hop, with its extensions and propagated claims;</description></item>
/// <item><description>no site rebuilds a hop scope from a tenant and user id alone: a stored row is read back with its
/// whole scope (#1855), so the allow-list of such sites is empty.</description></item>
/// </list>
/// Each scan is checked against a fact it must find, so a scan that looks in the wrong place fails instead of
/// passing on nothing.
/// </summary>
/// <docs>fundamentals/security/message-security#hop-scope</docs>
[Category("Core")]
[Category("Security")]
public partial class HopScopeSourceGuardTests {
  private const string HELPER = "src/Whizbang.Core/Security/HopScope.cs";

  /// <summary>
  /// Sites allowed to rebuild a hop scope from a tenant and user id, and why that is all they have. None: the two
  /// stored-row read-backs that once did (the Dapper envelope adapter and reconciliation) restore the whole stored
  /// scope since #1855.
  /// </summary>
  private static readonly Dictionary<string, string> _idOnlyReadBacks = new(StringComparer.Ordinal);

  private const string ID_ONLY_FACTORY = "src/Whizbang.Core/Security/ScopeDelta.cs";

  [GeneratedRegex(@"ScopeDelta\.ForHop\(")]
  private static partial Regex _hopSerialization();

  [GeneratedRegex(@"ScopeDelta\.FromSecurityContext\(")]
  private static partial Regex _idOnlyHopScope();

  [GeneratedRegex(@"\bFromSecurityContext\(")]
  private static partial Regex _idOnlyFactoryName();

  /// <summary>Only the helper serializes a hop scope; a second builder is how the extensions were dropped.</summary>
  [Test]
  public async Task HopScope_IsSerializedOnlyByTheHelperAsync() {
    var sites = _filesMatching(_hopSerialization());

    await Assert.That(sites).Contains(HELPER).Because("the scan must find the helper itself, or it is not reading the source tree");
    await Assert.That(sites).IsEquivalentTo([HELPER])
      .Because("build a hop scope with HopScope.FromAmbient, FromMessageContext or FromEnvelope");
  }

  /// <summary>A hop scope of the tenant and user alone drops the extensions; only stored-row read-backs may build one.</summary>
  [Test]
  public async Task IdOnlyHopScopes_AreOnlyTheListedReadBacksAsync() {
    var factory = _filesMatching(_idOnlyFactoryName());
    var sites = _filesMatching(_idOnlyHopScope());

    await Assert.That(factory).Contains(ID_ONLY_FACTORY)
      .Because("the scan must find the id-only factory's own declaration, or it is not reading the source tree");
    await Assert.That(sites).IsEquivalentTo(_idOnlyReadBacks.Keys)
      .Because("a hop scope built from a tenant and user id drops the scope's extensions and claims; dispatch it "
             + "through HopScope, or list a read-back here with why the ids are all it has");
  }

  private static List<string> _filesMatching(Regex pattern) =>
    [.. SourceTree.Repository.Read("src", "*.cs", path => !path.Contains("/.whizbang/", StringComparison.Ordinal))
      .Where(f => f.Lines().Any(l => !l.TrimStart().StartsWith("//", StringComparison.Ordinal) && pattern.IsMatch(l)))
      .Select(f => f.Path)];
}
