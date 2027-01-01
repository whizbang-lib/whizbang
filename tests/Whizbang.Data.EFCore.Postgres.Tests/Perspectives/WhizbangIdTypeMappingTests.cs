// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore.Storage;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Data.EFCore.Postgres.Perspectives;
using Whizbang.Data.Postgres;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The type mapping of a strongly-typed id (#2518): a uuid scalar whose JSON is the UUID string, reading the object
/// form an earlier release stored.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/WhizbangIdTypeMapping.cs</code-under-test>
[Category("Shard1")]
public class WhizbangIdTypeMappingTests {
  private const string V4 = "3f2504e0-4f89-41d3-9a0c-0305e82c3301";

  [Test]
  public async Task RegisteredId_MapsToAUuidScalarAsync() {
    var mapping = WhizbangIdTypeMapping.For(typeof(TestOrderId));

    await Assert.That(mapping).IsNotNull();
    await Assert.That(mapping!.ClrType).IsEqualTo(typeof(TestOrderId));
    await Assert.That(mapping.StoreType).IsEqualTo(WhizbangIdTypeMapping.STORE_TYPE);
    await Assert.That(mapping.Converter!.ProviderClrType).IsEqualTo(typeof(Guid));
    await Assert.That(WhizbangIdTypeMapping.For(typeof(TestOrderId))).IsSameReferenceAs(mapping);
  }

  /// <summary>An id a query inlines as a constant renders as a quoted uuid, not as bare text the parser refuses.</summary>
  [Test]
  public async Task SqlLiteral_IsAQuotedUuidAsync() {
    var mapping = WhizbangIdTypeMapping.For(typeof(TestOrderId))!;

    await Assert.That(mapping.GenerateSqlLiteral(new TestOrderId(Guid.Parse(V4)))).IsEqualTo($"'{V4}'::uuid");
  }

  [Test]
  public async Task NotAnId_HasNoMappingAsync() {
    await Assert.That(WhizbangIdTypeMapping.For(typeof(string))).IsNull();
    await Assert.That(new WhizbangIdTypeMappingSourcePlugin().FindMapping(new RelationalTypeMappingInfo(typeof(int)))).IsNull();
  }

  [Test]
  public async Task Plugin_AnswersForARegisteredIdAsync() {
    var mapping = new WhizbangIdTypeMappingSourcePlugin().FindMapping(new RelationalTypeMappingInfo(typeof(TestOrderId)));

    await Assert.That(mapping).IsTypeOf<WhizbangIdTypeMapping>();
  }

  /// <summary>The converter loads through the unchecked constructor: a stored v4 loads on a strict id.</summary>
  [Test]
  public async Task Converter_LoadsUncheckedAndStoresTheGuidAsync() {
    var converter = WhizbangIdTypeMapping.For(typeof(TestOrderId))!.Converter!;
    var v4 = Guid.Parse(V4);

    var loaded = (TestOrderId)converter.ConvertFromProvider(v4)!;

    await Assert.That(loaded.Value).IsEqualTo(v4);
    await Assert.That(converter.ConvertToProvider(loaded)).IsEqualTo(v4);
  }

  [Test]
  public async Task JsonReaderWriter_WritesTheUuidStringAndReadsBothFormsAsync() {
    var readerWriter = WhizbangIdJsonReaderWriter<TestOrderId>.Instance;
    var id = TestOrderId.New();
    using var form = global::Whizbang.Data.Postgres.StrongIdDocumentForms.ScopeTo(uuidString: true);

    var json = readerWriter.ToJsonString(id);
    var fromString = (TestOrderId)readerWriter.FromJsonString(json);
    var fromObject = (TestOrderId)readerWriter.FromJsonString($"{{\"Value\":\"{id.Value}\"}}");
    var fromObjectWithExtra = (TestOrderId)readerWriter.FromJsonString($"{{\"Other\":1,\"Value\":\"{id.Value}\"}}");

    await Assert.That(json).IsEqualTo($"\"{id.Value}\"");
    await Assert.That(fromString).IsEqualTo(id);
    await Assert.That(fromObject).IsEqualTo(id);
    await Assert.That(fromObjectWithExtra).IsEqualTo(id);
  }

  /// <summary>Until every live instance reads the UUID string, the writer writes the object form every release reads (#2518).</summary>
  [Test]
  public async Task JsonReaderWriter_WhileTheGateIsClosed_WritesTheObjectFormAsync() {
    var readerWriter = WhizbangIdJsonReaderWriter<TestOrderId>.Instance;
    var id = TestOrderId.New();
    using var form = global::Whizbang.Data.Postgres.StrongIdDocumentForms.ScopeTo(uuidString: false);

    var json = readerWriter.ToJsonString(id);

    await Assert.That(json).IsEqualTo($"{{\"Value\":\"{id.Value}\"}}");
    await Assert.That((TestOrderId)readerWriter.FromJsonString(json)).IsEqualTo(id);
  }

  [Test]
  public async Task JsonReaderWriter_RefusesAnObjectWithoutValueOrANumberAsync() {
    var readerWriter = WhizbangIdJsonReaderWriter<TestOrderId>.Instance;

    await Assert.That(() => readerWriter.FromJsonString("{\"Other\":1}")).Throws<System.Text.Json.JsonException>();
    await Assert.That(() => readerWriter.FromJsonString("42")).Throws<System.Text.Json.JsonException>();
  }

  /// <summary>
  /// A copy Entity Framework makes of the mapping (here with a size given) is still an id's mapping: the same id type,
  /// store type and converter, rendering the same literal. A size, because EF Core 11 returns the mapping itself when
  /// nothing it is given differs (#3167), and so would never copy it.
  /// </summary>
  [Test]
  public async Task Clone_IsStillAnIdsMappingAsync() {
    var mapping = WhizbangIdTypeMapping.For(typeof(TestOrderId))!;

    var clone = mapping.WithStoreTypeAndSize(WhizbangIdTypeMapping.STORE_TYPE, size: 16);

    await Assert.That(clone).IsNotSameReferenceAs(mapping);
    await Assert.That(clone).IsTypeOf<WhizbangIdTypeMapping>();
    await Assert.That(clone.ClrType).IsEqualTo(typeof(TestOrderId));
    await Assert.That(clone.Converter).IsSameReferenceAs(mapping.Converter);
    await Assert.That(clone.GenerateSqlLiteral(new TestOrderId(Guid.Parse(V4)))).IsEqualTo($"'{V4}'::uuid");
  }

  /// <summary>An id written by hand: no generator registers its stored form.</summary>
  private readonly struct HandWrittenId : Whizbang.Core.IWhizbangId {
    public Guid ToGuid() => Guid.Empty;
    public bool IsTimeOrdered => false;
    public bool SubMillisecondPrecision => false;
    public DateTimeOffset Timestamp => DateTimeOffset.MinValue;
    public bool Equals(Whizbang.Core.IWhizbangId? other) => other is HandWrittenId;
    public int CompareTo(Whizbang.Core.IWhizbangId? other) => 0;
  }

  /// <summary>
  /// The conversions of an id whose stored form was never registered fail naming the id and why, rather than storing or
  /// loading anything.
  /// </summary>
  [Test]
  public async Task Values_OfAnIdWithoutARegisteredForm_FailNamingItAsync() {
    var loading = Assert.Throws<InvalidOperationException>(() => WhizbangIdValues<HandWrittenId>.Load(Guid.Parse(V4)));

    await Assert.That(loading.Message).Contains(nameof(HandWrittenId)).And.Contains("module initializer has not run");
  }
}
