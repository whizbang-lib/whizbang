// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.ComponentModel.DataAnnotations.Schema;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The soft-delete key of a perspective row (#3319): the record's life as it is stored in <c>deleted_id</c>, the live
/// record holding <see cref="PerspectiveLives.LiveKey"/>. It is a public settable property, because EF Core's per-member
/// property access, which native AOT needs, cannot reach a field of the generic row (dotnet/efcore#40022). The guards
/// keep #3063's two reasons: the sentinel never surfaces (hidden from IntelliSense, never serialized, never a queryable
/// row column), and a hand-configured context gains no column (not mapped by convention).
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions#soft-delete</docs>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Core/Lenses/PerspectiveRow.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveLives.cs</code-under-test>
public class PerspectiveRowStorageKeyTests {
  /// <summary>A read model for the row.</summary>
  public sealed class Model {
    /// <summary>A member, so the document is not empty.</summary>
    public string Name { get; set; } = string.Empty;
  }

  private static PropertyInfo _key() =>
    typeof(PerspectiveRow<Model>).GetProperty(PerspectiveLives.KEY_MEMBER, BindingFlags.Public | BindingFlags.Instance)
      ?? throw new InvalidOperationException(
        $"PerspectiveRow has no public instance property {PerspectiveLives.KEY_MEMBER}: EF Core's per-member property access cannot reach the key");

  private static Guid _keyOf(PerspectiveRow<Model> row) => (Guid)_key().GetValue(row)!;

  private static PerspectiveRow<Model> _row() => new() {
    Id = TrackedGuid.New(),
    Data = new Model { Name = "row" },
    Metadata = new PerspectiveMetadata { EventType = "Noted", EventId = "e1" },
    Scope = new PerspectiveScope { TenantId = "t1" },
    CreatedAt = DateTime.UnixEpoch,
    UpdatedAt = DateTime.UnixEpoch,
    Version = 1,
  };

