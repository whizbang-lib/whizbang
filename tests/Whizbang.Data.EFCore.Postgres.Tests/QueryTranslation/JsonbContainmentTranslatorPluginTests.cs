// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.QueryTranslation;

namespace Whizbang.Data.EFCore.Postgres.Tests.QueryTranslation;

/// <summary>
/// The jsonb containment markers are translated by a context service instead of by functions in the model (#3105), and
/// behave in a query exactly as the registered functions did.
/// </summary>
/// <docs>fundamentals/perspectives/jsonb-containment</docs>
[Category("Shard1")]
[SuppressMessage("Readability", "RCS1118:Mark local variable as const",
  Justification = "The locals are captured into the expression tree on purpose: a const would be a literal, not a captured value.")]
public sealed class JsonbContainmentTranslatorPluginTests : IDisposable {
  private const string UNUSED_CONNECTION = "Host=localhost;Database=plugin;Username=u;Password=p";

  public class PluginModel {
    public string Code { get; init; } = string.Empty;
  }

  private sealed class PluginDbContext(DbContextOptions<PluginDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<PluginModel>>(entity => {
        entity.ToTable("wh_per_plugin");
        entity.HasKey(e => e.Id);
        entity.Property(e => e.Id).HasColumnName("id");
        entity.ComplexProperty(e => e.Data, d => d.ToJson("data"));
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        entity.ComplexProperty(e => e.Scope, s => {
          s.ToJson("scope");
          s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        });
        entity.Property(e => e.CreatedAt).HasColumnName("created_at").IsRequired();
        entity.Property(e => e.UpdatedAt).HasColumnName("updated_at").IsRequired();
        entity.Property(e => e.Version).HasColumnName("version").IsRequired();
      });

      modelBuilder.UseWhizbangJsonbContainment();
    }
  }

  private static readonly DbContextOptions<PluginDbContext> _options =
    new DbContextOptionsBuilder<PluginDbContext>()
      .UseNpgsql(UNUSED_CONNECTION)
      .UseWhizbangPhysicalFields()
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
      .Options;

  private readonly PluginDbContext _db = new(_options);

  /// <summary>Releases this test's context.</summary>
  public void Dispose() => _db.Dispose();

  /// <summary>
  /// A marker whose arguments are all captured values is left for the translator, not called on the client, where it
  /// throws. A function registered on the model was exempt from client evaluation, and the exemption has to survive the
  /// move to a plugin.
  /// </summary>
  [Test]
  public async Task Marker_OverCapturedValuesOnly_IsTranslatedNotEvaluatedAsync() {
    var left = "a";
    var right = "b";

    var sql = _db.Set<PerspectiveRow<PluginModel>>()
      .Where(_ => JsonbContainment.Matches(left, right))
      .ToQueryString();

    // Not a JSON member, so the translation falls back to the comparison the query expressed.
    await Assert.That(sql).Contains("@left = @right");
  }

  /// <summary>A document marker over a captured value builds the document in SQL.</summary>
  [Test]
  public async Task DocumentMarker_OverACapturedValue_BuildsTheDocumentInSqlAsync() {
    var key = "k";
    var value = "v";

    var sql = _db.Set<PerspectiveRow<PluginModel>>()
      .Select(_ => JsonbDocument.Member(key, JsonbDocument.Array(JsonbDocument.Value(value))))
      .ToQueryString();

    await Assert.That(sql).Contains("jsonb_build_object(@key, jsonb_build_array(to_jsonb(@value)))");
  }

  /// <summary>A method that is not a marker is somebody else's to translate.</summary>
  [Test]
  public async Task Translator_NonMarker_ReturnsNullAsync() {
    var translator = new JsonbContainmentTranslator(null!);

    var result = translator.Translate(
      null, typeof(string).GetMethod(nameof(string.Trim), Type.EmptyTypes)!, [], null!);

    await Assert.That(result).IsNull();
  }

  /// <summary>Anything other than a marker call is left to Entity Framework's own evaluation rules.</summary>
  [Test]
  public async Task EvaluatableFilter_NonMarkerExpressions_AreEvaluatableAsync() {
    var filter = new JsonbMarkerEvaluatableExpressionFilterPlugin();

    await Assert.That(filter.IsEvaluatableExpression(Expression.Constant(1))).IsTrue();
    await Assert.That(filter.IsEvaluatableExpression(
      Expression.Call(Expression.Constant("x"), typeof(string).GetMethod(nameof(string.Trim), Type.EmptyTypes)!)))
      .IsTrue();
  }

  /// <summary>Both switches add the extension, and it is added once.</summary>
  [Test]
  public async Task Extension_AddedByBothSwitches_IsAddedOnceAsync() {
    var options = new DbContextOptionsBuilder<PluginDbContext>()
      .UseNpgsql(UNUSED_CONNECTION, npgsql => npgsql.UseWhizbangFunctions())
      .UseWhizbangPhysicalFields()
      .Options;

    await Assert.That(options.Extensions.Count(e => e is JsonbContainmentOptionsExtension)).IsEqualTo(1);
  }

  /// <summary>The extension's identity for Entity Framework's service provider cache and its logs.</summary>
  [Test]
  public async Task ExtensionInfo_DescribesTheExtensionAsync() {
    var info = JsonbContainmentOptionsExtension.Instance.Info;
    var debug = new Dictionary<string, string>();
    info.PopulateDebugInfo(debug);
    JsonbContainmentOptionsExtension.Instance.Validate(_options);

    await Assert.That(info.IsDatabaseProvider).IsFalse();
    await Assert.That(info.LogFragment).IsEqualTo("WhizbangJsonbContainment ");
    await Assert.That(info.GetServiceProviderHashCode()).IsEqualTo(0);
    await Assert.That(info.ShouldUseSameServiceProvider(info)).IsTrue();
    await Assert.That(info.ShouldUseSameServiceProvider(
      new DbContextOptionsBuilder().UseNpgsql(UNUSED_CONNECTION).Options.Extensions.First().Info)).IsFalse();
    await Assert.That(debug["Whizbang:JsonbContainment"]).IsEqualTo("1");
  }
}
