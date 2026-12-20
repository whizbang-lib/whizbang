// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres;

/// <summary>
/// #3217: the position walk's requests sent and not yet applied, counted on the maintainer. A request is outstanding from
/// when it is sent until the integrity drain applies its answer (<c>OriginPositionsAnswerReceptor</c>, by the answer's
/// request id), or until it is older than <see cref="Whizbang.Core.Messaging.OriginPositionFillOptions.OutstandingWalkAskExpiry"/>,
/// for an answer that never comes. The walk's tick asks only while fewer than
/// <see cref="Whizbang.Core.Messaging.OriginPositionFillOptions.MaxOutstandingWalkAsks"/> are outstanding, so answers never
/// pile up faster than the gated drain fills them.
/// </summary>
/// <remarks>
/// In memory, one per process (the driver registers it as a singleton): the ticks, the passes and the drain all run on
/// the maintainer. A restart, or a move of the maintainer duty, starts from none, so at most one bound's worth more may be
/// sent once; it holds no more than the requests sent within the expiry.
/// </remarks>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OriginPositionFillSqlTests.EveryTick.cs</tests>
internal sealed class OriginPositionAskWindow {
  private readonly Dictionary<Guid, DateTimeOffset> _sent = [];
  private readonly Lock _lock = new();

  /// <summary>Records a walk request as sent at <paramref name="at"/>.</summary>
  public void Sent(Guid requestId, DateTimeOffset at) {
    lock (_lock) {
      _sent[requestId] = at;
    }
  }

  /// <summary>The drain applied the answer to <paramref name="requestId"/>; an answer without one, or to another kind of
  /// request, changes nothing.</summary>
  public void Answered(Guid? requestId) {
    if (requestId is not { } id) {
      return;
    }
    lock (_lock) {
      _sent.Remove(id);
    }
  }

  /// <summary>The walk requests outstanding at <paramref name="now"/>; one sent <paramref name="expireAfter"/> or longer
  /// ago is forgotten.</summary>
  public int Outstanding(DateTimeOffset now, TimeSpan expireAfter) {
    lock (_lock) {
      foreach (var expired in _sent.Where(s => now - s.Value >= expireAfter).Select(s => s.Key).ToList()) {
        _sent.Remove(expired);
      }
      return _sent.Count;
    }
  }
}
