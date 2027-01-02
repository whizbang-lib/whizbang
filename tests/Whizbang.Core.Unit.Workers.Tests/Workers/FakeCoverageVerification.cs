// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// A coverage verification a test scripts (#3496): what opening answers, the pages of new events, and the open list, which
/// keeps and loses pairs as the real one does. It records what was asked, in order.
/// </summary>
internal sealed class FakeCoverageVerification : IPerspectiveCoverageVerification {
  public List<string> Calls { get; } = [];
  public List<CoverageVerificationRequest> Opened { get; } = [];
  public Queue<CoverageVerificationState?> States { get; } = [];
  public Queue<CoverageIntake> Intakes { get; } = [];
  public SortedDictionary<Guid, string> Listed { get; } = [];
  public List<(CoverageFindings Findings, IReadOnlyList<Guid> Judged)> Settled { get; } = [];
  public List<(long Step, CoverageWalkPage Page)> Recorded { get; } = [];

  /// <summary>How many pages end the pass; further ones are answered as not recorded.</summary>
  public int PassPages { get; init; } = 1;
  public CoverageVerificationStatus? Status { get; set; }

  public Task<CoverageVerificationState?> OpenAsync(CoverageVerificationRequest request, CancellationToken cancellationToken = default) {
    Calls.Add("open");
    Opened.Add(request);
    return Task.FromResult(States.TryDequeue(out var state) ? state : new CoverageVerificationState(100, null));
  }

  public Task<CoverageIntake> TakeNewEventsAsync(TimeSpan settleWindow, int maxEvents, CancellationToken cancellationToken = default) {
    Calls.Add("take");
    return Task.FromResult(Intakes.TryDequeue(out var intake) ? intake : new CoverageIntake(0, 0, 100, false));
  }

  public Task<CoverageListing> ReadListedAsync(Guid fromStream, int maxStreams, CancellationToken cancellationToken = default) {
    Calls.Add("list");
    var rest = Listed.Where(l => l.Key.CompareTo(fromStream) >= 0).ToList();
    return Task.FromResult(new CoverageListing(
      [.. rest.Take(maxStreams).Select(l => new CoverageListedPair(l.Key, l.Value, 1))], rest.Count > maxStreams ? rest[maxStreams].Key : null));
  }

  public Task SettleAsync(
      CoverageFindings findings, IReadOnlyList<CoverageListedPair> judged, DateTimeOffset now, CancellationToken cancellationToken = default) {
    Calls.Add("settle");
    Settled.Add((findings, [.. judged.Select(j => j.StreamId)]));
    foreach (var pair in judged.Where(j => findings.Gaps.All(g => g.StreamId != j.StreamId) && findings.Waiting.All(w => w.StreamId != j.StreamId))) {
      Listed.Remove(pair.StreamId);
    }
    return Task.CompletedTask;
  }

  public Task<CoveragePassStep> RecordPassPageAsync(
      long readAtStep, CoverageWalkPage page, DateTimeOffset now, CancellationToken cancellationToken = default) {
    Calls.Add("record");
    Recorded.Add((readAtStep, page));
    var position = page.Next ?? new CoverageWalkPosition(Guid.Empty, null, string.Empty, []);
    return Task.FromResult(new CoveragePassStep(
      Recorded.Count <= PassPages, Recorded.Count == PassPages, readAtStep + 1, position, Recorded.Sum(r => r.Page.Gaps.Count)));
  }

  public Task<CoverageVerificationStatus?> ReadStatusAsync(CancellationToken cancellationToken = default) {
    Calls.Add("status");
    return Task.FromResult(Status);
  }
}
