// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;

namespace Whizbang.Data.Postgres;

/// <summary>
/// How many inbox rows a claim's acquisition leased, as <c>claim_work</c> says it in a notice (#2958): a claim returns
/// the streams it acquired and the streams it re-offers in one set, so only the claim can tell them apart. The
/// EF Core coordinator reads it through here into <c>WorkBatch.InboxRowsAcquired</c> (the Dapper coordinator claims
/// perspective streams only).
/// </summary>
/// <docs>fundamentals/work-coordinator/claim-loop#stealing</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/ClaimAcquisitionNoticesTests.cs</tests>
public static class ClaimAcquisitionNotices {
  /// <summary>The notice's text before the count: <c>whizbang.inbox_acquired=&lt;rows&gt;</c>, raised only when rows were leased.</summary>
  public const string INBOX_ACQUIRED_PREFIX = "whizbang.inbox_acquired=";

  /// <summary>Adds the count a notice carries to <paramref name="acquired"/>; any other notice leaves it as it was.</summary>
  /// <param name="messageText">The notice's message text.</param>
  /// <param name="acquired">The rows counted so far on this claim; null while no such notice has arrived.</param>
  /// <returns>The rows counted, null when no such notice has arrived.</returns>
  public static int? AddInboxAcquired(string messageText, int? acquired) =>
    messageText.StartsWith(INBOX_ACQUIRED_PREFIX, StringComparison.Ordinal)
      && int.TryParse(messageText.AsSpan(INBOX_ACQUIRED_PREFIX.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var rows)
      ? (acquired ?? 0) + rows
      : acquired;
}
