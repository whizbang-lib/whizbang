// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// An operator's settlement of the identity-unresolved rows of an origin that will never name its children's ids, such as
/// a retired service (#3070 follow-up). Never automatic: only this command settles them. Each call names the origin and a
/// reason, records a loss for each row it releases (<c>operator-settled</c>, with the operator's note and the time), keeps
/// an audit record, and is bounded, with a cursor to resume.
/// </summary>
/// <docs>resilience/stream-integrity#settling-an-origin-that-never-names-ids</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs</tests>
public interface IIdentityUnresolvedSettlement {
  /// <summary>Settles up to <see cref="IdentityUnresolvedSettlementRequest.MaxRows"/> rows of the named origin.</summary>
  /// <param name="request">The origin, the reason, who asked, the bound and the cursor.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What was settled, what is left, and where to resume.</returns>
  /// <exception cref="ArgumentException">No origin, no reason, no one who asked, or a bound outside 1 to <see cref="IdentityUnresolvedSettlementRequest.MAX_ROWS"/>.</exception>
  Task<IdentityUnresolvedSettlementResult> SettleAsync(IdentityUnresolvedSettlementRequest request, CancellationToken cancellationToken = default);
}

/// <summary>A settlement call (#3070 follow-up).</summary>
/// <docs>resilience/stream-integrity#settling-an-origin-that-never-names-ids</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/IdentityUnresolvedSettlementTests.cs</tests>
public sealed record IdentityUnresolvedSettlementRequest {
  /// <summary>The rows one call settles unless told otherwise.</summary>
  public const int DEFAULT_MAX_ROWS = 1000;

  /// <summary>The most rows one call settles.</summary>
  public const int MAX_ROWS = 10_000;

  /// <summary>The origin whose identity-unresolved rows are settled: required.</summary>
  public Guid OriginServiceId { get; init; }

  /// <summary>Why: required, kept with each settled row and in the audit record.</summary>
  public string Reason { get; init; } = "";

  /// <summary>Who asked: required, kept with each settled row and in the audit record.</summary>
  public string RequestedBy { get; init; } = "";

  /// <summary>The most rows this call settles, 1 to <see cref="MAX_ROWS"/> (default <see cref="DEFAULT_MAX_ROWS"/>).</summary>
  public int MaxRows { get; init; } = DEFAULT_MAX_ROWS;

  /// <summary>Where to resume: the previous call's <see cref="IdentityUnresolvedSettlementResult.NextCursor"/>; null starts at the beginning.</summary>
  public IdentityUnresolvedSettlementCursor? Cursor { get; init; }
}

/// <summary>The last row a settlement call settled, after which the next call resumes.</summary>
/// <param name="StreamId">The row's stream.</param>
/// <param name="TenantScope">The row's tenant scope.</param>
/// <param name="EventType">The row's event type.</param>
/// <docs>resilience/stream-integrity#settling-an-origin-that-never-names-ids</docs>
public sealed record IdentityUnresolvedSettlementCursor(Guid StreamId, string TenantScope, string EventType);

/// <summary>What a settlement call did.</summary>
/// <docs>resilience/stream-integrity#settling-an-origin-that-never-names-ids</docs>
public sealed record IdentityUnresolvedSettlementResult {
  /// <summary>The rows this call settled.</summary>
  public int Settled { get; init; }

  /// <summary>The origin's identity-unresolved rows left after it.</summary>
  public long Remaining { get; init; }

  /// <summary>Where the next call resumes; null when nothing is left.</summary>
  public IdentityUnresolvedSettlementCursor? NextCursor { get; init; }
}
