// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Serialization;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Data.Dapper.Postgres.Tests;

/// <summary>
/// #3218: the driver's turnkey registration of the perspective drain channel ages its in-flight markers by
/// <see cref="ClaimWorkerOptions.InFlightDrainMaxAgeSeconds"/>, as the worker pipeline's does. The driver registers the
/// channel first, so the pipeline's registration never replaces it, and a fixed age here would ignore the setting.
/// </summary>
/// <code-under-test>src/Whizbang.Data.Dapper.Postgres/ServiceCollectionExtensions.cs</code-under-test>
public class DapperDrainChannelMaxAgeTests {
  private const string CONNECTION_STRING = "Host=localhost;Database=whizbang_unused;Username=unused;Password=unused";
  private static readonly KeyValuePair<string, string>[] _noEntries = [];

  [Test]
  [Arguments(null)]
  [Arguments(30)]
  public async Task TheTurnkeyPerspectiveDrainChannel_LapsesItsMarkersAtTheClaimsAgeAsync(int? configuredSeconds) {
    var clock = new FakeTimeProvider(new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero));
    var services = new ServiceCollection().AddLogging();
    services.AddSingleton<TimeProvider>(clock);
    services.AddWhizbangPostgres(CONNECTION_STRING, JsonContextRegistry.CreateCombinedOptions(), initializeSchema: false, _noEntries, configureOptions: null);
    if (configuredSeconds is { } seconds) {
      services.Configure<ClaimWorkerOptions>(o => o.InFlightDrainMaxAgeSeconds = seconds);
    }
    await using var provider = services.BuildServiceProvider();
    var channel = provider.GetRequiredService<IPerspectiveDrainChannel>();
    var age = configuredSeconds ?? ClaimWorkerOptions.DEFAULT_IN_FLIGHT_DRAIN_MAX_AGE_SECONDS;
    var stream = TrackedGuid.New().Value;
    channel.MarkDraining(stream);

    clock.Advance(TimeSpan.FromSeconds(age - 1));
    await Assert.That(channel.IsInFlight(stream)).IsTrue();

    clock.Advance(TimeSpan.FromSeconds(1));
    await Assert.That(channel.IsInFlight(stream)).IsFalse()
      .Because("the claim's in-flight age decides when a marker its drain never cleared lapses");
  }
}
