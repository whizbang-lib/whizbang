// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using TUnit.Assertions.Extensions;
using Whizbang.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests;

/// <summary>
/// Which member shapes the mapped path can materialize, and that the opaque path takes the rest.
/// </summary>
/// <remarks>
/// <para>
/// This is the executable source of the list in <c>MappedPathDiscovery</c>. That discovery decides
/// whether a perspective's document is stored as mapped properties or as one opaque value, and both
/// ways of being wrong are quiet: a shape wrongly called mappable takes a service down at startup,
/// and a shape wrongly called unmappable loses its indexing with nobody asking.
/// </para>
/// <para>
/// So the shapes are asserted against a real Entity Framework model build rather than reasoned
/// about. If a future Entity Framework accepts or refuses something different, this fails and the
/// discovery gets revisited, which is the point of keeping it.
/// </para>
/// <para>
/// No database is touched: building a model needs a provider, not a connection.
/// </para>
/// </remarks>
/// <docs>contributors/perspective-query-pipeline</docs>
// Shard4 holds the fewest classes, and these build models without touching the database, so
// they add no container time to whichever shard carries them.
[Category("Shard4")]
public class CollectionMemberShapeProbeTests {
  public record Tag(Guid TagId, string Label);

  /// <summary>A nested positional record whose constructor takes a collection.</summary>
  public record Turn(Guid TurnId, string Content, IReadOnlyList<Tag>? Tags);

  public class ListModel { [StreamId] public Guid Id { get; init; } public List<Tag> Items { get; init; } = []; }
  public class ListInterfaceModel { [StreamId] public Guid Id { get; init; } public IList<Tag> Items { get; init; } = []; }
  public class ImmutableModel { [StreamId] public Guid Id { get; init; } public ImmutableList<Tag> Items { get; init; } = []; }
  public class PrimitiveInterfaceModel { [StreamId] public Guid Id { get; init; } public IReadOnlyList<string> Items { get; init; } = []; }

  public class CollectionModel { [StreamId] public Guid Id { get; init; } public ICollection<Tag> Items { get; init; } = []; }
  public class EnumerableModel { [StreamId] public Guid Id { get; init; } public IEnumerable<Tag> Items { get; init; } = []; }
  public class ReadOnlyListModel { [StreamId] public Guid Id { get; init; } public IReadOnlyList<Tag> Items { get; init; } = []; }
  public class ReadOnlyCollectionModel { [StreamId] public Guid Id { get; init; } public IReadOnlyCollection<Tag> Items { get; init; } = []; }
  public class UnconstructibleElementModel { [StreamId] public Guid Id { get; init; } public List<Turn> Turns { get; init; } = []; }

  /// <summary>A tree node holding a list of itself (#2112).</summary>
  public record TreeNode { public string Label { get; set; } = ""; public List<TreeNode>? Children { get; set; } }
  public class RecursiveModel { [StreamId] public Guid Id { get; init; } public List<TreeNode>? Skeleton { get; set; } }

  /// <summary>A link holding the next link of its own type, a recursion through a single nested object.</summary>
  public class ChainLink { public string Label { get; set; } = ""; public ChainLink? Next { get; set; } }
  public class ChainModel { [StreamId] public Guid Id { get; init; } public ChainLink? Head { get; set; } }

  /// <summary>The document mapped property by property, which walks the whole graph.</summary>
  private sealed class MappedContext<TModel>(DbContextOptions<MappedContext<TModel>> options)
    : DbContext(options) where TModel : class {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<TModel>>(entity => {
        entity.ToTable("wh_per_probe");
        entity.HasKey(e => e.Id);
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        entity.ComplexProperty(e => e.Scope, s => {
          s.ToJson("scope");
          s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        });
      });
  }

