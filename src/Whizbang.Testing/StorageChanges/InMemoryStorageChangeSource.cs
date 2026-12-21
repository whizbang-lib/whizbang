// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163, S4487, CS0067, S3264, CA1822, S2933, CS0169, RCS1170, CA1823, IDE0052 // RED: stubs until the GREEN commit


using System.Globalization;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Testing.StorageChanges;

/// <summary>
/// A storage change source held in memory (#3241), for testing an application's handling of storage change events without
/// a storage account: register it in place of a provider's source, record the changes a test needs, and the worker reads
/// and dispatches them as it would a provider's. It declares the capabilities it is created with (every kind, ordered and
/// replayable by default), and refuses to record a kind it does not declare, as a real source never reports one.
/// </summary>
/// <remarks>
/// A replayable source keeps every change and reads from a position (the number of changes before it). One that is not
/// replayable delivers each change until it is acknowledged, as a broker queue does, so a test can see a redelivery. A
/// <see cref="StorageChangeCapabilities.Push"/> source's read waits for the next change when there is none.
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#testing-with-the-in-memory-source</docs>
/// <tests>tests/Whizbang.Testing.Tests/StorageChanges/InMemoryStorageChangeSourceTests.cs</tests>
public sealed class InMemoryStorageChangeSource : IStorageChangeSource {
  /// <summary>The provider name its locations carry.</summary>
  public const string PROVIDER_NAME = "in-memory";

  /// <summary>What a source created without capabilities declares: every kind, in order, replayable.</summary>
  public const StorageChangeCapabilities DEFAULT_CAPABILITIES =
    StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Ordered | StorageChangeCapabilities.Replayable;

  private readonly Lock _gate = new();
  private readonly List<StorageChange> _log = [];
  private readonly TimeProvider _time;
  private TaskCompletionSource _appended = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly List<StorageChange> _pending = [];
  private int _recorded;

  /// <summary>Creates the source.</summary>
  /// <param name="name">Its name, as a watch's <c>Source</c> gives it.</param>
  /// <param name="account">The account its locations carry.</param>
  /// <param name="capabilities">What it declares.</param>
  /// <param name="timeProvider">The clock a recorded change is dated by; the system clock when <see langword="null"/>.</param>
  public InMemoryStorageChangeSource(
      string name = "in-memory", string account = "test-account", StorageChangeCapabilities capabilities = DEFAULT_CAPABILITIES,
      TimeProvider? timeProvider = null) {
    ArgumentException.ThrowIfNullOrWhiteSpace(name);
    ArgumentException.ThrowIfNullOrWhiteSpace(account);
    Name = name;
    Account = account;
    Capabilities = capabilities;
    _time = timeProvider ?? TimeProvider.System;
  }

  /// <inheritdoc />
  public string Name { get; }

  /// <inheritdoc />
  public string Provider => PROVIDER_NAME;

  /// <inheritdoc />
  public string Account { get; }

  /// <inheritdoc />
  public StorageChangeCapabilities Capabilities { get; }

  /// <summary>How many reads were made.</summary>
  public int Reads { get; private set; }

  /// <summary>When set, the next read throws it (once), as a provider that cannot be reached does.</summary>
  public Exception? FailNextRead { get; set; }

  /// <summary>Every change recorded or appended, in order.</summary>
  public IReadOnlyList<StorageChange> Changes => throw new NotImplementedException();

  /// <summary>
  /// Records a change of <paramref name="kind"/> to the object at <paramref name="path"/> in <paramref name="container"/>
  /// (the container's own change when <paramref name="path"/> is empty), with a new provider id and position, dated now.
  /// </summary>
  /// <param name="kind">The kind.</param>
  /// <param name="container">The container.</param>
  /// <param name="path">The object's path; empty for the container itself.</param>
  /// <param name="previousPath">For a rename, the object's path before it (in the same container); required for a rename.</param>
  /// <returns>The change recorded.</returns>
  /// <exception cref="InvalidOperationException">The source does not declare <paramref name="kind"/>.</exception>
  /// <exception cref="ArgumentException">A rename names no previous path.</exception>
  public StorageChange Record(StorageChangeKind kind, string container, string path = "", string? previousPath = null) =>
    throw new NotImplementedException();

  /// <summary>
  /// Appends <paramref name="change"/> as given: for a change with a provider id already delivered, a redelivery, as a
  /// provider that delivers at least once makes.
  /// </summary>
  /// <param name="change">The change.</param>
  /// <exception cref="InvalidOperationException">The source does not declare its kind.</exception>
  public void Append(StorageChange change) => throw new NotImplementedException();

  /// <inheritdoc />
  public string DescribeFix(StorageChangeCapabilities missing) => throw new NotImplementedException();

  /// <inheritdoc />
  public Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) =>
    throw new NotImplementedException();

  /// <inheritdoc />
  public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) => throw new NotImplementedException();
}
