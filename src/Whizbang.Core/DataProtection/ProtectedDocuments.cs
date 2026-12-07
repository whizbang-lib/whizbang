// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace Whizbang.Core.DataProtection;

/// <summary>
/// The keys a perspective document's protected members are sealed and opened with (#2918). The perspective pipeline (the
/// workers that apply, rebuild and snapshot models, the perspective stores and the lens queries) names the service's
/// <see cref="ProtectedPayloadLeases"/> for the flow it runs; the generated converter of each protected model member and the
/// document readers of the data packages resolve keys through it.
/// </summary>
/// <remarks>
/// <para>
/// A document is read by readers that see one value at a time (Entity Framework's document reader among them), so a sealed
/// document value names its key, (subject, class, purpose), and a reader resolves the key itself: from the entered lease
/// when it holds it, otherwise from the service's key cache. A key the store no longer holds (destroyed) reads as the
/// value's default, so the model still materializes with the value redacted.
/// </para>
/// <para>
/// Readers accept both stored forms of every protected member, sealed and plaintext, so a member whose storage changed (a
/// flipped service default, an edited attribute) reads every row already written; a rebuild rewrites the rows in the
/// new form.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#protected-projections</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedDocumentFieldConverterTests.cs</tests>
public static class ProtectedDocuments {
  private static readonly AsyncLocal<ProtectedPayloadLeases?> _leases = new();

  /// <summary>
  /// Names the leases protected document members are sealed and opened with for the rest of this flow. Called by the
  /// perspective pipeline, never by application code.
  /// </summary>
  /// <param name="leases">The service's leases.</param>
  public static void Use(ProtectedPayloadLeases leases) {
    ArgumentNullException.ThrowIfNull(leases);
  }

  /// <summary>The leases this flow names, or <see langword="null"/> outside the perspective pipeline.</summary>
  public static ProtectedPayloadLeases? Current => _leases.Value;

  /// <summary>Called by generated code before a perspective model with protected members is serialized.</summary>
  /// <param name="value">The model about to be serialized.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void EnterObject(object value) => _ = value;

  /// <summary>Called by generated code after a perspective model with protected members is serialized.</summary>
  /// <param name="value">The model just serialized.</param>
  [EditorBrowsable(EditorBrowsableState.Never)]
  public static void ExitObject(object value) => _ = value;

  /// <summary>
  /// Reads a protected document member's stored value, sealed or plaintext: the one reading rule every document reader
  /// shares.
  /// </summary>
  /// <typeparam name="T">The value's type.</typeparam>
  /// <param name="stored">The stored value.</param>
  /// <param name="info">The metadata the value itself is read with.</param>
  /// <returns>The value; the type's default when its key was destroyed.</returns>
  /// <exception cref="ProtectedDataException">A sealed value is read outside the perspective pipeline.</exception>
  public static T? Read<T>(JsonElement stored, JsonTypeInfo<T> info) {
    ArgumentNullException.ThrowIfNull(info);
    return stored.Deserialize(info);
  }

  /// <summary>Writes a protected document member's value in the storage it resolves to.</summary>
  internal static void Write<T>(Utf8JsonWriter writer, ProtectedMember member, T value, JsonTypeInfo<T> inner) {
    _ = member;
    JsonSerializer.Serialize(writer, value, inner);
  }
}
