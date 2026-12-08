// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.Startup;

/// <summary>
/// #2910 gravity: the signal lane is reserved. Only the LISTEN connection (with its self-test) and the signal sends take
/// <c>INotificationDataSource</c>; every coordination store takes the coordination lane and every wake probe the probe
/// lane, so nothing else can borrow, queue on or exhaust the connections a LISTEN reconnect needs. And the LISTEN
/// connection keeps its own reconnect policy: it never reads the instance's database-unavailable state.
/// </summary>
/// <remarks>The scan reads every C# source file under <c>src</c> with comments removed; the allowlist only shrinks.</remarks>
/// <docs>operations/configuration/configuration-reference#connection-lanes</docs>
[Category("Startup")]
public partial class SignalLaneGuardTests {
  private static readonly Dictionary<string, string> _signalLaneAllowlist = new(StringComparer.Ordinal) {
    ["src/Whizbang.Data.Postgres/Notifications/INotificationDataSource.cs"] = "declares the signal lane",
    ["src/Whizbang.Data.Postgres/Notifications/PgSharedNotifyConnection.cs"] = "the LISTEN connection and its self-test",
    ["src/Whizbang.Data.Postgres/Notifications/PostgresSignalTransport.cs"] = "the signal NOTIFY sends",
    ["src/Whizbang.Data.Postgres/Notifications/ConnectionLaneRegistration.cs"] = "builds the lanes",
    ["src/Whizbang.Data.Postgres/Notifications/PostgresNotificationsServiceCollectionExtensions.cs"] = "replaces the lanes "
      + "with a string given in code",
    ["src/Whizbang.Data.Postgres/Notifications/NotificationConnectionPlan.cs"] = "the signal sends' connection plan",
  };

  private const string LISTEN_CONNECTION = "src/Whizbang.Data.Postgres/Notifications/PgSharedNotifyConnection.cs";

  [Test]
  public async Task OnlyTheSignalComponents_TakeTheSignalLaneAsync() {
    var offenders = _sources()
      .Where(source => _signalLane().IsMatch(source.Value) && !_signalLaneAllowlist.ContainsKey(source.Key))
      .Select(source => source.Key)
      .ToList();

    await Assert.That(offenders).IsEmpty()
      .Because($"take ICoordinationDataSource or IProbeDataSource; the signal lane is reserved: {string.Join(", ", offenders)}");
  }

  [Test]
  public async Task EveryAllowlistEntry_StillTakesTheSignalLaneAsync() {
    var sources = _sources();
    var stale = _signalLaneAllowlist.Keys.Where(path => !sources.TryGetValue(path, out var text) || !_signalLane().IsMatch(text)).ToList();

    await Assert.That(stale).IsEmpty().Because($"remove entries that no longer take the signal lane: {string.Join(", ", stale)}");
  }

  [Test]
  public async Task TheListenConnection_NeverReadsTheDatabaseUnavailableStateAsync() {
    var source = _sources()[LISTEN_CONNECTION];

    await Assert.That(_availabilityState().IsMatch(source)).IsFalse()
      .Because("a LISTEN open or reconnect waits on nothing but its own jittered policy");
  }

  [GeneratedRegex(@"\bINotificationDataSource\b")]
  private static partial Regex _signalLane();

  // The shared state (the interface or its implementation); DatabaseAvailabilityOptions' static refusal floor is a pure
  // function of the failure and is allowed.
  [GeneratedRegex(@"\bIDatabaseAvailability\b|\bDatabaseAvailability\b(?!Options)")]
  private static partial Regex _availabilityState();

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
