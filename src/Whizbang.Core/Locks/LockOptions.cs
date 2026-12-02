// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;

namespace Whizbang.Core.Locks;

/// <summary>The named-lock engine's settings (#1390), bound from <c>Whizbang:Locks</c>.</summary>
/// <docs>fundamentals/locks/named-locks#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/Locks/LockSupportTests.cs</tests>
public sealed class LockOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:Locks";

  /// <summary>
  /// The service's default contention (D2): what a use does when neither it nor its definition says. Precedence: the use,
  /// then the definition, then this, then <see cref="LockContention.Reject"/>.
  /// </summary>
  public LockContention DefaultContention { get; set; } = LockContention.Reject;

  /// <summary>The lease of an operation-bound holding whose definition names none.</summary>
  public TimeSpan DefaultLease { get; set; } = TimeSpan.FromMinutes(5);

  /// <summary>The lease of a session holding whose definition names none.</summary>
  public TimeSpan SessionLease { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>The longest any wait may last; a longer timeout is cut to it.</summary>
  public TimeSpan MaxWait { get; set; } = TimeSpan.FromMinutes(15);

  /// <summary>How long a local waiter has to pick a hand-off up before it lapses.</summary>
  public TimeSpan PickupWindow { get; set; } = TimeSpan.FromSeconds(30);

  /// <summary>How often a local waiter polls, besides being woken by a release.</summary>
  public TimeSpan WaitPollInterval { get; set; } = TimeSpan.FromSeconds(2);

  /// <summary>The most rows each part of one reaper sweep handles.</summary>
  public int ReapBatch { get; set; } = 500;

  /// <summary>How long a vacated holding's history row is kept.</summary>
  public TimeSpan HistoryRetention { get; set; } = TimeSpan.FromDays(7);

  /// <summary>The most deadlock cycles one scan breaks.</summary>
  public int DeadlockScanLimit { get; set; } = 10;

  /// <summary>How far back a grant is suspect after a failover.</summary>
  public TimeSpan FailoverSuspectWindow { get; set; } = TimeSpan.FromMinutes(1);

  /// <summary>How far the token sequence jumps after a failover.</summary>
  public long FailoverTokenGap { get; set; } = 1_000_000;

  /// <summary>Publish <see cref="LockAcquired"/> (opt-in, D5).</summary>
  public bool PublishAcquired { get; set; }

  /// <summary>Publish <see cref="LockReleased"/> (opt-in, D5).</summary>
  public bool PublishReleased { get; set; }

  /// <summary>Publish <see cref="LockWaitStarted"/> (opt-in, D5).</summary>
  public bool PublishWaitStarted { get; set; }

  /// <summary>The lease a definition's holdings get.</summary>
  /// <param name="definition">The definition.</param>
  /// <returns>Its own lease, or the default for its kind.</returns>
  public TimeSpan LeaseFor(LockDefinition definition) {
    ArgumentNullException.ThrowIfNull(definition);
    return definition.Lease ?? (definition.Kind == LockKind.Session ? SessionLease : DefaultLease);
  }

  /// <summary>
  /// The contention a use resolves to (D2): its own, else its definition's, else <see cref="DefaultContention"/>, else
  /// Reject; and for a wait, its timeout (the use's, the definition's, else <see cref="MaxWait"/>), cut to
  /// <see cref="MaxWait"/>.
  /// </summary>
  /// <param name="definition">The definition.</param>
  /// <param name="useContention">The use's own choice.</param>
  /// <param name="useTimeout">The use's own timeout.</param>
  /// <returns>The policy and the wait.</returns>
  public (LockContention Contention, TimeSpan Wait) Resolve(LockDefinition definition, LockContention useContention, TimeSpan? useTimeout) {
    ArgumentNullException.ThrowIfNull(definition);
    var contention = LockContention.Reject;
    if (useContention != LockContention.Unspecified) {
      contention = useContention;
    } else if (definition.OnContention != LockContention.Unspecified) {
      contention = definition.OnContention;
    } else if (DefaultContention == LockContention.Wait) {
      contention = LockContention.Wait;
    }
    var wait = useTimeout ?? definition.WaitTimeout ?? MaxWait;
    return (contention, wait > MaxWait ? MaxWait : wait);
  }

  /// <summary>Binds the options from configuration without reflection.</summary>
  /// <param name="configuration">The configuration.</param>
  /// <returns>The options.</returns>
  public static LockOptions Bind(IConfiguration configuration) {
    ArgumentNullException.ThrowIfNull(configuration);
    var section = configuration.GetSection(SECTION);
    var options = new LockOptions();
    if (Enum.TryParse<LockContention>(section[nameof(DefaultContention)], ignoreCase: true, out var contention)) {
      options.DefaultContention = contention;
    }
    options.DefaultLease = _span(section, nameof(DefaultLease), options.DefaultLease);
    options.SessionLease = _span(section, nameof(SessionLease), options.SessionLease);
    options.MaxWait = _span(section, nameof(MaxWait), options.MaxWait);
    options.PickupWindow = _span(section, nameof(PickupWindow), options.PickupWindow);
    options.WaitPollInterval = _span(section, nameof(WaitPollInterval), options.WaitPollInterval);
    options.HistoryRetention = _span(section, nameof(HistoryRetention), options.HistoryRetention);
    options.FailoverSuspectWindow = _span(section, nameof(FailoverSuspectWindow), options.FailoverSuspectWindow);
    options.ReapBatch = _int(section, nameof(ReapBatch), options.ReapBatch);
    options.DeadlockScanLimit = _int(section, nameof(DeadlockScanLimit), options.DeadlockScanLimit);
    options.FailoverTokenGap = long.TryParse(section[nameof(FailoverTokenGap)], out var gap) ? gap : options.FailoverTokenGap;
    options.PublishAcquired = _bool(section, nameof(PublishAcquired));
    options.PublishReleased = _bool(section, nameof(PublishReleased));
    options.PublishWaitStarted = _bool(section, nameof(PublishWaitStarted));
    return options;
  }

  private static TimeSpan _span(IConfiguration section, string key, TimeSpan fallback) =>
    TimeSpan.TryParse(section[key], System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : fallback;

  private static int _int(IConfiguration section, string key, int fallback) => int.TryParse(section[key], out var value) ? value : fallback;

  private static bool _bool(IConfiguration section, string key) => bool.TryParse(section[key], out var value) && value;
}
