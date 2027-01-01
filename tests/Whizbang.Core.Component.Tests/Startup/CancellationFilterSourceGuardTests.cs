// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.Startup;

/// <summary>
/// #3445: a hosted worker that takes any cancellation for its own stop ends for the life of the process the first time a
/// command, or a wait inside a call, is given up on, and says nothing. The way out of a loop is therefore
/// <c>catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)</c>, and every other cancellation is
/// a failure of that one pass. This scan fails the build for a worker written without the filter.
/// </summary>
/// <remarks>
/// A catch around nothing but a wait on a clock, a signal or a gate needs no filter: only its own token cancels it. The
/// remaining places are listed with the reason a cancellation that reaches them is always the stop's.
/// </remarks>
/// <docs>contributors/loop-waits</docs>
public partial class CancellationFilterSourceGuardTests {
  /// <summary>Files with an unfiltered catch around more than a wait: how many, and why each is the stop's.</summary>
  private static readonly Dictionary<string, (int Count, string Reason)> _deliberate = new(StringComparer.Ordinal) {
    ["src/Whizbang.Core/OperatingMode/OperatingStateResolutionService.cs"] = (1, "the wait between two attempts"),
    ["src/Whizbang.Core/Workers/MaintenanceWorker.cs"] = (1, "the wait for the next tick, whose requested ticks catch every cancellation but the stop"),
    ["src/Whizbang.Core/Observability/BacklogAgeWorker.cs"] = (1, "each peek catches every cancellation but the worker's stop"),
    ["src/Whizbang.Core/Observability/SequenceHoldWorker.cs"] = (1, "the sample catches every cancellation but the worker's stop"),
    ["src/Whizbang.Core/Workers/ClaimWorker.cs"] = (1, "ends one nap, not the loop: the nap's own token is canceled to wake it"),
    ["src/Whizbang.Core/Workers/HeartbeatWorker.cs"] = (2, "the beat catches every cancellation but the stop; the other is the goodbye sent while stopping"),
    ["src/Whizbang.Core/Workers/InboxDispatchWorker.cs"] = (3, "the channel read takes only the stop, and a dispatch reports any other cancellation as that row's failure"),
    ["src/Whizbang.Core/Workers/InboxDrainWorker.cs"] = (1, "each batch catches every cancellation but the worker's stop"),
    ["src/Whizbang.Core/Workers/OutboxDrainWorker.cs"] = (1, "each batch catches every cancellation but the worker's stop"),
    ["src/Whizbang.Core/Workers/OutboxPublishWorker.cs"] = (1, "each publish catches every cancellation but the worker's stop"),
    ["src/Whizbang.Core/Workers/PerspectiveWorker.cs"] = (2, "the recovery's backoff, which only the stop cancels; and a lock's keepalive, whose renewal catches every cancellation but its end"),
    ["src/Whizbang.Core/Workers/SubscriptionBackfillWorker.cs"] = (1, "each tick catches every cancellation but the worker's stop"),
    ["src/Whizbang.Data.Postgres/WhizbangDatabaseInitializerService.cs"] = (1, "the wait between two attempts"),
  };

  [Test]
  public async Task NoHostedWorker_TakesEveryCancellationForItsStopAsync() {
    var found = _hostedServices().ToDictionary(f => f.Path, f => UnfilteredCatches(f.Code), StringComparer.Ordinal);

    await Assert.That(found.ContainsKey("src/Whizbang.Core/Workers/RepairDrainWorker.cs")).IsTrue()
      .Because("the scan must recognize a worker as a hosted service, or it is not reading the source tree");
    var unexpected = found
      .Where(f => f.Value != (_deliberate.TryGetValue(f.Key, out var listed) ? listed.Count : 0))
      .Select(f => $"{f.Key} ({f.Value})")
      .ToList();
    await Assert.That(unexpected).IsEmpty()
      .Because("filter the catch with `when (stoppingToken.IsCancellationRequested)` and let any other cancellation fail the one pass it ended; "
        + "list a file only when no other cancellation can reach its catch: " + string.Join(", ", unexpected));
  }

  /// <summary>The scan itself: what it reports and what it leaves alone.</summary>
  [Test]
  [Arguments("try { await TickAsync(ct); } catch (OperationCanceledException) { break; }", 1)]
  [Arguments("try { await TickAsync(ct); } catch (OperationCanceledException) { }", 1)]
  [Arguments("try { while (true) { await TickAsync(ct); } } catch (OperationCanceledException ex) { return; }", 1)]
  [Arguments("try { await TickAsync(ct); } catch (OperationCanceledException) { throw; }", 0)]
  [Arguments("try { await TickAsync(ct); } catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }", 0)]
  [Arguments("try { await Task.Delay(wait, ct); } catch (OperationCanceledException) { return; }", 0)] // review-checks:allow the text of a sample the scan reads; nothing waits
  [Arguments("try { done(); } catch (OperationCanceledException) { return; }", 0)]
  public async Task TheScan_ReportsAnUnfilteredCatchAroundMoreThanAWaitAsync(string code, int expected) =>
    await Assert.That(UnfilteredCatches(code)).IsEqualTo(expected);

  internal static int UnfilteredCatches(string code) {
    var count = 0;
    foreach (Match match in _unfilteredCatch().Matches(code)) {
      var block = code[_openingBrace(code, match.Index)..match.Index];
      if (_await().Matches(block).Any(a => !_wait().IsMatch(a.Value))) {
        count++;
      }
    }
    return count;
  }

  /// <summary>The brace that the closing one at <paramref name="closing"/> ends.</summary>
  private static int _openingBrace(string code, int closing) {
    var depth = 0;
    for (var i = closing; i > 0; i--) {
      if (code[i] == '}') {
        depth++;
      } else if (code[i] == '{' && --depth == 0) {
        return i;
      }
    }
    return 0;
  }

  /// <summary>A catch of every cancellation that leaves, or falls out of, what it guards; one that rethrows is not one.</summary>
  [GeneratedRegex(@"\} catch \(OperationCanceledException(?: \w+)?\) \{\s*(?:break\b|return\b|\})")]
  private static partial Regex _unfilteredCatch();

  [GeneratedRegex("await [^;]*")]
  private static partial Regex _await();

  [GeneratedRegex(@"Task\.Delay\(|WaitAsync\(|WaitForNextTick|WaitForReadyAsync\(|WaitForCommandsAsync\(")]
  private static partial Regex _wait();

  [GeneratedRegex(@"\b(?:class|record)\s+\w+[^{;]*?:[^{;]*?\b(?:BackgroundService|IHostedService|IHostedLifecycleService)\b", RegexOptions.Singleline)]
  private static partial Regex _hostedServiceDeclaration();

  [GeneratedRegex("//[^\n]*")]
  private static partial Regex _comment();

  private static List<(string Path, string Code)> _hostedServices() {
    var root = new DirectoryInfo(AppContext.BaseDirectory);
    while (root is not null && !File.Exists(Path.Combine(root.FullName, "Whizbang.slnx"))) {
      root = root.Parent;
    }
    var source = Path.Combine(root!.FullName, "src");
    return [.. Directory.EnumerateFiles(source, "*.cs", SearchOption.AllDirectories)
      .Where(path => !path.Split(Path.DirectorySeparatorChar).Any(part => part is "obj" or "bin"))
      .Select(path => (Path.GetRelativePath(root.FullName, path).Replace('\\', '/'), _comment().Replace(File.ReadAllText(path), "")))
      .Where(file => _hostedServiceDeclaration().IsMatch(file.Item2))];
  }
}
