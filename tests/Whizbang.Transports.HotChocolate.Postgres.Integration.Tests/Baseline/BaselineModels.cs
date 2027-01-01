// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;



namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>Why the fixtures carry no indexes: every member is filtered and sorted by a request on purpose.</summary>
internal static class Fixture {
  public const string ADVISORY = "A baseline fixture for the GraphQL lens filter and sort surface (#3166); it exists to be queried on every member.";
}

/// <summary>The context the baseline lenses read through: the generator maps every perspective model here into it.</summary>
[WhizbangDbContext(Schema = "public")]
public partial class BaselineDbContext(DbContextOptions<BaselineDbContext> options) : DbContext(options);

/// <summary>An enumeration member, stored as its number.</summary>
public enum BaselineKind {
  Alpha,
  Beta,
  Gamma,
}

/// <summary>A strong id member.</summary>
[WhizbangId]
public readonly partial struct BaselineRefId;

/// <summary>A nested object member.</summary>
public sealed record BaselineAddress {
  public string City { get; init; } = "";
  public int Zip { get; init; }
}

/// <summary>An element of a list of objects.</summary>
public sealed record BaselineLine {
  public string Sku { get; init; } = "";
  public int Quantity { get; init; }
}

/// <summary>An abstract member, stored with its type discriminator.</summary>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(BaselineCircle), "circle")]
[JsonDerivedType(typeof(BaselineSquare), "square")]
public abstract record BaselineShape {
  public string Label { get; init; } = "";
}

/// <summary>One subtype of <see cref="BaselineShape"/>.</summary>
public sealed record BaselineCircle : BaselineShape {
  public double Radius { get; init; }
}

/// <summary>The other subtype of <see cref="BaselineShape"/>.</summary>
public sealed record BaselineSquare : BaselineShape {
  public double Side { get; init; }
}

/// <summary>Every scalar member type a perspective model can carry, each also as optional where it can be.</summary>
[SuppressIndexAdvisory(Fixture.ADVISORY)]
public sealed record ScalarItem {
  [StreamId]
  public Guid Id { get; init; }
  public string Name { get; init; } = "";
  public string? Note { get; init; }
  /// <summary>A char member: a one-character String in the schema (#3166).</summary>
  public char Grade { get; init; }
  public int Count { get; init; }
  public int? MaybeCount { get; init; }
  public long Big { get; init; }
  public short Small { get; init; }
  public byte Tiny { get; init; }
  public decimal Price { get; init; }
  public double Ratio { get; init; }
  public float Weight { get; init; }
  public bool Active { get; init; }
  public bool? MaybeActive { get; init; }
  public Guid Reference { get; init; }
  public Guid? MaybeReference { get; init; }
  public DateTime When { get; init; }
  public DateTime? MaybeWhen { get; init; }
  public DateTimeOffset At { get; init; }
  public DateOnly Day { get; init; }
  public TimeOnly Time { get; init; }
  public TimeSpan Span { get; init; }
  public BaselineKind Kind { get; init; }
  public BaselineKind? MaybeKind { get; init; }
  public BaselineRefId RefId { get; init; }
  public BaselineRefId? MaybeRefId { get; init; }
  public uint Units { get; init; }
}

/// <summary>Nested objects and lists, of scalars and of objects.</summary>
[SuppressIndexAdvisory(Fixture.ADVISORY)]
public sealed record ShapeItem {
  [StreamId]
  public Guid Id { get; init; }
  public string Name { get; init; } = "";
  public BaselineAddress Address { get; init; } = new();
  public BaselineAddress? MaybeAddress { get; init; }
  public List<string> Tags { get; init; } = [];
  public List<int> Scores { get; init; } = [];
  public List<BaselineLine> Lines { get; init; } = [];
}

/// <summary>Dictionary members.</summary>
[SuppressIndexAdvisory(Fixture.ADVISORY)]
public sealed record DictionaryItem {
  [StreamId]
  public Guid Id { get; init; }
  public string Name { get; init; } = "";
  public Dictionary<string, string> Attributes { get; init; } = [];
  public Dictionary<string, int> Counts { get; init; } = [];
}

/// <summary>Abstract members whose stored form carries the subtype.</summary>
[SuppressIndexAdvisory(Fixture.ADVISORY)]
public sealed record PolymorphicItem {
  [StreamId]
  public Guid Id { get; init; }
  public string Name { get; init; } = "";
#pragma warning disable WHIZ811 // the baseline covers polymorphic members whose stored form carries the subtype; a discriminator property would change what both engines are held to
  public BaselineShape? Shape { get; init; }
  public List<BaselineShape> Shapes { get; init; } = [];
#pragma warning restore WHIZ811
}

/// <summary>A vector member.</summary>
[SuppressIndexAdvisory(Fixture.ADVISORY)]
public sealed record VectorItem {
  [StreamId]
  public Guid Id { get; init; }
  public string Name { get; init; } = "";