  [Test]
  public async Task TheKey_IsAPublicProperty_WithAPublicSetterThatIsNotInitOnly_SoNativeAotCanReachItAsync() {
    var key = _key();

    await Assert.That(key.PropertyType).IsEqualTo(typeof(Guid)).Because("deleted_id is a NOT NULL uuid key column");
    await Assert.That(key.SetMethod is { IsPublic: true }).IsTrue()
      .Because("the precompiled materializer assigns the key through its setter");
    await Assert.That(key.SetMethod!.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit))).IsFalse()
      .Because("the precompiled materializer assigns outside an object initializer, which an init setter refuses (CS8852)");
  }

  [Test]
  public async Task TheKeyName_SaysItIsStorageOnlyAsync() =>
    await Assert.That(PerspectiveLives.KEY_MEMBER).StartsWith("StorageOnly")
      .Because("a consumer who meets the member anyway reads from its name that it is not part of the row's surface");

  [Test]
  public async Task TheKey_IsHiddenFromIntelliSenseAsync() {
    var browsable = _key().GetCustomAttribute<EditorBrowsableAttribute>();

    await Assert.That(browsable?.State).IsEqualTo(EditorBrowsableState.Never)
      .Because("application code reads DeletedId, DeletedAt and IsDeleted; the key is for the drivers");
  }

  [Test]
  public async Task TheKey_IsNotMappedByConvention_SoAHandConfiguredContextGainsNoColumnAsync() =>
    await Assert.That(_key().IsDefined(typeof(NotMappedAttribute), inherit: false)).IsTrue()
      .Because("only the generated configuration maps the key as deleted_id; a hand-configured context's table has no such column");

  [Test]
  public async Task TheKey_IsAlwaysIgnoredBySystemTextJsonAsync() {
    var ignore = _key().GetCustomAttribute<JsonIgnoreAttribute>();

    await Assert.That(ignore?.Condition).IsEqualTo(JsonIgnoreCondition.Always)
      .Because("the sentinel never surfaces in any serialized row, source-generated or not");
  }

  [Test]
  public async Task ANewRow_IsTheLiveRecord_ItsKeyIsTheSentinelAsync() {
    var row = _row();

    await Assert.That(_keyOf(row)).IsEqualTo(PerspectiveLives.LiveKey);
    await Assert.That(row.DeletedId).IsNull();
    await Assert.That(row.IsDeleted).IsFalse();
  }

  [Test]
  public async Task DeletedId_AndTheKey_AreOneValue_TheSentinelShownAsNoDeletedIdAsync() {
    var deleting = (Guid)TrackedGuid.New();
    var row = _row();

    row.DeletedId = deleting;
    await Assert.That(_keyOf(row)).IsEqualTo(deleting).Because("DeletedId writes the stored key");

    row.DeletedId = null;
    await Assert.That(_keyOf(row)).IsEqualTo(PerspectiveLives.LiveKey).Because("the live record stores the sentinel");

    _key().SetValue(row, deleting);
    await Assert.That(row.DeletedId).IsEqualTo(deleting).Because("a materialized deleted record reads back its deleting event");
    await Assert.That(row.IsDeleted).IsTrue();

    _key().SetValue(row, PerspectiveLives.LiveKey);
    await Assert.That(row.DeletedId).IsNull().Because("a materialized live record shows no deleted id, never the sentinel");
    await Assert.That(row.IsDeleted).IsFalse();
  }

  [Test]
  public async Task ASerializedLiveRow_NamesNoKey_AndCarriesNoSentinelAsync() {
    var json = JsonSerializer.Serialize(_row(), StorageKeyJsonContext.Default.PerspectiveRowModel);

    await Assert.That(json).DoesNotContain(PerspectiveLives.KEY_MEMBER, StringComparison.OrdinalIgnoreCase)
      .Because("the storage key is never written");
    await Assert.That(json).DoesNotContain(PerspectiveLives.LiveKey.ToString())
      .Because("the sentinel never surfaces; a live record's DeletedId is null");
    await Assert.That(json).Contains("\"DeletedId\":null").Because("the public surface is unchanged");
  }

  [Test]
  public async Task ASerializedDeletedRow_CarriesTheDeletingEventOnce_AsDeletedIdAsync() {
    var deleting = (Guid)TrackedGuid.New();
    var row = _row();
    row.DeletedId = deleting;
    row.DeletedAt = new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero);

    var json = JsonSerializer.Serialize(row, StorageKeyJsonContext.Default.PerspectiveRowModel);

    await Assert.That(json).DoesNotContain(PerspectiveLives.KEY_MEMBER, StringComparison.OrdinalIgnoreCase);
    await Assert.That(json.Split(deleting.ToString()).Length - 1).IsEqualTo(1)
      .Because("the deleting event's id appears once, as DeletedId, never again under the storage key");
    await Assert.That(json).Contains("\"IsDeleted\":true");
  }

  [Test]
  public async Task ADeserializedRow_IgnoresAForgedKey_AndReadsDeletedIdAsBeforeAsync() {
    var forged = (Guid)TrackedGuid.New();
    var deleting = (Guid)TrackedGuid.New();

    var live = JsonSerializer.Deserialize(
      $$"""{"Id":"{{TrackedGuid.New().Value}}","{{PerspectiveLives.KEY_MEMBER}}":"{{forged}}","Version":1}""",
      StorageKeyJsonContext.Default.PerspectiveRowModel)!;
    var deleted = JsonSerializer.Deserialize(
      $$"""{"Id":"{{TrackedGuid.New().Value}}","DeletedId":"{{deleting}}","Version":1}""",
      StorageKeyJsonContext.Default.PerspectiveRowModel)!;

    await Assert.That(live.DeletedId).IsNull().Because("the key is never read from JSON, so a payload cannot set a record's life");
    await Assert.That(live.IsDeleted).IsFalse();
    await Assert.That(deleted.DeletedId).IsEqualTo(deleting).Because("DeletedId round-trips exactly as before");
    await Assert.That(_keyOf(deleted)).IsEqualTo(deleting);
  }

  [Test]
  public async Task TheKey_IsNoQueryableColumnOfTheRow_ForWhizbangsSqlEngineAsync() =>
    await Assert.That(PerspectiveRowMembers.ColumnOf(PerspectiveLives.KEY_MEMBER)).IsNull()
      .Because("a filter or sort naming the key is untranslatable, so the GraphQL SQL engine never reads or orders by the sentinel");
}

/// <summary>A source-generated context for the row, as a consumer's or the framework's would be.</summary>
[JsonSerializable(typeof(PerspectiveRow<PerspectiveRowStorageKeyTests.Model>), TypeInfoPropertyName = "PerspectiveRowModel")]
internal sealed partial class StorageKeyJsonContext : JsonSerializerContext;
