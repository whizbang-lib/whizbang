// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Whizbang.Core.Lenses;

namespace Whizbang.Core.Perspectives;

/// <summary>
/// What a collective apply does with a soft-deleted record of its model (#3028 addendum A.1). A live record is always
/// applied; this says what happens to a record whose stream's last life was deleted.
/// </summary>
/// <remarks>
/// <c>Inherit</c> takes the next layer: per apply, then the handler's <see cref="CollectiveApplyForAttribute"/>, then
/// <see cref="CollectiveDefaults"/>. The resolved value is recorded on the apply, and every replay uses the recorded value.
/// Phase 0 of #3028 declares the type for the convergence scenarios; the apply does not honor it yet.
/// </remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
public enum SoftDeletedRowTreatment {
  /// <summary>Take the next layer's value.</summary>
  Inherit = 0,

  /// <summary>Update the deleted record in place, now. The built-in default.</summary>
  Apply = 1,

  /// <summary>Hold the apply back for the record and fold it after the record's undelete event.</summary>
  Defer = 2,

  /// <summary>Never apply it to the record, not even after an undelete.</summary>
  Skip = 3,
}

/// <summary>
/// What a collective apply does with a record that is out of its table when the apply passes it: archived with its stream,
/// or evicted by row retention (#3028 addendum A.1). Updating it in place is not possible, so there is no <c>Apply</c>.
/// </summary>
/// <remarks>The values match <see cref="SoftDeletedRowTreatment"/> on purpose.</remarks>
/// <docs>fundamentals/messaging/collective-events</docs>
public enum AbsentRowTreatment {
  /// <summary>Take the next layer's value.</summary>
  Inherit = 0,

  /// <summary>Fold the apply when the record returns, at the point it left. The built-in default.</summary>
  Defer = 2,

  /// <summary>Never apply it to the record, not even after it returns.</summary>
  Skip = 3,
}

/// <summary>
/// The spec a <c>[CollectiveApplyFor]</c> handler returns (#3028 addendum A.2): the setters, the optional cohort predicate,
/// and the options this one apply takes where it differs from the handler's and the consumer's.
/// </summary>
/// <typeparam name="TModel">The perspective model.</typeparam>
/// <param name="Setters">The setters the apply runs on every record it reaches.</param>
/// <docs>fundamentals/messaging/collective-events</docs>
public sealed record CollectiveSpec<TModel>(Expression<Action<ICollectiveSetters<TModel>>> Setters)
    : ICollectiveSpec<TModel> where TModel : class {
  /// <summary>The cohort predicate, beyond the scope's own filter; null reaches every record in scope.</summary>
  public Expression<Func<PerspectiveRow<TModel>, bool>>? Where { get; init; }

  /// <summary>This apply's options; every member inherits unless set.</summary>
  public CollectiveApplyOptions Options { get; init; } = CollectiveApplyOptions.Inherit;
}

/// <summary>
/// What one apply does differently from its handler and <see cref="CollectiveDefaults"/> (#3028 addendum A.2): set on the
/// spec a handler returns, chosen from the event's own data. Every member inherits unless set.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
public sealed record CollectiveApplyOptions {
  /// <summary>What this apply does with a soft-deleted record.</summary>
  public SoftDeletedRowTreatment SoftDeletedRows { get; init; }

  /// <summary>What this apply does with a record archived with its stream.</summary>
  public AbsentRowTreatment ArchivedRows { get; init; }

  /// <summary>What this apply does with a record evicted by row retention.</summary>
  public AbsentRowTreatment EvictedRows { get; init; }

  /// <summary>Rows per batch for this apply; null inherits.</summary>
  public int? BatchSize { get; init; }

  /// <summary>The server-side statement timeout of this apply's batches, in seconds; null inherits.</summary>
  public int? StatementTimeoutSeconds { get; init; }

  /// <summary>Inherit everything.</summary>
  public static CollectiveApplyOptions Inherit { get; } = new();
}

