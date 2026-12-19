// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.Conventions;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Serialization;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>The deepest object of the document-key fixture, renamed by configuration inside a renamed parent.</summary>
public class KeyTown {
  public string Name { get; set; } = string.Empty;
}

/// <summary>A nested object renamed by configuration, holding a scalar and an object renamed the same way.</summary>
public class KeyInner {
  public string City { get; set; } = string.Empty;
  public KeyTown Town { get; set; } = new();
}

/// <summary>A nested object a model renames with <see cref="JsonPropertyNameAttribute"/>.</summary>
public class KeyAddress {
  public string Street { get; set; } = string.Empty;
}

/// <summary>An element of a collection renamed by configuration, holding an object renamed by attribute.</summary>
public class KeyLine {
  public string Sku { get; set; } = string.Empty;

  [JsonPropertyName("pkg")]
  public KeyAddress Package { get; set; } = new();
}

/// <summary>
/// A perspective model renamed every way a member can be: a nested object, its scalar and its own nested object by
/// configuration, a nested object by attribute, a collection by configuration whose element renames an object by
/// attribute, and a scalar by attribute, which Entity Framework and the serializer both honor.
/// </summary>
[SuppressIndexAdvisory("document-key fixture; written and read by the tests only")]
public class KeyModel {
  public string Title { get; set; } = string.Empty;

  [JsonPropertyName("nt")]
  public string Note { get; set; } = string.Empty;

  public KeyInner Inner { get; set; } = new();

  [JsonPropertyName("adr")]
  public KeyAddress Address { get; set; } = new();

  public List<KeyLine> Lines { get; set; } = [];
}

/// <summary>A model holding a nested object in a field, which Entity Framework maps only when told to.</summary>
[SuppressIndexAdvisory("document-key fixture; written and read by the tests only")]
public class KeyFieldModel {
#pragma warning disable S1104, CA1051 // a public field on purpose: the member under test is mapped from a field
  [JsonPropertyName("bx")]
  public KeyAddress Box = new();
#pragma warning restore S1104, CA1051

  public string Title { get; set; } = string.Empty;
}

/// <summary>A model whose two writers agree on every key: nothing renamed but a scalar, by attribute.</summary>
[SuppressIndexAdvisory("document-key fixture; written and read by the tests only")]
public class KeyAgreedModel {
  [JsonPropertyName("nt")]
  public string Note { get; set; } = string.Empty;

  public KeyAddress Address { get; set; } = new();
}

/// <summary>
/// The serializer's metadata for the fixture's models, joined to the persistence profile as a generated context joins
/// it, so the atomic upsert can write them.
/// </summary>
[JsonSerializable(typeof(KeyModel))]
[JsonSerializable(typeof(KeyAgreedModel))]
[JsonSerializable(typeof(List<KeyLine>))]
internal sealed partial class DocumentKeyFixtureJsonContext : JsonSerializerContext {
  [ModuleInitializer]
  internal static void Register() =>
    JsonContextRegistry.RegisterContext(Default, priority: 0, profile: SerializationProfile.Persistence);
}

/// <summary>Models and serializer options the document-key tests build.</summary>
internal static class DocumentKeyFixtures {
  /// <summary>The fixture's own table for <see cref="KeyModel"/>.</summary>
  public const string TABLE = "wh_per_key_model";

  /// <summary>The fixture's own table for <see cref="KeyAgreedModel"/>.</summary>
  public const string AGREED_TABLE = "wh_per_key_agreed";

  /// <summary>Options over the fixture's own context, whose metadata knows the member each property came from.</summary>
  public static JsonSerializerOptions WithProviders() => new() { TypeInfoResolver = DocumentKeyFixtureJsonContext.Default };

  /// <summary>
  /// Options over the same metadata with every attribute provider removed: the shape of the framework's generated
  /// contexts, which cannot say which member a property came from.
  /// </summary>
  public static JsonSerializerOptions WithoutProviders() => new() {
    TypeInfoResolver = DocumentKeyFixtureJsonContext.Default.WithAddedModifier(static info => {
      foreach (var property in info.Properties) {
        property.AttributeProvider = null;
      }
    }),
  };

  /// <summary>A finalized model with the Npgsql conventions, configured by <paramref name="configure"/>.</summary>
  public static IModel Model(Action<ModelBuilder> configure) {
    var builder = NpgsqlConventionSetBuilder.CreateModelBuilder();
    configure(builder);
    return builder.FinalizeModel();
  }

  /// <summary>
  /// <see cref="KeyModel"/>'s row, renamed by configuration as a hand-configured context renames it, and the
  /// framework scope with its <c>ex</c> key configured as the generated contexts configure it.
  /// </summary>
  public static void Renamed(ModelBuilder modelBuilder) =>
    modelBuilder.Entity<PerspectiveRow<KeyModel>>(entity => {
      System(entity, TABLE);
      entity.ComplexProperty(e => e.Data, d => {
        d.ToJson("data");
        d.ComplexProperty(p => p.Inner, i => {
          i.HasJsonPropertyName("inr");
          i.Property(p => p.City).HasJsonPropertyName("cty");
          i.ComplexProperty(p => p.Town, t => t.HasJsonPropertyName("twn"));
        });
        d.ComplexCollection(p => p.Lines, l => l.HasJsonPropertyName("lns"));
      });
    });

  /// <summary>
  /// <see cref="Renamed"/>, with a scalar inside each collection element renamed by configuration too: a key the rewrite
  /// moves inside every element. A nested object renamed by attribute is no such key once the options extension's
  /// convention gives it the attribute's name.
  /// </summary>
  public static void RenamedInElements(ModelBuilder modelBuilder) {
    Renamed(modelBuilder);
    modelBuilder.Entity<PerspectiveRow<KeyModel>>().ComplexProperty(e => e.Data)
      .ComplexCollection(p => p.Lines, l => l.Property(p => p.Sku).HasJsonPropertyName("sk"));
  }

  /// <summary><see cref="KeyAgreedModel"/>'s row: the two writers agree on every key.</summary>
  public static void Agreed(ModelBuilder modelBuilder) =>
    modelBuilder.Entity<PerspectiveRow<KeyAgreedModel>>(entity => {
      System(entity, AGREED_TABLE);
      entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
    });

  /// <summary>The row's system columns, its metadata and its scope, as the generated configuration maps them.</summary>
  public static void System<TModel>(EntityTypeBuilder<PerspectiveRow<TModel>> entity, string table, bool scopeKey = true)
      where TModel : class {
    entity.ToTable(table);
    entity.HasKey(e => e.Id);
    entity.Property(e => e.Id).HasColumnName("id");
    entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
    entity.ComplexProperty(e => e.Scope, s => {
      s.ToJson("scope");
      if (scopeKey) {
        s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
      }
    });
    entity.Property(e => e.CreatedAt).HasColumnName("created_at");
    entity.Property(e => e.UpdatedAt).HasColumnName("updated_at");
    entity.Property(e => e.Version).HasColumnName("version");
  }
}
