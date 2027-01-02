// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>#2837, scenario E8: a perspective left applying only what a converter replaces would silently receive nothing.</summary>
/// <code-under-test>src/Whizbang.Core/Messaging/ReplacedEventValidator.cs</code-under-test>
[Category("Unit")]
public class ReplacedEventValidatorTests {
  private sealed record Shipped : IEvent;
  private sealed record Dispatched : IEvent;
  private sealed record SentOut : IEvent;
  private sealed record Unrelated : IEvent;

  private sealed class ShippedToDispatched : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(Shipped)];
    public IReadOnlyList<Type> TargetTypes => [typeof(Dispatched)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is Shipped;
    public IEvent Upcast(IEvent storedEvent) => new Dispatched();
  }

  private sealed class DispatchedToSentOut : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(Dispatched)];
    public IReadOnlyList<Type> TargetTypes => [typeof(SentOut)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is Dispatched;
    public IEvent Upcast(IEvent storedEvent) => new SentOut();
  }

  // Keeps the type: an event moved to another stream, say.
  private sealed class SameType : IEventUpcaster {
    public IReadOnlyList<Type> SourceTypes => [typeof(Unrelated)];
    public IReadOnlyList<Type> TargetTypes => [typeof(Unrelated)];
    public bool CanUpcast(IEvent storedEvent) => storedEvent is Unrelated;
    public IEvent Upcast(IEvent storedEvent) => storedEvent;
  }

  private static async Task _startAsync(params Type[] applied) {
    var services = new ServiceCollection();
    services.AddEventUpcaster<ShippedToDispatched>();
    services.AddEventUpcaster<DispatchedToSentOut>();
    services.AddEventUpcaster<SameType>();
    services.AddScoped<IPerspectiveRunnerRegistry>(_ => new Registry([.. applied.Select(TypeNameFormatter.Format)]));
    await using var provider = services.BuildServiceProvider();
    var validator = provider.GetServices<IHostedService>().OfType<ReplacedEventValidator>().Single();
    await validator.StartAsync(CancellationToken.None);
    await validator.StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task APerspectiveOfOnlyTheReplacedType_IsRefused_NamingItAndWhatToApplyAsync() {
    var refused = await Assert.That(() => _startAsync(typeof(Shipped), typeof(Unrelated))).ThrowsExactly<InvalidOperationException>();

    await Assert.That(refused!.Message).Contains("Shipping.ShipmentPerspective").And.Contains(nameof(Shipped)).And.Contains(nameof(Dispatched)).And.Contains(nameof(SentOut));
    await Assert.That(refused.Message).DoesNotContain(nameof(Unrelated));
  }

  [Test]
  public async Task APerspectiveOfAStepInTheMiddle_IsRefusedTooAsync() =>
    await Assert.That(() => _startAsync(typeof(Dispatched))).ThrowsExactly<InvalidOperationException>();

  /// <summary>It may still apply the old type: a converter can decline an event, which then stays what it was.</summary>
  [Test]
  public async Task APerspectiveThatAlsoAppliesWhatItBecomes_StartsAsync() {
    await _startAsync(typeof(Shipped), typeof(SentOut));
    await _startAsync(typeof(SentOut));
    await _startAsync(typeof(Unrelated));
    await _startAsync();
  }

  [Test]
  public async Task AHostWithoutPerspectives_StartsAsync() {
    await using var provider = new ServiceCollection().AddEventUpcaster<ShippedToDispatched>().BuildServiceProvider();

    await provider.GetServices<IHostedService>().OfType<ReplacedEventValidator>().Single().StartAsync(CancellationToken.None);
    await Assert.That(() => new ReplacedEventValidator(null!)).Throws<ArgumentNullException>();
  }

  private sealed class Registry(string[] applied) : IPerspectiveRunnerRegistry {
    public IPerspectiveRunner? GetRunner(string perspectiveName, IServiceProvider serviceProvider) => null;
    public IReadOnlyList<PerspectiveRegistrationInfo> GetRegisteredPerspectives() =>
      [new("Shipping.ShipmentPerspective", "global::Shipping.ShipmentPerspective", "global::Shipping.Shipment", applied)];
    public IReadOnlyList<Type> GetEventTypes() => [];
    public IReadOnlySet<LifecycleStage> LifecycleStagesWithReceptors => new HashSet<LifecycleStage>();
  }
}
