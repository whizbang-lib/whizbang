// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Buffers;
using System.Text;
using System.Text.Json;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Whizbang.Core.Lenses;

namespace Whizbang.Data.EFCore.Postgres.Perspectives;

/// <summary>
/// A perspective row's scope stored as one converted jsonb value, written in exactly the shape Entity Framework's
/// complex-property mapping writes.
/// </summary>
/// <remarks>
/// <para>
/// upstream-workaround: dotnet/efcore#40026 (https://github.com/dotnet/efcore/issues/40026). Under native AOT, EF Core
/// throws "Model building is not supported" reading any entity that holds a JSON complex collection
/// (<c>RuntimeComplexProperty.GetCollectionAccessor</c>), and the scope's <see cref="PerspectiveScope.Extensions"/> is
/// one, so no perspective row mapped with the scope as a complex property can be read by a native executable. The
/// generated configuration maps the scope as this one converted value instead, on every build, so native and JIT
/// services store and query one shape (#3297). When every EF Core line the library supports reads a complex collection
/// natively (fixed for EF Core 12), re-evaluate mapping the scope as a complex property again
/// (<see cref="PerspectiveScopeMapping"/>): this writer keeps the stored document identical, so that is a mapping change,
/// not a data change.
/// </para>
/// <para>
/// The writer emits every key the complex mapping writes, nulls and <see langword="false"/> included, rather than what
/// the serializer's ignore conditions would keep: a row written either way is the same jsonb document, so a containment
/// test, a raw SQL reader and an instance still on the complex mapping (a rolling deploy) all see one shape. It is
/// written by hand because the serializer's metadata for the scope omits null and default members.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/Perspectives/PerspectiveScopeStorageTests.cs</tests>
public static class PerspectiveScopeStorage {
  /// <summary>The converter for the row's scope column.</summary>
  /// <returns>The converter.</returns>
  public static ValueConverter<PerspectiveScope, string> Converter() =>
    new(scope => Write(scope), stored => Read(stored));

  /// <summary>
  /// The comparer for the row's scope column: by the stored document, with a snapshot that is a copy, so a scope changed
  /// in place on a tracked row is saved, as it was under the complex mapping.
  /// </summary>
  /// <returns>The comparer.</returns>
  public static ValueComparer<PerspectiveScope> Comparer() =>
    new((left, right) => AreEqual(left, right), scope => HashOf(scope), scope => Snapshot(scope)!);

  /// <summary>Whether two scopes store the same document.</summary>
  /// <param name="left">A scope.</param>
  /// <param name="right">Another scope.</param>
  /// <returns>True when both are null or both store the same text.</returns>
  public static bool AreEqual(PerspectiveScope? left, PerspectiveScope? right) =>
    ReferenceEquals(left, right)
      || (left is not null && right is not null && string.Equals(Write(left), Write(right), StringComparison.Ordinal));

  /// <summary>A hash of the document a scope stores.</summary>
  /// <param name="scope">The scope.</param>
  /// <returns>The hash; zero for null.</returns>
  public static int HashOf(PerspectiveScope? scope) =>
    scope is null ? 0 : StringComparer.Ordinal.GetHashCode(Write(scope));

  /// <summary>A copy of a scope, through its stored document.</summary>
  /// <param name="scope">The scope.</param>
  /// <returns>The copy; null for null.</returns>
  public static PerspectiveScope? Snapshot(PerspectiveScope? scope) =>
    scope is null ? null : Read(Write(scope));

  /// <summary>Writes a scope as the complex-property mapping writes it.</summary>
  /// <param name="scope">The scope.</param>
  /// <returns>The stored text.</returns>
  public static string Write(PerspectiveScope scope) {
    ArgumentNullException.ThrowIfNull(scope);
    var buffer = new ArrayBufferWriter<byte>(256);
    using (var writer = new Utf8JsonWriter(buffer)) {
      writer.WriteStartObject();
      writer.WriteString(TENANT, scope.TenantId);
      writer.WriteString(CUSTOMER, scope.CustomerId);
      writer.WriteString(USER, scope.UserId);
      writer.WriteString(ORGANIZATION, scope.OrganizationId);
      writer.WriteStartArray(ALLOWED_PRINCIPALS);
      foreach (var principal in scope.AllowedPrincipals ?? []) {
        writer.WriteStringValue(principal);
      }
      writer.WriteEndArray();
      writer.WriteBoolean(SYSTEM, scope.IsSystem);
      writer.WriteBoolean(DECLARED_UNSCOPED, scope.IsDeclaredUnscoped);
      writer.WriteStartArray(EXTENSIONS);
      foreach (var extension in scope.Extensions ?? []) {
        writer.WriteStartObject();
        writer.WriteString(EXTENSION_KEY, extension.Key);
        writer.WriteString(EXTENSION_VALUE, extension.Value);
        writer.WriteEndObject();
      }
      writer.WriteEndArray();
      writer.WriteEndObject();
    }
    return Encoding.UTF8.GetString(buffer.WrittenSpan);
  }

  /// <summary>Reads a stored scope, whichever mapping wrote it.</summary>
  /// <param name="stored">The stored text.</param>
  /// <returns>The scope.</returns>
  public static PerspectiveScope Read(string stored) => PerspectiveDocumentSerialization.Deserialize<PerspectiveScope>(stored);

  // The stored keys, the scope's [JsonPropertyName]s. PerspectiveScopeStorageTests pins them against the serializer's
  // metadata, and PerspectiveScopeStorageRoundTripTests against what the complex mapping writes.
  private const string TENANT = "t";
  private const string CUSTOMER = "c";
  private const string USER = "u";
  private const string ORGANIZATION = "o";
  private const string ALLOWED_PRINCIPALS = "ap";
  private const string SYSTEM = "sys";
  private const string DECLARED_UNSCOPED = "dec";
  private const string EXTENSIONS = "ex";
  private const string EXTENSION_KEY = "k";
  private const string EXTENSION_VALUE = "v";
}