/// <summary>
/// The options an apply ran with (#3028 addendum A.4), every field set. Recorded on the apply as canonical JSON with a
/// fingerprint, and never resolved again for a recorded apply: replay reads the recorded value.
/// </summary>
/// <param name="Version">The payload version; every version stays readable.</param>
/// <param name="SoftDeletedRows">The treatment of soft-deleted records.</param>
/// <param name="ArchivedRows">The treatment of records archived with their stream.</param>
/// <param name="EvictedRows">The treatment of records evicted by row retention.</param>
/// <param name="BatchSize">Rows per batch.</param>
/// <param name="StatementTimeoutSeconds">The batches' server-side statement timeout, in seconds; null for none.</param>
/// <docs>fundamentals/messaging/collective-events</docs>
public sealed record ResolvedCollectiveOptions(
    int Version, SoftDeletedRowTreatment SoftDeletedRows, AbsentRowTreatment ArchivedRows, AbsentRowTreatment EvictedRows,
    int BatchSize, int? StatementTimeoutSeconds) {
  /// <summary>The payload version this release writes.</summary>
  public const int CURRENT_VERSION = 1;

  /// <summary>
  /// The treatments bit-packed, two bits each (soft-deleted in bits 0 and 1, archived in 2 and 3, evicted in 4 and 5): the
  /// value SQL filters on.
  /// </summary>
  public short Coverage => (short)((int)SoftDeletedRows | ((int)ArchivedRows << 2) | ((int)EvictedRows << 4));

  /// <summary>
  /// The options as canonical JSON, keys in a fixed order: <c>{"v":1,"SoftDeletedRows":"Apply",...}</c>. Batch size and
  /// timeout are recorded too, though they never change a result.
  /// </summary>
  public string ToJson() =>
    "{\"v\":" + Version.ToString(global::System.Globalization.CultureInfo.InvariantCulture)
    + ",\"SoftDeletedRows\":\"" + SoftDeletedRows.ToString() + "\""
    + ",\"ArchivedRows\":\"" + ArchivedRows.ToString() + "\""
    + ",\"EvictedRows\":\"" + EvictedRows.ToString() + "\""
    + ",\"BatchSize\":" + BatchSize.ToString(global::System.Globalization.CultureInfo.InvariantCulture)
    + ",\"StatementTimeoutSeconds\":"
    + (StatementTimeoutSeconds is { } seconds ? seconds.ToString(global::System.Globalization.CultureInfo.InvariantCulture) : "null")
    + "}";

  /// <summary>
  /// SHA-256 over the semantic options only (the version and the three treatments): batch size and timeout never change
  /// a result, so they never change the fingerprint.
  /// </summary>
  public byte[] Fingerprint() => global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(
    "{\"v\":" + Version.ToString(global::System.Globalization.CultureInfo.InvariantCulture)
    + ",\"SoftDeletedRows\":\"" + SoftDeletedRows.ToString() + "\""
    + ",\"ArchivedRows\":\"" + ArchivedRows.ToString() + "\""
    + ",\"EvictedRows\":\"" + EvictedRows.ToString() + "\"}"));
}

/// <summary>
/// The fingerprints of the predicate and the <c>SET</c> list a handler renders for one collective (#3028 addendum A.5), the
/// two an apply records as <c>predicate_fp</c> and <c>setters_fp</c>.
/// </summary>
/// <param name="Predicate">SHA-256 of the rendered <c>WHERE</c> and its bound values.</param>
/// <param name="Setters">SHA-256 of the rendered <c>SET</c> list and its bound values.</param>
/// <docs>fundamentals/messaging/collective-events#when-the-code-or-the-defaults-change</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveFingerprintTests.cs</tests>
public sealed record CollectiveSpecFingerprints(byte[] Predicate, byte[] Setters);

/// <summary>What a recapture of a collective's decisions changed (#3028 addendum A.6).</summary>
/// <param name="Added">Records the apply now reaches and did not.</param>
/// <param name="Dropped">Records the apply reached and no longer does.</param>
/// <param name="Unchanged">Records whose decision did not change.</param>
/// <param name="Frozen">Records below their replay floor, whose decision is final.</param>
/// <docs>fundamentals/messaging/collective-events</docs>
public sealed record CollectiveRecaptureResult(long Added, long Dropped, long Unchanged, long Frozen) {
  /// <summary>
  /// The applies the recapture refused to decide again, each with its reason: an apply whose predicate reads a sibling model
  /// cannot be decided again against the sibling's state at the time, so its recorded decisions stand (#3028 addendum A.6).
  /// </summary>
  public IReadOnlyList<CollectiveRecaptureRefusal> Refused { get; init; } = [];

