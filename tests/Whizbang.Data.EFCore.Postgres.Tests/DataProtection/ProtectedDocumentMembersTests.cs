// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.DataProtection;

/// <summary>
/// Unit tests of <see cref="ProtectedDocumentMembers"/> and <see cref="ProtectedJsonValueReaderWriter"/> (#2918): which
/// protected members a document may map, the reader each stored type gets, that Entity Framework never writes one, and
/// that a lens context names the service's keys only when its services register them. No database: building a model
/// opens no connection.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/ProtectedDocumentMembers.cs</code-under-test>
[Category("Shard4")]
public class ProtectedDocumentMembersTests {
  public sealed class PromotedModel {
    public Guid OwnerId { get; set; }
    public string? Email { get; set; }
  }

  public sealed class ListModel {
    public Guid OwnerId { get; set; }
    public List<string> Aliases { get; set; } = [];
  }

  public sealed class MappedModel {
    public Guid OwnerId { get; set; }
    public string? Email { get; set; }
    public int? Score { get; set; }
  }

  static ProtectedDocumentMembersTests() {
    ProtectedTypes.Register(typeof(PromotedModel), static p => [((PromotedModel)p).OwnerId], ["OwnerId"],
      [new ProtectedMember("Email", DataClass.PersonalData, null, 0)]);
    ProtectedTypes.Register(typeof(ListModel), static p => [((ListModel)p).OwnerId], ["OwnerId"],
      [new ProtectedMember("Aliases", DataClass.PersonalData, null, 0)]);
    ProtectedTypes.Register(typeof(MappedModel), static p => [((MappedModel)p).OwnerId], ["OwnerId"],
      [new ProtectedMember("Email", DataClass.PersonalData, null, 0), new ProtectedMember("Score", DataClass.Financial, null, 0)]);
  }

  private sealed class DocumentContext<TModel>(DbContextOptions options, Action<ComplexPropertyBuilder<TModel>>? configure = null)
      : DbContext(options) where TModel : class {
    protected override void OnModelCreating(ModelBuilder modelBuilder) {
      modelBuilder.Entity<PerspectiveRow<TModel>>(entity => {
        entity.ToTable("documents");
        entity.HasKey(e => e.Id);
        entity.ComplexProperty(e => e.Data, d => {
          d.ToJson("data");
          configure?.Invoke(d);
        });
        entity.ComplexProperty(e => e.Metadata, m => m.ToJson("metadata"));
        entity.ComplexProperty(e => e.Scope, s => {
          s.ToJson("scope");
          s.ComplexCollection(p => p.Extensions, ex => ex.HasJsonPropertyName("ex"));
        });
      });
      ProtectedDocumentMembers.Apply(modelBuilder);
    }
  }

  private static DbContextOptions _options(IServiceProvider? services = null) {
    var builder = new DbContextOptionsBuilder()
      .UseNpgsql("Host=localhost;Database=never_opened")
      .ConfigureWarnings(w => w.Ignore(CoreEventId.ManyServiceProvidersCreatedWarning));
    if (services is not null) {
      builder.UseApplicationServiceProvider(services);
    }
    return builder.Options;
  }

  [Test]
  public async Task AMappedProtectedMember_GetsTheProtectedReaderForItsStoredTypeAsync() {
    await using var context = new DocumentContext<MappedModel>(_options());

    var document = context.Model.FindEntityType(typeof(PerspectiveRow<MappedModel>))!.FindComplexProperty("Data")!.ComplexType;

    await Assert.That(document.FindProperty("Email")!.GetJsonValueReaderWriter()).IsSameReferenceAs(ProtectedJsonValueReaderWriter<string>.Instance);
    await Assert.That(document.FindProperty("Score")!.GetJsonValueReaderWriter()).IsSameReferenceAs(ProtectedJsonValueReaderWriter<int>.Instance)
      .Because("an optional value type is read as its underlying type");
  }

  [Test]
  public async Task AProtectedMemberTheDocumentDoesNotMap_IsRefused_NamingItAsync() {
    await using var context = new DocumentContext<PromotedModel>(_options(), d => d.Ignore(m => m.Email));

    await Assert.That(() => context.Model).Throws<ProtectedDataException>()
      .WithMessageContaining("PromotedModel.Email").And.WithMessageContaining("[PhysicalField]");
  }

