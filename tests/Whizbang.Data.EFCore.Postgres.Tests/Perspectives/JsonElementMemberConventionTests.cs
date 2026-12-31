// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.Functions;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// Which <see cref="JsonElement"/> members get the JSON reader/writer (#3210): those inside a document, in a context with
/// the Whizbang options extension and in one without it, and never one the author configured or one with a column of its own.
/// </summary>
/// <docs>fundamentals/perspectives/dictionary-members</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/JsonElementMemberConvention.cs</code-under-test>
[Category("Shard2")]
public class JsonElementMemberConventionTests {
  private const string OFFLINE = "Host=localhost;Database=probe;Username=u;Password=p";

  /// <summary>A complex type that is spread over columns rather than stored as a document.</summary>
  public class ColumnsHolder {
    public JsonElement Raw { get; set; }
  }

  public class MixedRow {
    public Guid Id { get; set; }
    public JsonElement Column { get; set; }
    public ColumnsHolder Holder { get; set; } = new();
  }

  private static void _configure(ModelBuilder modelBuilder) =>
    modelBuilder.Entity<PerspectiveRow<JsonElementMemberModel>>(entity => {
      entity.ToTable("wh_per_json_convention");
      entity.HasKey(e => e.Id);
      entity.ComplexProperty(e => e.Data, d => {
        d.ToJson("data");
        d.ComplexProperty(m => m.Section).Property(s => s.Settings).HasConversion(
          value => value.ToString(), text => JsonElement.Parse(text!, default));
      });
      entity.Ignore(e => e.Metadata);
      entity.Ignore(e => e.Scope);
    });

  /// <summary>The generated configuration's call, with no options extension.</summary>
  private sealed class PlainDbContext(DbContextOptions<PlainDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      _configure(modelBuilder);
      JsonElementMemberConvention.Apply(modelBuilder);
    }
  }

  /// <summary>The options extension's convention, with no call.</summary>
  private sealed class ExtensionDbContext(DbContextOptions<ExtensionDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) => _configure(modelBuilder);
  }

  private sealed class MixedDbContext(DbContextOptions<MixedDbContext> options) : DbContext(options) {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<MixedRow>().ComplexProperty(e => e.Holder);
      JsonElementMemberConvention.Apply(modelBuilder);
    }
  }

  private static DbContextOptions<T> _options<T>(bool withExtension) where T : DbContext => new DbContextOptionsBuilder<T>()
    .UseNpgsql(OFFLINE, npgsql => {
      if (withExtension) {
        npgsql.UseWhizbangFunctions();
      }
    })
    .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning))
    .Options;

  private static async Task _assertMappedAsync(IModel model) {
    var data = model.FindEntityType(typeof(PerspectiveRow<JsonElementMemberModel>))!.FindComplexProperty("Data")!.ComplexType;

    await Assert.That(data.FindProperty("Payload")!.GetJsonValueReaderWriter()).IsSameReferenceAs(JsonElementMemberReaderWriter.Instance);
    await Assert.That(((JsonElement)data.FindProperty("Payload")!.Sentinel!).ValueKind).IsEqualTo(JsonValueKind.Object);
    await Assert.That(data.FindProperty("Extra")!.GetJsonValueReaderWriter()).IsSameReferenceAs(JsonElementMemberReaderWriter.Instance);
    await Assert.That(data.FindProperty("Extra")!.Sentinel).IsNull();
    await Assert.That(data.FindComplexProperty("Cells")!.ComplexType.FindProperty("Value")!.GetJsonValueReaderWriter())
      .IsSameReferenceAs(JsonElementMemberReaderWriter.Instance);
    await Assert.That(data.FindComplexProperty("Section")!.ComplexType.FindProperty("Settings")!.GetJsonValueReaderWriter()).IsNull()
      .Because("the author converted it, and a conversion stores what it says");
  }

  [Test]
  public async Task WithoutTheOptionsExtension_EveryMemberInTheDocumentIsMappedAsync() {
    await using var context = new PlainDbContext(_options<PlainDbContext>(withExtension: false));

    await _assertMappedAsync(context.Model);
  }

  [Test]
  public async Task WithTheOptionsExtensionAlone_EveryMemberInTheDocumentIsMappedAsync() {
    await using var context = new ExtensionDbContext(_options<ExtensionDbContext>(withExtension: true));

    await _assertMappedAsync(context.Model);
  }

  [Test]
  public async Task AMemberWithAColumnOfItsOwn_KeepsTheProvidersMappingAsync() {
    await using var context = new MixedDbContext(_options<MixedDbContext>(withExtension: false));
    var row = context.Model.FindEntityType(typeof(MixedRow))!;
    var holder = row.FindComplexProperty("Holder")!.ComplexType;

    await Assert.That(row.FindProperty("Column")!.GetJsonValueReaderWriter()).IsNull();
    await Assert.That(holder.FindProperty("Raw")!.GetJsonValueReaderWriter()).IsNull();
  }

  [Test]
  public async Task TheReaderWriter_IsBuiltAsItsOneInstanceAsync() {
#pragma warning disable EF9100 // Experimental in Entity Framework, and what it builds a mapping's reader/writer from.
    var built = Expression.Lambda<Func<object>>(JsonElementMemberReaderWriter.Instance.ConstructorExpression).Compile()();
#pragma warning restore EF9100

    await Assert.That(built).IsSameReferenceAs(JsonElementMemberReaderWriter.Instance);
  }

  [Test]
  public async Task ANullArgument_IsRefusedAsync() {
    await Assert.That(() => JsonElementMemberConvention.Apply(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new JsonElementMemberConvention().ProcessModelFinalizing(null!, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new JsonElementMemberConventionSetPlugin().ModifyConventions(null!)).Throws<ArgumentNullException>();
  }
}
