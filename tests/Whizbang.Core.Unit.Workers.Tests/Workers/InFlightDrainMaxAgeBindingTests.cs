// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// #3218: how long a drain's in-flight marker keeps its stream out of the claim's re-offer is
/// <c>Whizbang:Workers:Claim:InFlightDrainMaxAgeSeconds</c>, bound where the worker pipeline registers the drain
/// channels, with a default of <see cref="ClaimWorkerOptions.DEFAULT_IN_FLIGHT_DRAIN_MAX_AGE_SECONDS"/>. A hung drain
/// now stalls its stream until its marker lapses, so the age is the operator's to set.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/WorkerPipelineExtensions.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/InFlightDrainMarkers.cs</code-under-test>
public class InFlightDrainMaxAgeBindingTests {
  private static readonly DateTimeOffset _start = new(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);

  [Test]
  public async Task TheDefault_IsTwoMinutesAsync() =>
    await Assert.That(new ClaimWorkerOptions().InFlightDrainMaxAgeSeconds).IsEqualTo(120);

  [Test]
  public async Task AChannelBuiltWithoutAnAge_LapsesItsMarkersAtTheDefaultAsync() {
    var clock = new FakeTimeProvider(_start);
    var channels = new (Action<Guid> Mark, Func<Guid, bool> IsInFlight)[] {
      _probe(new InboxDrainChannel(clock)),
      _probe(new OutboxDrainChannel(clock)),
      _probe(new PerspectiveDrainChannel(clock)),
    };
    var stream = TrackedGuid.New().Value;
    foreach (var (mark, _) in channels) {
      mark(stream);
    }

    clock.Advance(TimeSpan.FromSeconds(ClaimWorkerOptions.DEFAULT_IN_FLIGHT_DRAIN_MAX_AGE_SECONDS - 1));
    foreach (var (_, isInFlight) in channels) {
      await Assert.That(isInFlight(stream)).IsTrue();
    }

    clock.Advance(TimeSpan.FromSeconds(1));
    foreach (var (_, isInFlight) in channels) {
      await Assert.That(isInFlight(stream)).IsFalse()
        .Because("a marker no drain refreshed for the default age has lapsed, so its stream is offered again");
    }
  }

  [Test]
  public async Task TheWorkerPipeline_BindsTheAge_IntoEveryDrainChannelAsync() {
    var clock = new FakeTimeProvider(_start);
    var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> {
      ["Whizbang:Workers:Claim:InFlightDrainMaxAgeSeconds"] = "30",
    }).Build();
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    services.AddSingleton<IConfiguration>(configuration);
    services.AddSingleton<TimeProvider>(clock);
    services.AddWhizbangWorkers();
    await using var provider = services.BuildServiceProvider();
    var channels = new (Action<Guid> Mark, Func<Guid, bool> IsInFlight)[] {
      _probe(provider.GetRequiredService<IInboxDrainChannel>()),
      _probe(provider.GetRequiredService<IOutboxDrainChannel>()),
      _probe(provider.GetRequiredService<IPerspectiveDrainChannel>()),
    };
    var stream = TrackedGuid.New().Value;
    foreach (var (mark, _) in channels) {
      mark(stream);
    }

    clock.Advance(TimeSpan.FromSeconds(29));
    foreach (var (_, isInFlight) in channels) {
      await Assert.That(isInFlight(stream)).IsTrue();
    }

    clock.Advance(TimeSpan.FromSeconds(1));
    foreach (var (_, isInFlight) in channels) {
      await Assert.That(isInFlight(stream)).IsFalse()
        .Because("the configured age, not the default, decides when a stranded marker lapses");
    }
  }

  private static (Action<Guid>, Func<Guid, bool>) _probe(IInboxDrainChannel channel) => (channel.MarkDraining, channel.IsInFlight);
  private static (Action<Guid>, Func<Guid, bool>) _probe(IOutboxDrainChannel channel) => (channel.MarkDraining, channel.IsInFlight);
  private static (Action<Guid>, Func<Guid, bool>) _probe(IPerspectiveDrainChannel channel) => (channel.MarkDraining, channel.IsInFlight);
}
