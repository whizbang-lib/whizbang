// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Data.EFCore.Postgres.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.Perspectives;

/// <summary>
/// The converted scope column (dotnet/efcore#40026, #3297) is written with every key the complex-property mapping
/// writes, nulls and false included, so a containment test and an older instance see the same document either way.
/// </summary>
/// <remarks>
/// The keys are checked against the serializer's own metadata for the scope, an independent fact: a member added to
/// <see cref="PerspectiveScope"/> and not to the writer fails here. That the complex mapping writes the same keys is
/// checked against a database in <c>PerspectiveScopeStorageRoundTripTests</c>.
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres/Perspectives/PerspectiveScopeStorage.cs</code-under-test>
[Category("Shard1")]
public class PerspectiveScopeStorageTests {
  private static string[] _serializerKeys(Type type) =>
    [.. PerspectiveDocumentSerialization.Options.GetTypeInfo(type).Properties.Select(p => p.Name).Order(StringComparer.Ordinal)];

  private static string[] _keysOf(JsonElement element) =>
    [.. element.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal)];

  /// <summary>An empty scope still writes every key, as the complex mapping does: nulls, empty arrays and false.</summary>
  [Test]
  public async Task Write_EmptyScope_WritesEveryKeyTheSerializerKnowsAsync() {
    using var document = JsonDocument.Parse(PerspectiveScopeStorage.Write(new PerspectiveScope()));
    var root = document.RootElement;

    await Assert.That(_keysOf(root)).IsEquivalentTo(_serializerKeys(typeof(PerspectiveScope)));
    await Assert.That(root.GetProperty("t").ValueKind).IsEqualTo(JsonValueKind.Null);
    await Assert.That(root.GetProperty("c").ValueKind).IsEqualTo(JsonValueKind.Null);
    await Assert.That(root.GetProperty("u").ValueKind).IsEqualTo(JsonValueKind.Null);
    await Assert.That(root.GetProperty("o").ValueKind).IsEqualTo(JsonValueKind.Null);
    await Assert.That(root.GetProperty("ap").GetArrayLength()).IsEqualTo(0);
    await Assert.That(root.GetProperty("ex").GetArrayLength()).IsEqualTo(0);
    await Assert.That(root.GetProperty("sys").GetBoolean()).IsFalse();
    await Assert.That(root.GetProperty("dec").GetBoolean()).IsFalse();
  }

  /// <summary>Every member's value is written under its stored key, an extension's null value included.</summary>
  [Test]
  public async Task Write_PopulatedScope_WritesEachValueUnderItsKeyAsync() {
    var scope = new PerspectiveScope {
      TenantId = "tenant-a",
      CustomerId = "customer-a",
      UserId = "user-a",
      OrganizationId = "org-a",
      AllowedPrincipals = ["user:user-a", "group:group-a"],
      IsSystem = true,
      IsDeclaredUnscoped = true,
      Extensions = [new ScopeExtension("region", "region-a"), new ScopeExtension("empty", null)],
    };

    using var document = JsonDocument.Parse(PerspectiveScopeStorage.Write(scope));
    var root = document.RootElement;

    await Assert.That(root.GetProperty("t").GetString()).IsEqualTo("tenant-a");
    await Assert.That(root.GetProperty("c").GetString()).IsEqualTo("customer-a");
    await Assert.That(root.GetProperty("u").GetString()).IsEqualTo("user-a");
    await Assert.That(root.GetProperty("o").GetString()).IsEqualTo("org-a");
    await Assert.That(root.GetProperty("ap").EnumerateArray().Select(e => e.GetString() ?? string.Empty))
      .IsEquivalentTo(["user:user-a", "group:group-a"]);
    await Assert.That(root.GetProperty("sys").GetBoolean()).IsTrue();
    await Assert.That(root.GetProperty("dec").GetBoolean()).IsTrue();

    var extensions = root.GetProperty("ex").EnumerateArray().ToArray();
    await Assert.That(extensions.Length).IsEqualTo(2);
    await Assert.That(_keysOf(extensions[0])).IsEquivalentTo(_serializerKeys(typeof(ScopeExtension)));
    await Assert.That(extensions[0].GetProperty("k").GetString()).IsEqualTo("region");
    await Assert.That(extensions[0].GetProperty("v").GetString()).IsEqualTo("region-a");
    await Assert.That(_keysOf(extensions[1])).IsEquivalentTo(_serializerKeys(typeof(ScopeExtension)));
    await Assert.That(extensions[1].GetProperty("v").ValueKind).IsEqualTo(JsonValueKind.Null);
  }

  /// <summary>A scope whose collections were set to null writes them as empty arrays, as a fresh scope holds them.</summary>
  [Test]
  public async Task Write_NullCollections_WritesEmptyArraysAsync() {
    var scope = new PerspectiveScope { AllowedPrincipals = null!, Extensions = null! };

    using var document = JsonDocument.Parse(PerspectiveScopeStorage.Write(scope));

    await Assert.That(document.RootElement.GetProperty("ap").GetArrayLength()).IsEqualTo(0);
    await Assert.That(document.RootElement.GetProperty("ex").GetArrayLength()).IsEqualTo(0);
  }

  /// <summary>What the converter writes, it reads back.</summary>
  [Test]
  public async Task Converter_RoundTripsAScopeAsync() {
    var converter = PerspectiveScopeStorage.Converter();
    var scope = new PerspectiveScope {
      TenantId = "tenant-a",
      UserId = "user-a",
      AllowedPrincipals = ["user:user-a"],
      IsSystem = true,
      Extensions = [new ScopeExtension("region", "region-a")],
    };

    var read = (PerspectiveScope)converter.ConvertFromProvider(converter.ConvertToProvider(scope))!;

    await Assert.That(read.TenantId).IsEqualTo("tenant-a");
    await Assert.That(read.UserId).IsEqualTo("user-a");
    await Assert.That(read.CustomerId).IsNull();
    await Assert.That(read.AllowedPrincipals).IsEquivalentTo(["user:user-a"]);
    await Assert.That(read.IsSystem).IsTrue();
    await Assert.That(read.Extensions.Single().Key).IsEqualTo("region");
    await Assert.That(read.Extensions.Single().Value).IsEqualTo("region-a");
  }

  /// <summary>A scope another writer stored without its null and default keys reads as the same scope.</summary>
  [Test]
  public async Task Read_AScopeWithoutItsNullKeys_ReadsTheMissingMembersAsDefaultsAsync() {
    var read = PerspectiveScopeStorage.Read("""{"t": "tenant-a", "ap": [], "ex": [{"k": "region"}]}""");

    await Assert.That(read.TenantId).IsEqualTo("tenant-a");
    await Assert.That(read.UserId).IsNull();
    await Assert.That(read.IsDeclaredUnscoped).IsFalse();
    await Assert.That(read.Extensions.Single().Key).IsEqualTo("region");
    await Assert.That(read.Extensions.Single().Value).IsNull();
  }

  /// <summary>Two scopes compare by the document they store; null equals only null.</summary>
  [Test]
  public async Task AreEqual_ComparesTheStoredDocumentsAsync() {
    var scope = new PerspectiveScope { TenantId = "tenant-a" };

    await Assert.That(PerspectiveScopeStorage.AreEqual(scope, scope)).IsTrue();
    await Assert.That(PerspectiveScopeStorage.AreEqual(null, null)).IsTrue();
    await Assert.That(PerspectiveScopeStorage.AreEqual(scope, new PerspectiveScope { TenantId = "tenant-a" })).IsTrue();
    await Assert.That(PerspectiveScopeStorage.AreEqual(scope, new PerspectiveScope { TenantId = "tenant-b" })).IsFalse();
    await Assert.That(PerspectiveScopeStorage.AreEqual(scope, null)).IsFalse();
    await Assert.That(PerspectiveScopeStorage.AreEqual(null, scope)).IsFalse();
  }

  /// <summary>Equal documents hash alike, and null hashes to zero.</summary>
  [Test]
  public async Task HashOf_HashesTheStoredDocumentAsync() {
    await Assert.That(PerspectiveScopeStorage.HashOf(new PerspectiveScope { TenantId = "tenant-a" }))
      .IsEqualTo(PerspectiveScopeStorage.HashOf(new PerspectiveScope { TenantId = "tenant-a" }));
    await Assert.That(PerspectiveScopeStorage.HashOf(null)).IsEqualTo(0);
  }

  /// <summary>A snapshot is a copy, so a change made in place afterwards is seen as a change.</summary>
  [Test]
  public async Task Comparer_SnapshotIsACopy_SoAnInPlaceChangeIsDetectedAsync() {
    var comparer = PerspectiveScopeStorage.Comparer();
    var scope = new PerspectiveScope { TenantId = "tenant-a", Extensions = [new ScopeExtension("region", "region-a")] };

    var snapshot = comparer.Snapshot(scope);
    scope.Extensions[0].Value = "region-b";

    await Assert.That(ReferenceEquals(snapshot, scope)).IsFalse();
    await Assert.That(comparer.Equals(snapshot, scope)).IsFalse();
    await Assert.That(comparer.GetHashCode(scope)).IsEqualTo(PerspectiveScopeStorage.HashOf(scope));
    await Assert.That(PerspectiveScopeStorage.Snapshot(null)).IsNull();
  }

  /// <summary>A stored JSON null is not a scope.</summary>
  [Test]
  public async Task Read_JsonNull_ThrowsAsync() {
    await Assert.That(() => PerspectiveScopeStorage.Read("null")).Throws<JsonException>();
  }
}
