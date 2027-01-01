// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.Observability;

/// <summary>
/// Every instrument a metrics class declares is used by some code path, or it is not declared (#3500). An
/// instrument nobody records still publishes a series: a dashboard built from the metrics reference shows a
/// permanent zero, which reads as "none happened" rather than "not measured". This reads the library's source
/// and fails on an instrument property that nothing outside its own declaration refers to, so a new
/// instrument cannot ship without a recording site.
/// </summary>
/// <remarks>
/// <para>
/// A source scan, like <c>DispatcherMessageIdSourceGuardTests</c>, because the question is about every
/// metrics class in every package and must be answered without reflection in product code. A listener
/// cannot answer it: a passive counter reports a zero series whether or not anything ever added to it.
/// </para>
/// <para>
/// When two metrics classes declare a property of the same name, a use counts for a class only when the file it
/// is in names that class, so <c>ReceptorDuration.Record</c> on one metrics class does not count for the
/// property of the same name on another. Pre-registering a series (<c>Touch</c>) is not a use. The scan matches
/// by name, so an instrument that shares its name with an unrelated member elsewhere reads as used; the test of
/// each instrument, which records through the real code path, is what covers those.
/// </para>
/// </remarks>
/// <docs>operations/observability/metrics#every-instrument-is-recorded</docs>
[Category("Observability")]
public partial class MetricsRecordingSiteGuardTests {
  private const string TRANSPORT_TRACKED = "tracked by #3465: the transport instruments";
  private const string NOT_YET_RECORDED = "tracked by #3500: declared and documented, not yet recorded";
  private const string PUBLISH_WORKER_REMOVED = "tracked by #3429: removed with the channel-based outbox publish worker";

  /// <summary>
  /// The instruments known to have no recording site, each with the issue that tracks it. The list only
  /// shrinks: an entry whose instrument gains a use fails the second test until the entry is removed.
  /// </summary>
  private static readonly Dictionary<string, string> _knownUnrecorded = new(StringComparer.Ordinal) {
    ["WorkCoordinatorMetrics.PublisherLeaseRenewals"] = PUBLISH_WORKER_REMOVED,
    ["WorkCoordinatorMetrics.PublisherBufferedMessages"] = PUBLISH_WORKER_REMOVED,
    ["DispatcherMetrics.CascadeEventCount"] = NOT_YET_RECORDED,
    ["DispatcherMetrics.CascadeExtractionDuration"] = NOT_YET_RECORDED,
    ["DispatcherMetrics.DuplicatesDetected"] = NOT_YET_RECORDED,
    ["DispatcherMetrics.MessagesSerialized"] = NOT_YET_RECORDED,
    ["DispatcherMetrics.PerspectiveSyncDuration"] = NOT_YET_RECORDED,
    ["DispatcherMetrics.PerspectiveSyncTimeouts"] = NOT_YET_RECORDED,
    ["DispatcherMetrics.PerspectiveWaitDuration"] = NOT_YET_RECORDED,
    ["DispatcherMetrics.ReceptorDuration"] = NOT_YET_RECORDED,
    ["DispatcherMetrics.SerializationDuration"] = NOT_YET_RECORDED,
    ["DispatcherMetrics.TagProcessingDuration"] = NOT_YET_RECORDED,
    ["LifecycleMetrics.TagHookDuration"] = NOT_YET_RECORDED,
    ["LifecycleMetrics.TagHookErrors"] = NOT_YET_RECORDED,
    ["LifecycleMetrics.TagHookInvocations"] = NOT_YET_RECORDED,
    ["LifecycleMetrics.TagProcessingDuration"] = NOT_YET_RECORDED,
    ["SagaMetrics.HooksCompleted"] = NOT_YET_RECORDED,
    ["SagaMetrics.HooksFailed"] = NOT_YET_RECORDED,
    ["SagaMetrics.ItemsCompletedPerSaga"] = NOT_YET_RECORDED,
    ["SagaMetrics.ItemsFailedPerSaga"] = NOT_YET_RECORDED,
    ["SagaMetrics.ItemsReset"] = NOT_YET_RECORDED,
    ["SagaMetrics.SagaDurationSeconds"] = NOT_YET_RECORDED,
    ["SagaMetrics.SagasCompleted"] = NOT_YET_RECORDED,
    ["SagaMetrics.SagasFailed"] = NOT_YET_RECORDED,
    ["SagaMetrics.SagasInitiated"] = NOT_YET_RECORDED,
    ["TransportMetrics.EventStoreAppendDuration"] = TRANSPORT_TRACKED,
    ["TransportMetrics.EventStoreQueryDuration"] = TRANSPORT_TRACKED,
    ["TransportMetrics.EventsQueried"] = TRANSPORT_TRACKED,
    ["TransportMetrics.EventsStored"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxBatchFlushes"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxBatchWaitDuration"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxCompletionDuration"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxConcurrencyWaitDuration"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxConcurrentMessages"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxDedupDuration"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxMessagesDeduplicated"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxProcessingDuration"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxReceiveDuration"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxSecurityContextDuration"] = TRANSPORT_TRACKED,
    ["TransportMetrics.InboxSubscriptionRetries"] = TRANSPORT_TRACKED,
    ["TransportMetrics.OutboxMessagesFailed"] = TRANSPORT_TRACKED,
    ["TransportMetrics.OutboxMessagesPublished"] = TRANSPORT_TRACKED,
    ["TransportMetrics.OutboxPublishDuration"] = TRANSPORT_TRACKED,
    ["TransportMetrics.OutboxPublishRetries"] = TRANSPORT_TRACKED,
    ["TransportMetrics.OutboxReadinessWaitDuration"] = TRANSPORT_TRACKED,
  };