  /// <summary>Equal when every count is equal and the same applies were refused, in the same order, for the same reasons.</summary>
  /// <param name="other">The other result.</param>
  /// <returns>Whether they are equal.</returns>
  public bool Equals(CollectiveRecaptureResult? other) =>
    other is not null && Added == other.Added && Dropped == other.Dropped && Unchanged == other.Unchanged && Frozen == other.Frozen
      && Refused.SequenceEqual(other.Refused);

  /// <inheritdoc/>
  public override int GetHashCode() => HashCode.Combine(Added, Dropped, Unchanged, Frozen, Refused.Count);
}

/// <summary>An apply a recapture refused to decide again, and why (#3028 addendum A.6).</summary>
/// <param name="CollectiveId">The collective the apply ran.</param>
/// <param name="EntryKey">The apply's handler.</param>
/// <param name="Reason">Why it was refused.</param>
/// <docs>fundamentals/messaging/collective-events#recapturing-recorded-decisions</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Collective/CollectiveRecaptureTests.cs</tests>
public sealed record CollectiveRecaptureRefusal(Guid CollectiveId, string EntryKey, string Reason);

/// <summary>
/// Re-decides recorded collective applies under today's options and code (#3028 addendum A.6): a bounded, resumable pass,
/// with a dry run that counts and writes nothing.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
public interface ICollectiveRecapture {
  /// <summary>Re-decides the applies of <paramref name="modelType"/>, or only <paramref name="applies"/> when given.</summary>
  /// <param name="modelType">The perspective model.</param>
  /// <param name="applies">The collective event ids to re-decide; null re-decides every apply of the model.</param>
  /// <param name="dryRun">Count only; write nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The counts per outcome.</returns>
  Task<CollectiveRecaptureResult> RunAsync(
      Type modelType, IReadOnlyList<Guid>? applies, bool dryRun, CancellationToken cancellationToken = default);
}

/// <summary>
/// The fingerprint of a rendered statement fragment and its bound values (#3028 addendum A.5): SHA-256 over the SQL text
/// and its parameters in name order, so the same decision function always gives the same bytes. An apply records the
/// fingerprints of the <c>WHERE</c> and the <c>SET</c> list it ran.
/// </summary>
/// <docs>fundamentals/messaging/collective-events</docs>
public static class CollectiveFingerprint {
  /// <summary>The fingerprint of <paramref name="sql"/> with <paramref name="parameters"/> bound.</summary>
  /// <param name="sql">The rendered fragment.</param>
  /// <param name="parameters">Its parameters; their order does not matter.</param>
  /// <returns>32 bytes.</returns>
  /// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/CollectiveOptionsResolutionTests.cs</tests>
  public static byte[] Of(string sql, IEnumerable<KeyValuePair<string, object?>> parameters) {
    ArgumentNullException.ThrowIfNull(sql);
    ArgumentNullException.ThrowIfNull(parameters);
    var text = new global::System.Text.StringBuilder(sql);
    foreach (var (name, value) in parameters.OrderBy(p => p.Key, StringComparer.Ordinal)) {
      text.Append('\n').Append(name).Append('=').Append(_canonical(value));
    }
    return global::System.Security.Cryptography.SHA256.HashData(global::System.Text.Encoding.UTF8.GetBytes(text.ToString()));
  }

  // A bound value as invariant text: an array element by element, so a setter's text[] path counts by its parts.
  private static string _canonical(object? value) => value switch {
    null or DBNull => "null",
    string s => "s:" + s,
    global::System.Collections.IEnumerable items and not string => "[" + string.Join(",", items.Cast<object?>().Select(_canonical)) + "]",
    IFormattable f => f.ToString(null, global::System.Globalization.CultureInfo.InvariantCulture),
    _ => value.ToString() ?? "",
  };
}