  [Test]
  public async Task AProtectedMemberOfAnUnsupportedType_IsRefused_NamingItAsync() {
    await using var context = new DocumentContext<ListModel>(_options());

    await Assert.That(() => context.Model).Throws<ProtectedDataException>()
      .WithMessageContaining("ListModel.Aliases").And.WithMessageContaining("not supported");
  }

  [Test]
  public async Task TheReader_NeverWrites_AndRebuildsItselfFromItsConstructorExpressionAsync() {
    var reader = ProtectedJsonValueReaderWriter<string>.Instance;
    await using var stream = new MemoryStream();
    await using var writer = new Utf8JsonWriter(stream);

    await Assert.That(() => reader.ToJsonTyped(writer, "ada@example.com")).Throws<ProtectedDataException>();
#pragma warning disable EF9100 // the expression Entity Framework rebuilds the reader from is what is under test
    var rebuilt = Expression.Lambda<Func<ProtectedJsonValueReaderWriter<string>>>(reader.ConstructorExpression).Compile()();
#pragma warning restore EF9100
    await Assert.That(rebuilt).IsSameReferenceAs(reader);
    await Assert.That(stream.Length).IsEqualTo(0);
  }

  [Test]
  [Arguments(typeof(DateTime))]
  [Arguments(typeof(Uri))]
  public async Task AStoredTypeWithNoReader_HasNoneAsync(Type stored) {
    await Assert.That(ProtectedJsonValueReaderWriter.TypeFor(stored)).IsNull();
  }

  [Test]
  public async Task ALensContext_NamesItsServicesKeys_OnlyWhenTheyRegisterThemAsync() {
    var leases = new ProtectedPayloadLeases(null, new AesGcmFieldCipher());
    await using var withLeases = new ServiceCollection().AddSingleton(leases).BuildServiceProvider();
    await using var withoutLeases = new ServiceCollection().BuildServiceProvider();

    var named = await Task.Run(async () => {
      await using var none = new DocumentContext<MappedModel>(_options());
      await using var empty = new DocumentContext<MappedModel>(_options(withoutLeases));
      await using var keyed = new DocumentContext<MappedModel>(_options(withLeases));
      ProtectedDocumentMembers.UseKeysOf(none);
      var afterNone = ProtectedDocuments.Current;
      ProtectedDocumentMembers.UseKeysOf(empty);
      var afterEmpty = ProtectedDocuments.Current;
      ProtectedDocumentMembers.UseKeysOf(keyed);
      return (afterNone, afterEmpty, afterKeyed: ProtectedDocuments.Current);
    });

    await Assert.That(named.afterNone).IsNull();
    await Assert.That(named.afterEmpty).IsNull();
    await Assert.That(named.afterKeyed).IsSameReferenceAs(leases);
  }

  [Test]
  public async Task EveryDateAndTimeKind_IsReadAsItsOwnTypeAsync() {
    await Assert.That(ProtectedJsonValueReaderWriter.TypeFor(StoredTemporalKind.Instant)).IsEqualTo(typeof(ProtectedJsonValueReaderWriter<DateTime>));
    await Assert.That(ProtectedJsonValueReaderWriter.TypeFor(StoredTemporalKind.OffsetInstant)).IsEqualTo(typeof(ProtectedJsonValueReaderWriter<DateTimeOffset>));
    await Assert.That(ProtectedJsonValueReaderWriter.TypeFor(StoredTemporalKind.Day)).IsEqualTo(typeof(ProtectedJsonValueReaderWriter<DateOnly>));
    await Assert.That(ProtectedJsonValueReaderWriter.TypeFor(StoredTemporalKind.TimeOfDay)).IsEqualTo(typeof(ProtectedJsonValueReaderWriter<TimeOnly>));
    await Assert.That(ProtectedJsonValueReaderWriter.TypeFor(StoredTemporalKind.Duration)).IsEqualTo(typeof(ProtectedJsonValueReaderWriter<TimeSpan>));
  }
}
