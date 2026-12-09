// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// A member's contact card, for the erasure cascade (#2980): the slices a scoped erasure separates (personal data, a
/// marketing consent, financial data), stored as plaintext so the cascade must rebuild it redacted.
/// </summary>
public sealed record ContactCardModel {
  /// <summary>The member, and the subject.</summary>
  [StreamId, DataSubjectId]
  public Guid MemberId { get; init; }

  /// <summary>Personal data, stored as plaintext: queryable, and erased by a rebuild.</summary>
  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)]
  public string? Email { get; init; }

  /// <summary>A marketing consent's data, stored as plaintext.</summary>
  [Protected(DataClass.PersonalData, purpose: "Marketing", Storage = ProtectedStorage.Plaintext)]
  public string? Interests { get; init; }

  /// <summary>Financial data, kept for a retention obligation after a personal-data erasure.</summary>
  [Protected(DataClass.Financial, Storage = ProtectedStorage.Plaintext)]
  public string? Iban { get; init; }

  /// <summary>Not protected.</summary>
  public string Region { get; init; } = "";
}

/// <summary>A member's directory entry: a sealed, hashed lookup, so the cascade clears its hash and rewrites nothing else.</summary>
public sealed record DirectoryEntryModel {
  /// <summary>The member, and the subject.</summary>
  [StreamId, DataSubjectId]
  public Guid MemberId { get; init; }

  /// <summary>Sealed, with a keyed hash for equality lookups.</summary>
  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Ciphertext, Indexed = true)]
  public string? Phone { get; init; }

  /// <summary>Not protected.</summary>
  public string Region { get; init; } = "";
}

/// <summary>A member registered. Protected per slice, so the event store holds no plaintext.</summary>
public sealed record MemberRegistered : IEvent {
  /// <summary>The member, and the subject.</summary>
  [StreamId, DataSubjectId]
  public required Guid MemberId { get; init; }

  /// <summary>Personal data.</summary>
  [Protected(DataClass.PersonalData)]
  public string? Email { get; init; }

  /// <summary>A marketing consent's data.</summary>
  [Protected(DataClass.PersonalData, purpose: "Marketing")]
  public string? Interests { get; init; }

  /// <summary>Financial data.</summary>
  [Protected(DataClass.Financial)]
  public string? Iban { get; init; }

  /// <summary>Personal data.</summary>
  [Protected(DataClass.PersonalData)]
  public string? Phone { get; init; }

  /// <summary>Not protected.</summary>
  public string Region { get; init; } = "";
}

/// <summary>Projects a registration into the contact card.</summary>
public sealed class ContactCardPerspective : IPerspectiveFor<ContactCardModel, MemberRegistered> {
  /// <inheritdoc />
  public ContactCardModel Apply(ContactCardModel currentData, MemberRegistered @event) => new() {
    MemberId = @event.MemberId,
    Email = @event.Email,
    Interests = @event.Interests,
    Iban = @event.Iban,
    Region = @event.Region,
  };
}

/// <summary>Projects a registration into the directory entry.</summary>
public sealed class DirectoryEntryPerspective : IPerspectiveFor<DirectoryEntryModel, MemberRegistered> {
  /// <inheritdoc />
  public DirectoryEntryModel Apply(DirectoryEntryModel currentData, MemberRegistered @event) => new() {
    MemberId = @event.MemberId,
    Phone = @event.Phone,
    Region = @event.Region,
  };
}
