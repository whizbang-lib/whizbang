// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Notifications;
using Whizbang.Core.Observability;
using Whizbang.Core.Tests.Workers;
using Whizbang.Data.Postgres;
using Whizbang.Data.Postgres.Notifications;

namespace Whizbang.Core.Tests.Notifications;

/// <summary>
/// #2915: the two remaining connection retries draw their waits with full jitter (the startup connection retry and the
/// LISTEN reconnect), and a refused connection waits at least the refusal floor. Each wait is computed with a fixed draw,
/// with no connection attempted.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Postgres/PostgresConnectionRetry.cs</code-under-test>
/// <code-under-test>src/Whizbang.Data.Postgres/Notifications/PgSharedNotifyConnection.cs</code-under-test>
public class ConnectionRetryJitterTests {
  [Test]
  public async Task ConnectionRetry_ALostConnection_WaitsTheDrawsShareOfTheScheduledDelayAsync() {
    var retry = new PostgresConnectionRetry(new PostgresOptions(), null, new FakeTimeProvider(), () => 0.5);

    await Assert.That(retry.NextWait(TimeSpan.FromSeconds(4), FakeDbException.WithSqlState("08006")))
      .IsEqualTo(TimeSpan.FromSeconds(2));
    await Assert.That(retry.NextWait(TimeSpan.FromSeconds(4), null)).IsEqualTo(TimeSpan.FromSeconds(2))
      .Because("a schema that is not ready yet is waited for with jitter too");
  }

  [Test]
  public async Task ConnectionRetry_ARefusedConnection_WaitsAtLeastTheRefusalFloorAsync() {
    var retry = new PostgresConnectionRetry(new PostgresOptions(), null, null, () => 0d);

    await Assert.That(retry.NextWait(TimeSpan.FromSeconds(1), FakeDbException.WithSqlState("53300")))
      .IsEqualTo(TimeSpan.FromSeconds(5));
  }

  [Test]
  public async Task ConnectionRetry_TheDefaultDraw_StaysUnderTheScheduledDelayAsync() {
    var retry = new PostgresConnectionRetry(new PostgresOptions());

    var wait = retry.NextWait(TimeSpan.FromSeconds(4), null);

    await Assert.That(wait).IsLessThanOrEqualTo(TimeSpan.FromSeconds(4));
  }

  [Test]
  public async Task ListenReconnect_WaitsTheDrawsShareOfTheBackoffAsync() {
    var connection = _connection(new WhizbangNotificationOptions {
      ListenReconnectInitialDelay = TimeSpan.FromSeconds(2),
      ListenReconnectMaxDelay = TimeSpan.FromSeconds(30),
      ListenReconnectBackoffMultiplier = 2.0,
      FailuresBeforeFallback = 100,
    });
    connection.ReconnectJitter = () => 0.5;

    await Assert.That(connection.ComputeReconnectDelay(3, FakeDbException.WithSqlState("08006")))
      .IsEqualTo(TimeSpan.FromSeconds(4))
      .Because("the third reconnect's bound is 8 s, and every instance draws its own share of it");
  }

  [Test]
  public async Task ListenReconnect_ARefusedConnection_WaitsAtLeastTheRefusalFloorAsync() {
    var connection = _connection(new WhizbangNotificationOptions {
      ListenReconnectInitialDelay = TimeSpan.FromSeconds(1),
      FailuresBeforeFallback = 100,
    });
    connection.ReconnectJitter = () => 0d;

    await Assert.That(connection.ComputeReconnectDelay(1, FakeDbException.WithSqlState("57P03")))
      .IsEqualTo(TimeSpan.FromSeconds(5));
  }

  [Test]
  public async Task ListenReconnect_TheDefaultDraw_StaysUnderTheBackoffAsync() {
    var connection = _connection(new WhizbangNotificationOptions {
      ListenReconnectInitialDelay = TimeSpan.FromSeconds(2),
      FailuresBeforeFallback = 100,
    });

    await Assert.That(connection.ComputeReconnectDelay(1, new InvalidOperationException("down")))
      .IsLessThanOrEqualTo(TimeSpan.FromSeconds(2));
  }

  private static PgSharedNotifyConnection _connection(WhizbangNotificationOptions options) =>
    new(Options.Create(options), new ConfigurationBuilder().AddInMemoryCollection([]).Build(),
      new ServiceInstanceProvider(Guid.NewGuid(), "utest-svc", "utest-host", processId: 1),
      NullLogger<PgSharedNotifyConnection>.Instance, timeProvider: new FakeTimeProvider());
}
