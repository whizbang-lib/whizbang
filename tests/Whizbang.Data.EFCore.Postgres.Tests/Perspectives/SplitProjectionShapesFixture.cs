// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;

namespace Whizbang.Data.EFCore.Postgres.Tests;

// In the root test namespace like the other fixture contexts: a context in a sub-namespace gets a Generated namespace
// there, which hides the project's own Generated namespace from every file in that sub-namespace.
// Split models in a context of their own, one per kind of promoted column a projected document can read (#2663), so the
// schema, the model configuration, the registries and the projected-document registration are all the generated ones.
// The kinds are the generator's own classification (PhysicalFieldScalar.DefaultColumnType and the column-type tables):
// a jsonb column for an object, a record, a user struct, a collection or a dictionary; a native column for the special
// types, enumerations, System value types and byte/float/double arrays. See SplitProjectionShapesIntegrationTests.

/// <summary>A material held under a zone's name.</summary>
public sealed record SplitMaterial {
  public string Code { get; init; } = "";
  public decimal Price { get; init; }
}

/// <summary>A constraint on the materials a zone may take.</summary>
public sealed record SplitMaterialConstraint {
  public List<string> Allowed { get; init; } = [];
}

/// <summary>A selection two levels down: a dictionary of records and a dictionary of identifiers.</summary>
public sealed record SplitZoneSelection {
  public Dictionary<string, SplitMaterial> Zones { get; init; } = [];
  public Dictionary<string, Guid> Artwork { get; init; } = [];
}

/// <summary>The promoted member of <see cref="SplitCatalogView"/>: a record holding dictionaries one and two levels down.</summary>
public sealed record SplitCatalogSelection {
  public string Mode { get; init; } = "Full";
  public SplitZoneSelection? Fixed { get; init; }
  public Dictionary<string, SplitMaterialConstraint>? Narrowed { get; init; }
}

/// <summary>An element of a list the document keeps.</summary>
public sealed record SplitVariant {
  public string Name { get; init; } = "";
  public int Seats { get; init; }
}

/// <summary>
/// The model shape a projected-document read failed on (#2663): Split, one promoted complex member whose type holds
/// dictionaries nested one and two levels down, beside a list of records and scalars the document keeps.
/// </summary>
[WhizbangSerializable]
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture; the promoted fields are read back, never filtered on")]
public sealed record SplitCatalogView {
  [StreamId]
  public Guid Id { get; init; }

  [PhysicalField]
  public SplitCatalogSelection Selection { get; init; } = new();

  public IReadOnlyList<SplitVariant> Variants { get; init; } = [];

  public string Name { get; init; } = "";

  public int Revision { get; init; }
}

/// <summary>An object a column holds.</summary>
public sealed class SplitPlace {
  public string City { get; set; } = "";
  public int Zone { get; set; }
}

/// <summary>An element of a list of records a column holds.</summary>
public sealed record SplitLabel(string Key, string Value);

/// <summary>An enumeration promoted to its column as its number.</summary>
public enum SplitTier {
  Bronze = 1,
  Silver = 2,
  Gold = 3,
}

/// <summary>A user struct, a jsonb column by the classification.</summary>
public readonly record struct SplitPoint(int X, int Y);

/// <summary>A jsonb object column (a class), nullable.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeJsonbObject {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public SplitPlace? Place { get; init; }
  public string Note { get; init; } = "";
}

/// <summary>A jsonb column holding a list of records.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeJsonbRecordList {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public List<SplitLabel> Labels { get; init; } = [];
  public string Note { get; init; } = "";
}

/// <summary>A jsonb column holding a dictionary of records at its top level.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeJsonbMap {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public Dictionary<string, SplitLabel> ByKey { get; init; } = [];
  public string Note { get; init; } = "";
}

/// <summary>A jsonb column holding a dictionary of dictionaries.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeJsonbNestedMap {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public Dictionary<string, Dictionary<string, int>> Nested { get; init; } = [];
  public string Note { get; init; } = "";
}

/// <summary>A jsonb column holding a user struct.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeJsonbStruct {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public SplitPoint Point { get; init; }
  public string Note { get; init; } = "";
}

/// <summary>Lists and arrays of primitives, which the classification makes jsonb columns.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapePrimitiveCollections {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public List<string> Tags { get; init; } = [];
  [PhysicalField] public string[] Codes { get; init; } = [];
  [PhysicalField] public Guid[] Refs { get; init; } = [];
  [PhysicalField] public IReadOnlyList<int> Counts { get; init; } = [];
  public string Note { get; init; } = "";
}

