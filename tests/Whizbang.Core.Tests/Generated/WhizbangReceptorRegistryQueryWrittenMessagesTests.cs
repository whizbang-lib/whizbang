// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Generated;
using Whizbang.Core.Messaging;
using Whizbang.Core.Registry;

using Whizbang.Core.Tests.Helpers;

namespace Whizbang.Core.Tests.Generated;

/// <summary>
/// The author registry answers which message types this service writes (#2900): the commands and events its receptors
/// return, unioned across every loaded assembly's contribution, or across the host's own service's when the host is
/// scoped. An answer the registry cannot give (no contribution, or a contribution an older generator built) is unknown,
/// never empty.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Generated/WhizbangReceptorRegistryQuery.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/WhizbangReceptorRegistryQueryAdapter.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Messaging/IAuthorRegistry.cs</code-under-test>
[NotInParallel("ReceptorRegistryQueryAggregation")]
public class WhizbangReceptorRegistryQueryWrittenMessagesTests {
  private static readonly ServiceAssemblyScope _orders = ServiceAssemblyScope.Compute(["Orders"], new Dictionary<string, ServiceAssemblyFacts> {
    ["Orders"] = new("Orders", true, []),
    ["Billing"] = new("Billing", true, []),
  });

  [Before(Test)]
  public void ResetRegistry() {
    AssemblyRegistry<ReceptorRegistryContribution>.ClearForTesting();
    WhizbangReceptorRegistryQuery.ClearCacheForTesting();
  }

  [After(Test)]
  public void TeardownRegistry() => GeneratedRegistrations.RestoreReceptors();

  [Test]
  public async Task TwoAssemblies_WrittenMessageTypes_AreTheUnion_DeduplicatedAndSortedAsync() {
    AssemblyRegistry<ReceptorRegistryContribution>.Register(_contribution(null, "Orders.OrderPlaced, Orders", "Shared.Audited, Shared"));
    AssemblyRegistry<ReceptorRegistryContribution>.Register(_contribution(null, "Shared.Audited, Shared", "Billing.Charge, Billing"));

    await Assert.That(WhizbangReceptorRegistryQuery.GetWrittenMessageTypes()).IsEquivalentTo(
      ["Billing.Charge, Billing", "Orders.OrderPlaced, Orders", "Shared.Audited, Shared"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("every assembly's receptors count, a type two assemblies write is listed once, and the order is deterministic");
  }

  [Test]
  public async Task AnAssemblyThatWritesNothing_ContributesAnEmptyList_AndTheAnswerIsStillKnownAsync() {
    AssemblyRegistry<ReceptorRegistryContribution>.Register(_contribution(null, "Orders.OrderPlaced, Orders"));
    AssemblyRegistry<ReceptorRegistryContribution>.Register(_contribution(null));

    await Assert.That(WhizbangReceptorRegistryQuery.GetWrittenMessageTypes()).IsEquivalentTo(["Orders.OrderPlaced, Orders"]);
  }

  [Test]
  public async Task AContributionThatPredatesTheList_MakesTheAnswerUnknownAsync() {
    AssemblyRegistry<ReceptorRegistryContribution>.Register(_contribution(null, "Orders.OrderPlaced, Orders"));
    AssemblyRegistry<ReceptorRegistryContribution>.Register(new ReceptorRegistryContribution {
      AnyConsumerTypes = [],
      InboxHandlerTypes = [],
      StageTypes = new Dictionary<LifecycleStage, IReadOnlyCollection<string>>(),
    });

    await Assert.That(WhizbangReceptorRegistryQuery.GetWrittenMessageTypes()).IsNull()
      .Because("an assembly an older generator built may write types nobody can see");
  }

  [Test]
  public async Task NoContributionAtAll_IsUnknown_NotEmptyAsync() {
    await Assert.That(WhizbangReceptorRegistryQuery.GetWrittenMessageTypes()).IsNull()
      .Because("a registry nothing has populated knows nothing, and must not read as 'writes nothing'");
  }

  [Test]
  public async Task Adapter_GetWrittenMessageTypes_ReadsTheGeneratedRegistryAsync() {
    AssemblyRegistry<ReceptorRegistryContribution>.Register(_contribution(null, "Orders.OrderPlaced, Orders"));
#pragma warning disable CA1859 // asked through the registry interface, the way every reader asks it
    IAuthorRegistry adapter = new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance);
#pragma warning restore CA1859

    await Assert.That(adapter.GetWrittenMessageTypes()).IsEquivalentTo(["Orders.OrderPlaced, Orders"]);
  }

  [Test]
  public async Task AScopedHost_AnswersForItsOwnServicesWritesOnlyAsync() {
    AssemblyRegistry<ReceptorRegistryContribution>.Register(_contribution("Billing", "Billing.Charge, Billing"));
#pragma warning disable CA1859 // asked through the registry interface, the way every reader asks it
    IAuthorRegistry query = new WhizbangReceptorRegistryQueryAdapter(NullReceptorRegistry.Instance, _orders);
#pragma warning restore CA1859

    await Assert.That(query.GetWrittenMessageTypes()).IsNull()
      .Because("with none of its own service's contributions loaded, the host cannot know what it writes");

    AssemblyRegistry<ReceptorRegistryContribution>.Register(_contribution("Orders", "Orders.OrderPlaced, Orders"));

    await Assert.That(query.GetWrittenMessageTypes()).IsEquivalentTo(["Orders.OrderPlaced, Orders"])
      .Because("another service's writes in the same process are not this host's");
  }

  [Test]
  public async Task ARegistryThatPredatesTheQuestion_AnswersUnknownAsync() {
    IAuthorRegistry custom = new NoAnswerRegistry();

    await Assert.That(custom.GetWrittenMessageTypes()).IsNull();
  }

  [Test]
  public async Task Defaults_TheAuthorRegistry_IsTheReceptorRegistryQueryAsync() {
    var services = new ServiceCollection();
    services.TryAddWhizbangDefaults();
    await using var provider = services.BuildServiceProvider();

    await Assert.That(provider.GetRequiredService<IAuthorRegistry>()).IsSameReferenceAs(provider.GetRequiredService<IReceptorRegistryQuery>())
      .Because("one registry: the consumed and written answers come from the same generated data and the same scope");
  }

  private static ReceptorRegistryContribution _contribution(string? assembly, params string[] written) => new() {
    AssemblyName = assembly,
    AnyConsumerTypes = [],
    InboxHandlerTypes = [],
    StageTypes = new Dictionary<LifecycleStage, IReadOnlyCollection<string>>(),
    WrittenMessageTypes = written,
  };

  private sealed class NoAnswerRegistry : IAuthorRegistry;
}