  [VectorField(3)]
  public float[]? Embedding { get; init; }
}

/// <summary>Members promoted to columns and kept in the document as well.</summary>
[PerspectiveStorage(FieldStorageMode.Extracted)]
[SuppressIndexAdvisory(Fixture.ADVISORY)]
public sealed record PhysicalExtractedItem {
  [StreamId]
  public Guid Id { get; init; }
  public string Name { get; init; } = "";

  [PhysicalField]
  public string Sku { get; init; } = "";

  [PhysicalField]
  public decimal Price { get; init; }

  [PhysicalField]
  public int Stock { get; init; }

  [PhysicalField]
  public DateTime Listed { get; init; }

  [PhysicalField]
  public BaselineKind Kind { get; init; }
}

/// <summary>Members promoted to columns and kept only there.</summary>
[PerspectiveStorage(FieldStorageMode.Split)]
[SuppressIndexAdvisory(Fixture.ADVISORY)]
public sealed record PhysicalSplitItem {
  [StreamId]
  public Guid Id { get; init; }
  public string Name { get; init; } = "";

  [PhysicalField]
  public string Sku { get; init; } = "";

  [PhysicalField]
  public decimal Price { get; init; }

  [PhysicalField]
  public int Stock { get; init; }

  [PhysicalField]
  public DateTime Listed { get; init; }

  [PhysicalField]
  public BaselineKind Kind { get; init; }
}

/// <summary>Protected members: stored in plaintext, sealed, and sealed with a hashed lookup.</summary>
[SuppressIndexAdvisory(Fixture.ADVISORY)]
public sealed record ProtectedItem {
  [StreamId]
  [DataSubjectId]
  public Guid Id { get; init; }
  public string Name { get; init; } = "";

  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)]
  public string Nickname { get; init; } = "";

  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Ciphertext)]
  public string? Secret { get; init; }

  [Protected(DataClass.PersonalData, purpose: "Contact", Indexed = true)]
  public string? Email { get; init; }
}

/// <summary>The transport tests' order model (<c>Whizbang.Transports.HotChocolate.Tests</c>, <c>OrderReadModel</c>).</summary>
[SuppressIndexAdvisory(Fixture.ADVISORY)]
public sealed record OrderReadModel {
  [StreamId]
  public Guid Id { get; init; }
  public string CustomerName { get; init; } = string.Empty;
  public string Status { get; init; } = string.Empty;
  public decimal TotalAmount { get; init; }
  public DateTime CreatedAt { get; init; }
}

/// <summary>The transport tests' product model (<c>Whizbang.Transports.HotChocolate.Tests</c>, <c>ProductReadModel</c>).</summary>
[SuppressIndexAdvisory(Fixture.ADVISORY)]
public sealed record ProductReadModel {
  [StreamId]
  public Guid Id { get; init; }
  public string Name { get; init; } = string.Empty;
  public string Category { get; init; } = string.Empty;
  public decimal Price { get; init; }
  public int StockCount { get; init; }
}

/// <summary>
/// The ECommerce sample's catalog model (<c>samples/ECommerce/ECommerce.Contracts/Lenses/ProductDto.cs</c>), member for
/// member; only its table is named, since the transport tests' product model takes the default one.
/// </summary>
[PerspectiveTable("wh_per_baseline_catalog_product")]
public sealed record ProductDto {
  [StreamId]
  public Guid ProductId { get; init; }

  [Indexed]
  public string Name { get; init; } = string.Empty;

  [SuppressIndexAdvisory("long free text; a catalog sorts and filters by name and price, not by "
    + "description, and a btree over a paragraph costs more than the scan it saves")]
  public string? Description { get; init; }

  [Indexed]
  public decimal Price { get; init; }

  [SuppressIndexAdvisory("an opaque URL nobody orders a catalog by")]
  public string? ImageUrl { get; init; }

  [Indexed]
  public DateTime CreatedAt { get; init; }

  [SuppressIndexAdvisory("mostly null and not offered as an order; CreatedAt is the date this "
    + "catalog is sorted by")]
  public DateTime? UpdatedAt { get; init; }

  [Indexed]
  public DateTime? DeletedAt { get; init; }
}

/// <summary>The ECommerce sample's inventory model (<c>samples/ECommerce/ECommerce.Contracts/Lenses/InventoryLevelDto.cs</c>).</summary>
public sealed record InventoryLevelDto {
  [StreamId]
  public Guid ProductId { get; init; }

  [Indexed]
  public int Quantity { get; init; }

  [SuppressIndexAdvisory("a working count read alongside Available rather than ordered by")]
  public int Reserved { get; init; }

  [Indexed]
  public int Available { get; init; }

  [Indexed]
  public DateTime LastUpdated { get; init; }
}