/// <summary>An array the author declared a native array column for.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeDeclaredArrays {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField(ColumnType = "text[]")] public string[] Words { get; init; } = [];
  [PhysicalField(ColumnType = "uuid[]")] public Guid[] Keys { get; init; } = [];
  public string Note { get; init; } = "";
}

/// <summary>An enumeration, non-nullable and nullable.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeEnums {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public SplitTier Tier { get; init; }
  [PhysicalField] public SplitTier? MaybeTier { get; init; }
  public string Note { get; init; } = "";
}

/// <summary>A strong identifier, non-nullable and nullable.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeStrongIds {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public TestOrderId OrderId { get; init; }
  [PhysicalField] public TestOrderId? MaybeOrderId { get; init; }
  public string Note { get; init; } = "";
}

/// <summary>Nullable value types.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeNullableValues {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public int? Size { get; init; }
  [PhysicalField] public bool? Flag { get; init; }
  [PhysicalField] public decimal? Amount { get; init; }
  [PhysicalField] public Guid? MaybeRef { get; init; }
  [PhysicalField] public long? Big { get; init; }
  public string Note { get; init; } = "";
}

/// <summary>The temporal types.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeTemporal {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public DateTimeOffset At { get; init; }
  [PhysicalField] public DateTimeOffset? MaybeAt { get; init; }
  [PhysicalField] public DateTime Stamp { get; init; }
  [PhysicalField] public DateOnly Day { get; init; }
  [PhysicalField] public TimeOnly Time { get; init; }
  public string Note { get; init; } = "";
}

/// <summary>The scalar special types and Guid.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeScalars {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public Guid Ref { get; init; }
  [PhysicalField] public string Name { get; init; } = "";
  [PhysicalField] public string? MaybeName { get; init; }
  [PhysicalField] public int Count { get; init; }
  [PhysicalField] public double Ratio { get; init; }
  [PhysicalField] public bool Active { get; init; }
  public string Note { get; init; } = "";
}

/// <summary>jsonb columns beside scalar columns.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeMixed {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public string Status { get; init; } = "";
  [PhysicalField] public Dictionary<string, int> Totals { get; init; } = [];
  [PhysicalField] public int Priority { get; init; }
  [PhysicalField] public List<SplitLabel>? Labels { get; init; }
  public string Note { get; init; } = "";
}

/// <summary>One promoted column.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeSingle {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public Dictionary<string, string> Sole { get; init; } = [];
  public string Note { get; init; } = "";
}

/// <summary>Many promoted columns, more than a tuple's seven before it nests, of every kind.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed record SplitShapeMany {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public string C01 { get; init; } = "";
  [PhysicalField] public int C02 { get; init; }
  [PhysicalField] public Dictionary<string, int> C03 { get; init; } = [];
  [PhysicalField] public Guid C04 { get; init; }
  [PhysicalField] public List<SplitLabel> C05 { get; init; } = [];
  [PhysicalField] public SplitTier C06 { get; init; }
  [PhysicalField] public DateTimeOffset C07 { get; init; }
  [PhysicalField] public SplitPlace? C08 { get; init; }
  [PhysicalField] public decimal? C09 { get; init; }
  [PhysicalField] public TestOrderId C10 { get; init; }
  [PhysicalField] public List<string> C11 { get; init; } = [];
  [PhysicalField] public bool C12 { get; init; }
  public string Note { get; init; } = "";
}

/// <summary>A class assigned in place, with a promoted dictionary.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed class SplitShapeSettableClass {
  [StreamId] public Guid Id { get; set; }
  [PhysicalField] public Dictionary<string, SplitLabel> ByKey { get; set; } = [];
  [PhysicalField] public int Priority { get; set; }
  public string Note { get; set; } = "";
}

/// <summary>A class with an init-only promoted dictionary, copied into a new instance.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory("test fixture")]
public sealed class SplitShapeInitOnlyClass {
  [StreamId] public Guid Id { get; set; }
  [PhysicalField] public Dictionary<string, SplitLabel> ByKey { get; init; } = [];
  public string Note { get; set; } = "";
}

