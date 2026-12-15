// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;
using Whizbang.Core.Lenses;
using Whizbang.Core.Serialization;
using Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Source-generated JsonSerializerContext for test types.
/// Registers test perspective models for POCO JSON mapping with Npgsql.
/// </summary>
[JsonSourceGenerationOptions(
  DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
  WriteIndented = false)]
[JsonSerializable(typeof(Order))]
[JsonSerializable(typeof(SampleOrderCreatedEvent))]
[JsonSerializable(typeof(TestOrderId))]
[JsonSerializable(typeof(PerspectiveMetadata))]
[JsonSerializable(typeof(PerspectiveScope))]
[JsonSerializable(typeof(ActionTestModel))]
[JsonSerializable(typeof(ActionTestCreatedEvent))]
[JsonSerializable(typeof(ActionTestUpdatedEvent))]
[JsonSerializable(typeof(ActionTestSoftDeletedEvent))]
[JsonSerializable(typeof(ActionTestPurgedEvent))]
[JsonSerializable(typeof(RebuildBalanceModel))]
[JsonSerializable(typeof(RebuildCreditedEvent))]
[JsonSerializable(typeof(RebuildDebitedEvent))]
[JsonSerializable(typeof(FanOutReplayOrder))]
[JsonSerializable(typeof(FanOutReplayOrderPlaced))]
[JsonSerializable(typeof(FanOutReplayOrderMoved))]
[JsonSerializable(typeof(FanOutReplayOrderShipped))]
[JsonSerializable(typeof(FanOutReplayCustomerRenamed))]
[JsonSerializable(typeof(RebuildInventoryModel))]
[JsonSerializable(typeof(RebuildStockAdjustedEvent))]
[JsonSerializable(typeof(MultiPerspectiveUpsertSymmetryTests.ModelOne))]
[JsonSerializable(typeof(MultiPerspectiveUpsertSymmetryTests.ModelTwo))]
[JsonSerializable(typeof(FullLinqSupportTests.CustomerOrder))]
[JsonSerializable(typeof(FullLinqSupportTests.Address))]
[JsonSerializable(typeof(Perspectives.WhizbangIdDocumentStorageTests.ProbeDocument))]
[JsonSerializable(typeof(Perspectives.WhizbangIdDocumentStorageTests.ListDocument))]
[JsonSerializable(typeof(Perspectives.StrongIdPolymorphicBaseModel))]
[JsonSerializable(typeof(Perspectives.StrongIdPolymorphicDerivedModel))]
[JsonSerializable(typeof(Perspectives.StrongIdPolymorphicDetail))]
[JsonSerializable(typeof(Perspectives.StrongIdPolymorphicDerivedDetail))]
[JsonSerializable(typeof(Perspectives.StrongIdPolymorphicContainerModel))]
[JsonSerializable(typeof(Perspectives.StrongIdRewritePromoted))]
// Values a collective sets on physical fields serialize with the persistence profile, like any document value.
[JsonSerializable(typeof(Collective.CollectivePhysicalColumnIntegrationTests.TicketKind))]
[JsonSerializable(typeof(Collective.CollectivePhysicalColumnIntegrationTests.TicketTag))]
[JsonSerializable(typeof(Collective.CollectivePhysicalColumnIntegrationTests.TicketSettings))]
[JsonSerializable(typeof(Collective.CollectivePhysicalColumnIntegrationTests.OrderInfo))]
[JsonSerializable(typeof(Dictionary<string, int>))]
[JsonSerializable(typeof(float[]))]
[JsonSerializable(typeof(FullLinqSupportTests.OrderItem))]
[JsonSerializable(typeof(Collective.CollectiveDispatcherEFCoreIntegrationTests.CellsModel))]
[JsonSerializable(typeof(Collective.CollectiveDispatcherEFCoreIntegrationTests.PolymorphicStrongIdModel))]
// The shared vector fixtures' read models (#2629), mapped by hand rather than generated.
[JsonSerializable(typeof(Perspectives.SharedVectorDocument))]
[JsonSerializable(typeof(Perspectives.InlineVectorDocument))]
[JsonSerializable(typeof(Perspectives.UnsharedVectorDocument))]
public partial class TestJsonContext : JsonSerializerContext {
  /// <summary>
  /// Module initializer that registers TestJsonContext with the global registry.
  /// Runs automatically when the assembly is loaded.
  /// </summary>
  // CA2255: Intentional use of ModuleInitializer in test code for JSON context registration
#pragma warning disable CA2255
  [ModuleInitializer]
#pragma warning restore CA2255
  internal static void Initialize() {
    JsonContextRegistry.RegisterContext(TestJsonContext.Default);
  }
}
