// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Locks;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// Applies the service's retention policies (#3009): for each policy, erases the keys of its data class and purpose that
/// are older than its period, as bulk selector erasures in bounded batches, through <see cref="ISubjectEraser"/>, so each
/// batch is an ordinary erasure (feed entry, cascade, tombstone) recorded with origin
/// <see cref="SubjectErasureOrigin.Retention"/>. The retention worker runs it on an interval; an operator can run it too.
/// </summary>
/// <remarks>
/// <para>
/// A dry run changes nothing, takes no lock, and reports exactly the keys the sweep then erases. One instance of the
/// service sweeps at a time, under a named session lock (<c>whizbang.subject-retention-sweep</c>): a sweep that finds another running does
/// nothing and says so.
/// </para>
/// <para>
/// No selector a sweep uses leaves the data class or the purpose open, and each erasure names its batch of subjects.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#retention</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectRetentionSweeperTests.cs</tests>
public interface ISubjectRetentionSweeper {
  /// <summary>Runs one sweep of every policy, or previews it.</summary>
  /// <param name="dryRun">When <see langword="true"/>, reports what the sweep would erase and changes nothing.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>What the sweep erased, or would.</returns>
  ValueTask<SubjectRetentionSweepResult> SweepAsync(bool dryRun = false, CancellationToken cancellationToken = default);
}

/// <summary>What one retention sweep erased, or would erase (#3009).</summary>
/// <param name="DryRun">Whether this was a preview that changed nothing.</param>
/// <param name="Policies">Each policy the sweep reached, in order, with its keys.</param>
/// <docs>fundamentals/security/subject-data-protection#retention</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectRetentionSweeperTests.cs</tests>
public sealed record SubjectRetentionSweepResult(bool DryRun, IReadOnlyList<SubjectRetentionPolicyResult> Policies) {
  /// <summary>Another instance was sweeping, so this sweep did nothing.</summary>
  public bool HeldElsewhere { get; init; }

  /// <summary>The sweep lost its lock part way and stopped before its next batch; the next sweep takes up the rest.</summary>
  public bool LockLost { get; init; }

  /// <summary>Every key erased, or that would be, across the policies, as a new list on each call.</summary>
  /// <returns>The keys of every policy, in policy order.</returns>
  public IReadOnlyList<SubjectKeyRef> AllKeys() => [.. Policies.SelectMany(static p => p.Keys)];
}

/// <summary>What a retention sweep did for one policy (#3009).</summary>
/// <param name="Policy">The policy.</param>
/// <param name="CreatedBefore">The age bound the sweep used: keys created before it are older than the policy's period.</param>
/// <param name="Keys">The keys erased, or that would be.</param>
/// <param name="Erasures">How many bulk erasures the keys took; zero for a dry run.</param>
/// <docs>fundamentals/security/subject-data-protection#retention</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectRetentionSweeperTests.cs</tests>
public sealed record SubjectRetentionPolicyResult(
  SubjectRetentionPolicy Policy, DateTimeOffset CreatedBefore, IReadOnlyList<SubjectKeyRef> Keys, int Erasures);

/// <summary>
/// The lock one retention sweep holds (#3009): a session lock for the whole service database, kept alive by the sweeping
/// instance and released when the sweep ends, so one instance of a service sweeps at a time and a crashed sweep's holding
/// lapses with its lease.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#retention</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectRetentionSweeperTests.cs</tests>
internal abstract class SubjectRetentionSweepLock : ISessionLock {
  /// <summary>The one key the sweep holds.</summary>
  public const string KEY = "sweep";

  /// <inheritdoc />
  public static LockDefinition Definition { get; } = _register(
    new LockDefinition("whizbang.subject-retention-sweep", LockKind.Session, Order: 0, LockScope.Global));

  // Registered with the definitions the startup drift report reads, as a generated lock is.
  private static LockDefinition _register(LockDefinition definition) {
    LockDefinitionRegistry.Register(definition);
    return definition;
  }
}