  /// <summary>The document as one serialized value, which Entity Framework never looks inside.</summary>
  private sealed class OpaqueContext<TModel>(DbContextOptions<OpaqueContext<TModel>> options)
    : DbContext(options) where TModel : class {
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
      modelBuilder.Entity<PerspectiveRow<TModel>>(entity => {
        entity.ToTable("wh_per_probe");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Data).HasColumnName("data").HasColumnType("jsonb");
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        entity.ComplexProperty(e => e.Scope, s => {
          s.ToJson("scope");
          s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        });
      });
  }

  private static string? _buildError<TContext>(Func<DbContextOptions<TContext>, TContext> make, Type rowType)
    where TContext : DbContext {
    try {
      // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
      using var context = make(new DbContextOptionsBuilder<TContext>()
        .UseNpgsql("Host=localhost;Database=probe;Username=u;Password=p").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
      _ = context.Model.FindEntityType(rowType);
      return null;
    } catch (InvalidOperationException ex) {
      return ex.Message;
    }
  }

  private static string? _mapped<TModel>() where TModel : class =>
    _buildError<MappedContext<TModel>>(o => new MappedContext<TModel>(o), typeof(PerspectiveRow<TModel>));

  private static string? _opaque<TModel>() where TModel : class =>
    _buildError<OpaqueContext<TModel>>(o => new OpaqueContext<TModel>(o), typeof(PerspectiveRow<TModel>));

  /// <summary>The shapes the mapped path accepts, which must therefore keep their indexing.</summary>
  [Test]
  public async Task TheMappedPathAcceptsTheseShapesAsync() {
    await Assert.That(_mapped<ListModel>()).IsNull().Because("List of a complex element maps");
    await Assert.That(_mapped<ListInterfaceModel>()).IsNull().Because("IList maps: it can be filled");
    await Assert.That(_mapped<ImmutableModel>()).IsNull().Because("ImmutableList maps");
    await Assert.That(_mapped<PrimitiveInterfaceModel>()).IsNull()
      .Because("a collection of primitives is stored as a value whatever interface declares it, "
        + "which is why the discovery checks the element type and not only the collection");
  }

  /// <summary>
  /// The shapes it refuses, each of which must route to the opaque form instead of failing at startup.
  /// </summary>
  [Test]
  public async Task TheMappedPathRefusesTheseShapesAsync() {
    await Assert.That(_mapped<CollectionModel>()).IsNotNull();
    await Assert.That(_mapped<EnumerableModel>()).IsNotNull();
    await Assert.That(_mapped<ReadOnlyListModel>()).IsNotNull();
    await Assert.That(_mapped<ReadOnlyCollectionModel>()).IsNotNull();
    await Assert.That(_mapped<UnconstructibleElementModel>()).IsNotNull()
      .Because("a collection cannot be bound to a constructor parameter, and a positional record "
        + "declares no other constructor, so the element cannot be constructed at all");
  }

  /// <summary>
  /// The opaque form takes every shape the mapped path refuses, which is what makes the routing a fix.
  /// </summary>
  /// <remarks>
  /// Without this the routing would only be a different way to fail. The serializer handles positional
  /// records and read-only collections without complaint, which is how such documents round-trip
  /// today.
  /// </remarks>
  [Test]
  public async Task TheOpaqueFormTakesWhatTheMappedPathRefusesAsync() {
    await Assert.That(_opaque<ReadOnlyListModel>()).IsNull();
    await Assert.That(_opaque<UnconstructibleElementModel>()).IsNull()
      .Because("the whole document is one value the serializer owns, so the shape inside it stops "
        + "being Entity Framework's problem");
  }

  /// <summary>
  /// The mapped path maps a recursive type one level deep and no further, which is why the discovery routes a recursive
  /// model to the opaque form (#2112).
  /// </summary>
  /// <remarks>
  /// <para>
  /// The model builds without a word: the first <c>Children</c> under <c>Skeleton</c> is mapped, and the
  /// <c>Children</c> of that element is not, so every level below it is dropped on write and read back as null. Nothing
  /// fails at model build, save or query, which is what makes it a silent loss rather than a startup failure.
  /// </para>
  /// <para>
  /// If a future Entity Framework maps the recursion all the way down, this fails, and the routing in
  /// <c>MappedPathDiscovery</c> is re-measured: an opaque recursive model then costs indexing it no longer needs to.
  /// </para>
  /// </remarks>
  [Test]
  public async Task TheMappedPathMapsARecursiveTypeOneLevelDeepAsync() {
    await Assert.That(_mapped<RecursiveModel>()).IsNull()
      .Because("the model builds, so nothing at startup says anything is wrong");

    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    await using var context = new MappedContext<RecursiveModel>(new DbContextOptionsBuilder<MappedContext<RecursiveModel>>()
      .UseNpgsql("Host=localhost;Database=probe;Username=u;Password=p").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    var data = context.Model.FindEntityType(typeof(PerspectiveRow<RecursiveModel>))!.FindComplexProperty("Data")!;
    var skeleton = data.ComplexType.FindComplexProperty("Skeleton")!;
    var children = skeleton.ComplexType.FindComplexProperty("Children");

    await Assert.That(children).IsNotNull().Because("the first level of the self-reference is mapped");
    await Assert.That(children!.ComplexType.FindComplexProperty("Children")).IsNull()
      .Because("the level below it is not mapped at all, so it is never written and reads back as null");
  }

  /// <summary>
  /// A recursion through a single nested object rather than a collection is mapped one level deep too, which is why
  /// the discovery routes every cycle, not only a collection, to the opaque form (#2112).
  /// </summary>
  [Test]
  public async Task TheMappedPathMapsARecursiveObjectOneLevelDeepAsync() {
    await Assert.That(_mapped<ChainModel>()).IsNull();

    // EF Core fails the 21st provider a process builds; ignore it so this result never depends on what shares the shard (#2748).
    await using var context = new MappedContext<ChainModel>(new DbContextOptionsBuilder<MappedContext<ChainModel>>()
      .UseNpgsql("Host=localhost;Database=probe;Username=u;Password=p").ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning)).Options);
    var data = context.Model.FindEntityType(typeof(PerspectiveRow<ChainModel>))!.FindComplexProperty("Data")!;
    var head = data.ComplexType.FindComplexProperty("Head")!;
    var next = head.ComplexType.FindComplexProperty("Next");

    await Assert.That(next).IsNotNull();
    await Assert.That(next!.ComplexType.FindComplexProperty("Next")).IsNull();
  }
}
