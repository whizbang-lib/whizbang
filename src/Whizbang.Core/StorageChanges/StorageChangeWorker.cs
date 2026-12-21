// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

#pragma warning disable S1144, RCS1213, S2325, CS9113, RCS1163, S4487, CS0067, S3264, CA1822, S2933, CS0169, RCS1170, CA1823, IDE0052 // RED: stubs until the GREEN commit


using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Whizbang.Core.Locks;

namespace Whizbang.Core.StorageChanges;

/// <summary>
/// The lock that lets one instance of the fleet read a storage change source (#3241): a session lock for the whole
/// service database, keyed by the source's name, kept alive by the reading instance. A crashed reader's holding lapses
/// with its lease and another instance takes over from the saved position.
/// </summary>
/// <docs>fundamentals/storage/storage-change-events#one-reader-per-source</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/StorageChanges/StorageChangeWorkerTests.cs</tests>
internal abstract class StorageChangeReaderLock : ISessionLock {
  /// <inheritdoc />
  public static LockDefinition Definition { get; } = _register(
    new LockDefinition("whizbang.storage-change-reader", LockKind.Session, Order: 0, LockScope.Global));

  // Registered with the definitions the startup drift report reads, as a generated lock is.
  private static LockDefinition _register(LockDefinition definition) {
    LockDefinitionRegistry.Register(definition);
    return definition;
  }
}

/// <summary>
/// Reads every storage change source a watch names and dispatches its changes as events (#3241). Every instance runs the
/// worker; for each source, the instance that holds the source's lock reads it and the others wait, asking again every
/// <see cref="StorageChangeOptions.PollInterval"/>, so one instance of the fleet reads each source and another takes over
/// when it stops. With no watch it does nothing and ends at once.
/// </summary>
/// <remarks>
/// A read that fails (the provider cannot be reached, a publish fails) is logged and raised on <see cref="ReadFailed"/>,
/// and read again after the poll interval from the saved position: nothing it had not dispatched is lost, and nothing it
/// had is dispatched again.
/// </remarks>
/// <docs>fundamentals/storage/storage-change-events#one-reader-per-source</docs>
/// <tests>tests/Whizbang.Core.Component.Tests/StorageChanges/StorageChangeWorkerTests.cs</tests>
public sealed partial class StorageChangeWorker : BackgroundService, RunControl.IObeysRunPermit {
  private readonly IReadOnlyList<IStorageChangeSource> _sources;
  private readonly StorageChangeOptions _options;
  private readonly IStorageChangeLedger _ledger;
  private readonly IStorageChangePublisher _publisher;
  private readonly ILocks _locks;
  private readonly TimeProvider _time;
  private readonly ILogger _logger;

  /// <summary>Creates the worker.</summary>
  /// <param name="sources">The registered sources.</param>
  /// <param name="options">The watches and the reader's settings.</param>
  /// <param name="ledger">Where each source's position and dispatched ids are kept.</param>
  /// <param name="publisher">Publishes each event.</param>
  /// <param name="locks">The named locks, for the one-reader-per-source lock.</param>
  /// <param name="timeProvider">The clock the waits run on; the system clock when <see langword="null"/>.</param>
  /// <param name="logger">Logs which instance reads, and each failed read.</param>
  public StorageChangeWorker(
      IEnumerable<IStorageChangeSource> sources, IOptions<StorageChangeOptions> options, IStorageChangeLedger ledger,
      IStorageChangePublisher publisher, ILocks locks, TimeProvider? timeProvider, ILogger<StorageChangeWorker>? logger) {
    ArgumentNullException.ThrowIfNull(sources);
    ArgumentNullException.ThrowIfNull(options);
    _sources = [.. sources];
    _options = options.Value;
    _ledger = ledger ?? throw new ArgumentNullException(nameof(ledger));
    _publisher = publisher ?? throw new ArgumentNullException(nameof(publisher));
    _locks = locks ?? throw new ArgumentNullException(nameof(locks));
    _time = timeProvider ?? TimeProvider.System;
    _logger = logger ?? NullLogger<StorageChangeWorker>.Instance;
  }

  /// <summary>The run permit every read obeys: an instance standing down, paused or stopping starts no read.</summary>
  public RunControl.WhizbangRunPermit RunPermit { get; } = new();

  /// <summary>Raised with a source's name when this instance took the source's lock and starts reading it.</summary>
  public event Action<string>? ReadingStarted;

  /// <summary>Raised with a source's name when another instance holds its lock; this one asks again after the poll interval.</summary>
  public event Action<string>? HeldElsewhere;

  /// <summary>Raised after every read, with what it did: the signal a test or a monitor waits on.</summary>
  public event Action<StorageChangePass>? Dispatched;

  /// <summary>Raised with a source's name and why, after a read that failed; it is read again after the poll interval.</summary>
  public event Action<string, Exception>? ReadFailed;

  /// <inheritdoc />
  protected override Task ExecuteAsync(CancellationToken stoppingToken) => throw new NotImplementedException();
}