/// <summary>An Extracted model with a promoted dictionary: its document holds the field too, so its projection is not rewritten.</summary>
[PerspectiveStorage(FieldStorageMode.Extracted)]
[SuppressIndexAdvisory("test fixture")]
public sealed record ExtractedShapeMap {
  [StreamId] public Guid Id { get; init; }
  [PhysicalField] public Dictionary<string, SplitLabel> ByKey { get; init; } = [];
  [PhysicalField] public int Priority { get; init; }
  public string Note { get; init; } = "";
}

public record SplitShapeNoted([property: StreamId] Guid Id) : IEvent;

[WhizbangPerspective("split-projection")]
public class SplitCatalogViewProjection : IPerspectiveFor<SplitCatalogView, SplitShapeNoted> {
  public SplitCatalogView Apply(SplitCatalogView currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitJsonbObjectProjection : IPerspectiveFor<SplitShapeJsonbObject, SplitShapeNoted> {
  public SplitShapeJsonbObject Apply(SplitShapeJsonbObject currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitJsonbRecordListProjection : IPerspectiveFor<SplitShapeJsonbRecordList, SplitShapeNoted> {
  public SplitShapeJsonbRecordList Apply(SplitShapeJsonbRecordList currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitJsonbMapProjection : IPerspectiveFor<SplitShapeJsonbMap, SplitShapeNoted> {
  public SplitShapeJsonbMap Apply(SplitShapeJsonbMap currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitJsonbNestedMapProjection : IPerspectiveFor<SplitShapeJsonbNestedMap, SplitShapeNoted> {
  public SplitShapeJsonbNestedMap Apply(SplitShapeJsonbNestedMap currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitJsonbStructProjection : IPerspectiveFor<SplitShapeJsonbStruct, SplitShapeNoted> {
  public SplitShapeJsonbStruct Apply(SplitShapeJsonbStruct currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitPrimitiveCollectionsProjection : IPerspectiveFor<SplitShapePrimitiveCollections, SplitShapeNoted> {
  public SplitShapePrimitiveCollections Apply(SplitShapePrimitiveCollections currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitDeclaredArraysProjection : IPerspectiveFor<SplitShapeDeclaredArrays, SplitShapeNoted> {
  public SplitShapeDeclaredArrays Apply(SplitShapeDeclaredArrays currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitEnumsProjection : IPerspectiveFor<SplitShapeEnums, SplitShapeNoted> {
  public SplitShapeEnums Apply(SplitShapeEnums currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitStrongIdsProjection : IPerspectiveFor<SplitShapeStrongIds, SplitShapeNoted> {
  public SplitShapeStrongIds Apply(SplitShapeStrongIds currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitNullableValuesProjection : IPerspectiveFor<SplitShapeNullableValues, SplitShapeNoted> {
  public SplitShapeNullableValues Apply(SplitShapeNullableValues currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitTemporalProjection : IPerspectiveFor<SplitShapeTemporal, SplitShapeNoted> {
  public SplitShapeTemporal Apply(SplitShapeTemporal currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitScalarsProjection : IPerspectiveFor<SplitShapeScalars, SplitShapeNoted> {
  public SplitShapeScalars Apply(SplitShapeScalars currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitMixedProjection : IPerspectiveFor<SplitShapeMixed, SplitShapeNoted> {
  public SplitShapeMixed Apply(SplitShapeMixed currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitSingleProjection : IPerspectiveFor<SplitShapeSingle, SplitShapeNoted> {
  public SplitShapeSingle Apply(SplitShapeSingle currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitManyProjection : IPerspectiveFor<SplitShapeMany, SplitShapeNoted> {
  public SplitShapeMany Apply(SplitShapeMany currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitSettableClassProjection : IPerspectiveFor<SplitShapeSettableClass, SplitShapeNoted> {
  public SplitShapeSettableClass Apply(SplitShapeSettableClass currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class SplitInitOnlyClassProjection : IPerspectiveFor<SplitShapeInitOnlyClass, SplitShapeNoted> {
  public SplitShapeInitOnlyClass Apply(SplitShapeInitOnlyClass currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangPerspective("split-projection")]
public class ExtractedShapeMapProjection : IPerspectiveFor<ExtractedShapeMap, SplitShapeNoted> {
  public ExtractedShapeMap Apply(ExtractedShapeMap currentData, SplitShapeNoted eventData) => currentData;
}

[WhizbangDbContext("split-projection", Schema = "public")]
public partial class SplitProjectionDbContext(DbContextOptions<SplitProjectionDbContext> options) : DbContext(options) {
}
