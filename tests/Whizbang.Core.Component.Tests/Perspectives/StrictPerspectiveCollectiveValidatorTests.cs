// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// #2788: a perspective that never shows a stale order cannot have a collective event applied to its model, because a
/// collective is written by predicate over many rows, outside any stream's cursor. The build refuses a perspective that
/// declares the guarantee (WHIZ301); a guarantee the service sets for every perspective is known only at startup, where
/// the host is refused, naming each perspective and the collective event applied to its model.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/StrictPerspectiveCollectiveValidator.cs</code-under-test>
/// <docs>fundamentals/perspectives/rewind#order-guarantee</docs>
[Category("CollectiveEvents")]
public class StrictPerspectiveCollectiveValidatorTests {
  private const string BY_OPTION = "Test.StrictCollective.ByOption";
  private const string DECLARES_REPAIRS = "Test.StrictCollective.DeclaresRepairs";
  private const string DECLARED_STRICT = "Test.StrictCollective.DeclaredStrict";

  public sealed record ByOptionModel;
  public sealed record DeclaresRepairsModel;
  public sealed record DeclaredStrictModel;
  public sealed record UnseenModel;
  public sealed record ArchiveEverything : CollectiveEventBase;

  static StrictPerspectiveCollectiveValidatorTests() {
    PerspectiveOrderGuarantees.Register(BY_OPTION, typeof(ByOptionModel), declared: null);
    PerspectiveOrderGuarantees.Register(DECLARES_REPAIRS, typeof(DeclaresRepairsModel), PerspectiveOrderGuarantee.RepairsAfter);
    PerspectiveOrderGuarantees.Register(DECLARED_STRICT, typeof(DeclaredStrictModel), PerspectiveOrderGuarantee.NeverShowsStaleOrder);
  }

  [Test]
  public async Task Validator_RequiresTheHostsServicesAsync() {
    await Assert.That(() => new StrictPerspectiveCollectiveValidator(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task AServiceThatKeepsTheDefaultGuarantee_StartsWithCollectivesOnItsModelsAsync() {
    await using var services = _services(PerspectiveOrderGuarantee.RepairsAfter, typeof(ByOptionModel), typeof(DeclaresRepairsModel));

    await _validator(services).StartAsync(CancellationToken.None);
  }

  [Test]
  public async Task AServiceWideStrictGuarantee_RefusesTheHost_NamingThePerspectiveAndTheCollectiveEventAsync() {
    await using var services = _services(
      PerspectiveOrderGuarantee.NeverShowsStaleOrder, typeof(ByOptionModel), typeof(DeclaresRepairsModel), typeof(UnseenModel));

    var refused = await Assert.That(() => _validator(services).StartAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    await Assert.That(refused!.Message).Contains(BY_OPTION);
    await Assert.That(refused.Message).Contains(nameof(ArchiveEverything));
    await Assert.That(refused.Message).DoesNotContain(DECLARES_REPAIRS)
      .Because("a perspective that declares RepairsAfter keeps it whatever the service sets");
  }

  [Test]
  public async Task ADeclaredStrictPerspective_IsRefusedToo_WhateverTheServiceSetsAsync() {
    await using var services = _services(PerspectiveOrderGuarantee.RepairsAfter, typeof(DeclaredStrictModel));

    var refused = await Assert.That(() => _validator(services).StartAsync(CancellationToken.None)).Throws<InvalidOperationException>();

    await Assert.That(refused!.Message).Contains(DECLARED_STRICT);
  }

  [Test]
  public async Task AHostWithNoCollectives_StartsAsync() {
    await using var services = _services(PerspectiveOrderGuarantee.NeverShowsStaleOrder);

    await _validator(services).StartAsync(CancellationToken.None);
    await _validator(services).StopAsync(CancellationToken.None);
  }

  [Test]
  public async Task TheCollectiveRegistration_AddsTheCheck_TurnkeyAsync() {
    var collection = new ServiceCollection();
    collection.AddLogging();
    collection.AddCollectiveApplyRegistryContribution<EmptyRegistry>();
    await using var services = collection.BuildServiceProvider();

    var validator = services.GetServices<IHostedService>().OfType<StrictPerspectiveCollectiveValidator>().Single();

    await validator.StartAsync(CancellationToken.None);
    await Assert.That(validator).IsNotNull().Because("a host with no worker options takes the default guarantee and starts");
  }

  private static StrictPerspectiveCollectiveValidator _validator(IServiceProvider services) => new(services);

  private static ServiceProvider _services(PerspectiveOrderGuarantee guarantee, params Type[] collectiveModels) {
    var collection = new ServiceCollection();
    collection.AddSingleton(Options.Create(new PerspectiveWorkerOptions { OrderGuarantee = guarantee }));
    collection.AddSingleton<ICollectiveApplyRegistry>(new FixedRegistry([.. collectiveModels.Select(_entry)]));
    return collection.BuildServiceProvider();
  }

  private static CollectiveApplyEntry _entry(Type model) => new(
    model, typeof(ArchiveEverything), typeof(StrictPerspectiveCollectiveValidatorTests), "Apply",
    CollectiveScopeHandling.Framework, CollectiveSpecKind.Linq, static (_, _, _) => null!);

  private sealed class FixedRegistry(IReadOnlyList<CollectiveApplyEntry> entries) : ICollectiveApplyRegistry {
    public IReadOnlyList<CollectiveApplyEntry> Entries { get; } = entries;
  }

  private sealed class EmptyRegistry : ICollectiveApplyRegistry {
    public IReadOnlyList<CollectiveApplyEntry> Entries { get; } = [];
  }
}
