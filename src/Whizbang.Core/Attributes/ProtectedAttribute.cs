// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Attributes;

/// <summary>
/// Marks a member of a message whose value is encrypted under its subject's key for (subject, class, purpose) before the
/// message is stored or sent, so the outbox, the event store and every transport copy hold ciphertext. Destroying the key
/// erases the value everywhere: a read afterwards materializes the message with the member redacted (its default value).
/// </summary>
/// <remarks>
/// <para>
/// The subject is the type's <see cref="DataSubjectIdAttribute"/> member (WHIZ149 when it has none). The attribute targets
/// a property, a field or a record's primary-constructor parameter, and the generator reads both, so a protected member is
/// never left unencrypted because the attribute landed on the parameter rather than the property.
/// </para>
/// <para>
/// The attribute applies to the members of commands, events and perspective models (WHIZ147 elsewhere). A protected value
/// is never an identifier: it cannot be a stream id or a key (WHIZ145). On a perspective model, <see cref="Storage"/> says
/// whether the projection row keeps it sealed or queryable.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// public sealed record CustomerRegistered(
///     [DataSubjectId] Guid CustomerId,
///     [Protected(DataClass.PersonalData)] string FullName,
///     [Protected(DataClass.Financial)] string TaxId,
///     [Protected(DataClass.PersonalData, purpose: "Marketing")] string? AdInterests,
///     string CountryCode) : IEvent;
/// </code>
/// </example>
/// <param name="dataClass">The classification, one of <see cref="DataClass"/> or a class of your own.</param>
/// <param name="purpose">The processing purpose that gives the member a key of its own within its class, or
/// <see langword="null"/> for the class's default key.</param>
/// <docs>fundamentals/security/subject-data-protection#declaring-protected-data</docs>
/// <tests>tests/Whizbang.Generators.Tests/ProtectedDataGeneratorTests.cs</tests>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter, AllowMultiple = false, Inherited = true)]
public sealed class ProtectedAttribute(string dataClass, string? purpose = null) : Attribute {
  /// <summary>The classification the member's key is held under.</summary>
  public string DataClass { get; } = dataClass;

  /// <summary>
  /// The processing purpose that gives the member a key of its own within its class, or <see langword="null"/> for the
  /// class's default key. Members with the same purpose share a key. Keep it a bounded label (a consent, a retention
  /// basis), never a per-record value.
  /// </summary>
  public string? Purpose { get; } = purpose;

  /// <summary>
  /// The name of the <see cref="DataSubjectIdAttribute"/> member whose subject the value belongs to, needed only when the
  /// type names more than one subject (<c>Subject = nameof(PayerId)</c>).
  /// </summary>
  public string? Subject { get; init; }

  /// <summary>
  /// How the member is stored when it is a member of a perspective model: <see cref="ProtectedStorage.Ciphertext"/>,
  /// <see cref="ProtectedStorage.Plaintext"/>, or (unset) the service's default,
  /// <c>Whizbang:DataProtection:DefaultProjectionStorage</c>. Commands and events always carry the value sealed.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#protected-projections</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedStorageTests.cs</tests>
  public ProtectedStorage Storage { get; init; }

  /// <summary>
  /// On a perspective model member stored as ciphertext: also store a keyed hash (HMAC, a key per data class and purpose,
  /// held in the key store) beside the sealed value, so an equality lookup (<c>==</c>, <c>!=</c>, or <c>Contains</c> over a
  /// list of values) finds the row. Range, prefix, sort and pattern queries stay refused. The hash lives only in the
  /// projection row, never in the event store or on the wire, and reveals which rows share a value.
  /// </summary>
  /// <docs>fundamentals/security/subject-data-protection#hashed-lookups</docs>
  /// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
  public bool Indexed { get; init; }
}
