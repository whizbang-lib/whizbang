// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Dispatch;

namespace Whizbang.Sagas.Tests;

/// <summary>
/// An in-memory claim store that keeps the rules of <c>wh_unique_emission_claims</c>: the first caller of
/// a key wins until it is released, every claim records when it was taken (on <see cref="Clock"/>), its
/// expiry is 30 minutes later, and the prunes delete by those two times and by literal key prefix.
/// </summary>
internal sealed class ClaimTable(TimeProvider clock) : IClaimedEmissionStore {

  /// <summary>How long after it is taken a claim expires, as the Postgres driver records it.</summary>
  public static readonly TimeSpan Expiry = TimeSpan.FromMinutes(30);

  private readonly Lock _lock = new();
  private readonly Dictionary<string, Row> _rows = new(StringComparer.Ordinal);

  /// <summary>The clock claims are taken on.</summary>
  public TimeProvider Clock { get; } = clock;

  /// <summary>One held claim.</summary>
  public sealed record Row(string Key, Guid ClaimedBy, DateTimeOffset ClaimedAt, DateTimeOffset ExpiresAt);

  /// <summary>Every held claim.</summary>
  public IReadOnlyCollection<Row> Rows {
    get {
      lock (_lock) {
        return [.. _rows.Values];
      }
    }
  }

  /// <summary>Whether <paramref name="claimKey"/> is held.</summary>
  public bool IsHeld(string claimKey) {
    lock (_lock) {
      return _rows.ContainsKey(claimKey);
    }
  }

  public Task<bool> TryClaimAsync(string claimKey, Guid claimedByEventId, CancellationToken cancellationToken) {
    lock (_lock) {
      if (_rows.ContainsKey(claimKey)) {
        return Task.FromResult(false);
      }
      var now = Clock.GetUtcNow();
      _rows[claimKey] = new Row(claimKey, claimedByEventId, now, now + Expiry);
      return Task.FromResult(true);
    }
  }

  public Task<IReadOnlySet<string>?> FindClaimedAsync(IReadOnlyCollection<string> claimKeys, CancellationToken cancellationToken) {
    lock (_lock) {
      return Task.FromResult<IReadOnlySet<string>?>(claimKeys.Where(_rows.ContainsKey).ToHashSet(StringComparer.Ordinal));
    }
  }

  public Task<Guid?> GetClaimedByAsync(string claimKey, CancellationToken cancellationToken) {
    lock (_lock) {
      return Task.FromResult(_rows.TryGetValue(claimKey, out var row) ? row.ClaimedBy : (Guid?)null);
    }
  }

  public Task<bool> ReleaseAsync(string claimKey, CancellationToken cancellationToken) {
    lock (_lock) {
      return Task.FromResult(_rows.Remove(claimKey));
    }
  }

  public Task<int> PruneAsync(string keyPrefix, DateTimeOffset claimedBefore, CancellationToken cancellationToken) {
    lock (_lock) {
      var doomed = _rows.Values.Where(r => r.Key.StartsWith(keyPrefix, StringComparison.Ordinal) && r.ClaimedAt < claimedBefore).ToList();
      doomed.ForEach(r => _rows.Remove(r.Key));
      return Task.FromResult(doomed.Count);
    }
  }

  public Task<int> PruneExpiredAsync(
      DateTimeOffset expiredBefore, IReadOnlyCollection<string> retainedKeyPrefixes, int maxClaims, CancellationToken cancellationToken) {
    lock (_lock) {
      var doomed = _rows.Values
        .Where(r => r.ExpiresAt < expiredBefore && !retainedKeyPrefixes.Any(p => r.Key.StartsWith(p, StringComparison.Ordinal)))
        .OrderBy(r => r.ExpiresAt)
        .Take(maxClaims)
        .ToList();
      doomed.ForEach(r => _rows.Remove(r.Key));
      return Task.FromResult(doomed.Count);
    }
  }
}

/// <summary>A clock a test moves by hand.</summary>
internal sealed class ManualClock(DateTimeOffset start) : TimeProvider {
  private DateTimeOffset _now = start;

  public override DateTimeOffset GetUtcNow() => _now;

  /// <summary>Moves the clock forward by <paramref name="by"/>.</summary>
  public void Advance(TimeSpan by) => _now += by;
}