  [GeneratedRegex(@"\bclass\s+(\w+Metrics)\b")]
  private static partial Regex _metricsClass();

  [GeneratedRegex(@"^\s*public\s+(?:Histogram|PassiveCounter|Counter|UpDownCounter)<[^>]+>\s+(\w+)\s*\{\s*get;")]
  private static partial Regex _instrumentProperty();

  private sealed record Instrument(string Class, string Property);

  [Test]
  public async Task EveryDeclaredInstrument_IsUsedSomewhere_OrIsAKnownGapAsync() {
    var (instruments, unused) = await _scanAsync();

    await Assert.That(instruments.Select(static i => $"{i.Class}.{i.Property}")).Contains("DispatcherMetrics.SendDuration")
      .Because("the scan must find an instrument known to exist, or it is not reading the metrics classes");
    await Assert.That(unused).DoesNotContain("DispatcherMetrics.SendDuration")
      .Because("the scan must find the use of an instrument known to be recorded, or it is not reading the call sites");
    var strays = unused.Where(name => !_knownUnrecorded.ContainsKey(name)).ToList();
    await Assert.That(strays).IsEmpty()
      .Because("an instrument is recorded by the code path its description names, or it is neither declared nor documented (#3500)");
  }

  [Test]
  public async Task EveryKnownGap_IsStillAGapAsync() {
    var (instruments, unused) = await _scanAsync();
    var declared = instruments.Select(static i => $"{i.Class}.{i.Property}").ToHashSet(StringComparer.Ordinal);

    var stale = _knownUnrecorded.Keys.Where(name => !declared.Contains(name) || !unused.Contains(name)).ToList();
    await Assert.That(stale).IsEmpty()
      .Because("an instrument that gained a recording site, or was removed, leaves the list of known gaps");
  }

  private static async Task<(List<Instrument> Instruments, HashSet<string> Unused)> _scanAsync() {
    var src = Path.Combine(_findRepoRoot(), "src");
    var files = new Dictionary<string, string[]>(StringComparer.Ordinal);
    foreach (var file in Directory.EnumerateFiles(src, "*.cs", SearchOption.AllDirectories)) {
      var relative = Path.GetRelativePath(src, file).Replace('\\', '/');
      if (relative.Contains("/bin/", StringComparison.Ordinal) || relative.Contains("/obj/", StringComparison.Ordinal)) {
        continue;
      }
      files[relative] = await File.ReadAllLinesAsync(file);
    }

    var instruments = new List<Instrument>();
    foreach (var lines in files.Where(static f => f.Key.EndsWith("Metrics.cs", StringComparison.Ordinal)).Select(static f => f.Value)) {
      string? owner = null;
      foreach (var line in lines) {
        if (_metricsClass().Match(line) is { Success: true } declaration) {
          owner = declaration.Groups[1].Value;
        }
        if (owner is not null && _instrumentProperty().Match(line) is { Success: true } property) {
          instruments.Add(new Instrument(owner, property.Groups[1].Value));
        }
      }
    }

    var shared = instruments.GroupBy(static i => i.Property, StringComparer.Ordinal)
      .Where(static g => g.Count() > 1).Select(static g => g.Key).ToHashSet(StringComparer.Ordinal);
    var unused = new HashSet<string>(StringComparer.Ordinal);
    foreach (var instrument in instruments) {
      if (!files.Any(f => _uses(f.Value, instrument, shared.Contains(instrument.Property)))) {
        unused.Add($"{instrument.Class}.{instrument.Property}");
      }
    }
    return (instruments, unused);
  }

  /// <summary>
  /// Whether a file refers to the instrument on a line that is not a comment, its declaration, its assignment in
  /// the constructor, or a <c>Touch</c> that only pre-registers a series. When more than one metrics class
  /// declares a property of this name, only a file that names the instrument's class counts.
  /// </summary>
  private static bool _uses(string[] lines, Instrument instrument, bool nameIsShared) {
    if (nameIsShared && !lines.Any(line => _wordAt(line, instrument.Class) >= 0)) {
      return false;
    }
    foreach (var line in lines) {
      var at = _wordAt(line, instrument.Property);
      if (at < 0 || line.AsSpan().TrimStart().StartsWith("//", StringComparison.Ordinal)) {
        continue;
      }
      var after = line.AsSpan(at + instrument.Property.Length).TrimStart();
      var assigns = line.AsSpan(0, at).IsWhiteSpace() && after.StartsWith("=", StringComparison.Ordinal);
      var touches = after.StartsWith(".Touch(", StringComparison.Ordinal);
      if (!assigns && !touches && !_instrumentProperty().IsMatch(line)) {
        return true;
      }
    }
    return false;
  }

  /// <summary>Where <paramref name="word"/> first stands as a whole identifier in <paramref name="line"/>, or -1.</summary>
  private static int _wordAt(string line, string word) {
    for (var i = line.IndexOf(word, StringComparison.Ordinal); i >= 0; i = line.IndexOf(word, i + 1, StringComparison.Ordinal)) {
      var end = i + word.Length;
      var startsClean = i == 0 || !_isIdentifierChar(line[i - 1]);
      var endsClean = end == line.Length || !_isIdentifierChar(line[end]);
      if (startsClean && endsClean) {
        return i;
      }
    }
    return -1;
  }

  private static bool _isIdentifierChar(char c) => char.IsLetterOrDigit(c) || c == '_';

  private static string _findRepoRoot() {
    var dir = AppContext.BaseDirectory;
    while (dir is not null) {
      if (Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core"))) {
        return dir;
      }
      dir = Path.GetDirectoryName(dir);
    }
    throw new InvalidOperationException("Could not locate whizbang repo root from AppContext.BaseDirectory");
  }
}
