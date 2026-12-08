// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.Startup;

/// <summary>
/// #2917 gravity: every framework connection string is read from configuration by the one resolver
/// (<c>WhizbangConnectionStrings.Resolve</c>), so every role resolves in the same order and a session role on a
/// transaction pooler is reported. A <c>GetConnectionString(</c> call on configuration anywhere else under <c>src</c>
/// fails this test, so the next connection cannot quietly grow its own order.
/// </summary>
/// <remarks>
/// <c>Database.GetConnectionString()</c> on a DbContext is the resolver's last step, not configuration, and is not
/// matched. The allowlist names the files that read a <c>ConnectionStrings</c> entry for something other than a
/// Postgres connection, each with the reason, and it only shrinks: an entry that no longer matches fails.
/// </remarks>
/// <docs>operations/configuration/configuration-reference#connection-roles</docs>
[Category("Startup")]
public partial class ConnectionStringResolutionGuardTests {
  private static readonly Dictionary<string, string> _allowlist = new(StringComparer.Ordinal) {
    ["src/Whizbang.Core/Configuration/WhizbangConnectionStrings.cs"] = "the resolver itself",
    ["src/Whizbang.Core/Transports/TransportNamespaceConnectionStrings.cs"] = "a message transport's namespace, not a database",
    ["src/Whizbang.Storage.AzureBlob/AzureBlobStorageConfiguration.cs"] = "a blob storage account, not a database",
  };

  [Test]
  public async Task ConfigurationConnectionStrings_AreReadOnlyByTheResolverAsync() {
    var offenders = _sources()
      .Where(source => _configurationRead().IsMatch(source.Value) && !_allowlist.ContainsKey(source.Key))
      .Select(source => source.Key)
      .ToList();

    await Assert.That(offenders).IsEmpty()
      .Because($"resolve a connection string through WhizbangConnectionStrings.Resolve with its role: {string.Join(", ", offenders)}");
  }

  [Test]
  public async Task EveryAllowlistEntry_StillMatchesAsync() {
    var sources = _sources();
    var stale = _allowlist.Keys.Where(path => !sources.TryGetValue(path, out var text) || !_configurationRead().IsMatch(text)).ToList();

    await Assert.That(stale).IsEmpty().Because($"remove allowlist entries that no longer read configuration: {string.Join(", ", stale)}");
  }

  // A call on anything but a DbContext's Database facade (the fallback).
  [GeneratedRegex(@"(?<!Database)(?<!Database\?)\.GetConnectionString\(|\[""ConnectionStrings:")]
  private static partial Regex _configurationRead();

  [GeneratedRegex(@"^\s*(?://|\*|/\*).*$|(?<=;|\{|\)|,)\s*//.*$", RegexOptions.Multiline)]
  private static partial Regex _csComment();

  private static Dictionary<string, string> _sources() {
    var root = _findRepoRoot();
    return Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
      .Where(f => !f.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
               && !f.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
               && !f.Contains($"{Path.DirectorySeparatorChar}.whizbang{Path.DirectorySeparatorChar}", StringComparison.Ordinal))
      .ToDictionary(
        f => Path.GetRelativePath(root, f).Replace('\\', '/'),
        f => _csComment().Replace(File.ReadAllText(f), string.Empty),
        StringComparer.Ordinal);
  }

  private static string _findRepoRoot() {
    var dir = AppContext.BaseDirectory;
    while (dir is not null && !Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core"))) {
      dir = Path.GetDirectoryName(dir);
    }

    return dir ?? throw new InvalidOperationException("repository root not found");
  }
}
