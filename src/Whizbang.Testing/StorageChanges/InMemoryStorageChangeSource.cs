// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Globalization;
using Whizbang.Core.StorageChanges;

namespace Whizbang.Testing.StorageChanges;

/// <summary>
/// A storage change source held in memory (#3241), for testing an application's handling of storage change events without
/// a storage account: register it in place of a provider's source, record the changes a test needs, and they are dispatched
/// as a provider's would be. It declares the capabilities it is created with (every kind, ordered, replayable and pushed by
/// default), and refuses to record a kind it does not declare, as a real source never reports one.
/// </summary>
/// <remarks>
/// A replayable source keeps every change and reads from a position (the number of changes before it). One that is not
/// replayable delivers each change until it is acknowledged, as a broker queue does, so a test can see a redelivery. A
/// <see cref="StorageChangeCapabilities.Push"/> source's read waits for the next change when there is none, so a test's change
/// is dispatched as it is recorded, and the host needs neither a database nor a transport. Create it without
/// <see cref="StorageChangeCapabilities.Push"/> to have it polled on a schedule, as a change feed is.
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#testing-with-the-in-memory-source</docs>
/// <tests>tests/Whizbang.Testing.Tests/StorageChanges/InMemoryStorageChangeSourceTests.cs</tests>
public sealed class InMemoryStorageChangeSource : IStorageChangeSource {
  /// <summary>The provider name its locations carry.</summary>
  public const string PROVIDER_NAME = "in-memory";

  /// <summary>What a source created without capabilities declares: every kind, in order, replayable, pushed.</summary>
  public const StorageChangeCapabilities DEFAULT_CAPABILITIES =
    StorageChangeCapabilities.AllKinds | StorageChangeCapabilities.Ordered | StorageChangeCapabilities.Replayable
    | StorageChangeCapabilities.Push;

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
  public IReadOnlyList<StorageChange> Changes {
    get {
      lock (_gate) {
        return [.. _log];
      }
    }
  }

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
  public StorageChange Record(StorageChangeKind kind, string container, string path = "", string? previousPath = null) {
    ArgumentException.ThrowIfNullOrWhiteSpace(container);
    ArgumentNullException.ThrowIfNull(path);
    if (kind == StorageChangeKind.ObjectRenamed && previousPath is null) {
      throw new ArgumentException("A rename names the path the object had before it.", nameof(previousPath));
    }
    var number = Interlocked.Increment(ref _recorded);
    var change = new StorageChange {
      Kind = kind,
      Location = new StorageObjectLocation(PROVIDER_NAME, Account, container, path),
      PreviousLocation = previousPath is null ? null : new StorageObjectLocation(PROVIDER_NAME, Account, container, previousPath),
      OccurredAt = _time.GetUtcNow(),
      ProviderEventId = Name + "-" + number.ToString(CultureInfo.InvariantCulture),
      Position = number.ToString("D20", CultureInfo.InvariantCulture),
    };
    Append(change);
    return change;
  }

  /// <summary>
  /// Appends <paramref name="change"/> as given: for a change with a provider id already delivered, a redelivery, as a
  /// provider that delivers at least once makes.
  /// </summary>
  /// <param name="change">The change.</param>
  /// <exception cref="InvalidOperationException">The source does not declare its kind.</exception>
  public void Append(StorageChange change) {
    ArgumentNullException.ThrowIfNull(change);
    if (!Capabilities.HasFlag(change.Capability)) {
      throw new InvalidOperationException(
        $"The in-memory source '{Name}' does not declare {change.Kind}, so it cannot report one; create it with that capability.");
    }
    TaskCompletionSource appended;
    lock (_gate) {
      _log.Add(change);
      _pending.Add(change);
      appended = _appended;
      _appended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    }
    appended.TrySetResult();
  }

  /// <inheritdoc />
  public string DescribeFix(StorageChangeCapabilities missing) =>
    $"The in-memory source '{Name}' was created without {StorageChangeCapabilityNames.Describe(missing)}; pass them in its capabilities.";

  /// <inheritdoc />
  public async Task<StorageChangeBatch> ReadAsync(string? cursor, int maxChanges, CancellationToken cancellationToken) {
    Task appended;
    lock (_gate) {
      Reads++;
      if (FailNextRead is { } failure) {
        FailNextRead = null;
        throw failure;
      }
      appended = _appended.Task;
    }
    var batch = _read(cursor, maxChanges);
    if (batch.Changes.Count > 0 || !Capabilities.HasFlag(StorageChangeCapabilities.Push)) {
      return batch;
    }
    // A push read with nothing to read waits for the next change, as a broker's receive does.
    await appended.WaitAsync(cancellationToken).ConfigureAwait(false);
    return _read(cursor, maxChanges);
  }

  // A replayable source reads from its position; a queue delivers, from its start, what was not acknowledged.
  private StorageChangeBatch _read(string? cursor, int maxChanges) {
    lock (_gate) {
      if (Capabilities.HasFlag(StorageChangeCapabilities.Replayable)) {
        var from = cursor is null ? 0 : int.Parse(cursor, NumberStyles.None, CultureInfo.InvariantCulture);
        List<StorageChange> read = [.. _log.Skip(from).Take(maxChanges)];
        return new StorageChangeBatch(read, (from + read.Count).ToString(CultureInfo.InvariantCulture));
      }
      List<StorageChange> pending = [.. _pending.Take(maxChanges)];
      return new StorageChangeBatch(pending, null) { Receipt = pending.Count };
    }
  }

  /// <inheritdoc />
  public Task AcknowledgeAsync(StorageChangeBatch batch, CancellationToken cancellationToken) {
    ArgumentNullException.ThrowIfNull(batch);
    if (batch.Receipt is int count) {
      lock (_gate) {
        // A queue drops what it delivered, so it is not delivered again.
        _pending.RemoveRange(0, Math.Min(count, _pending.Count));
      }
    }
    return Task.CompletedTask;
  }
}
