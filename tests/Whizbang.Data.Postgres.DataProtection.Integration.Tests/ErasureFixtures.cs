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

/// <summary>
/// A membership card, keyed by the card's stream, whose holder is the data subject (#2980): the read model names its own
/// subject, which no event of its stream names, so only the row's recorded subjects find it when the holder is erased.
/// </summary>
public sealed record MembershipCardModel {
  /// <summary>The card: the stream the row is keyed by.</summary>
  [StreamId]
  public Guid CardId { get; init; }

  /// <summary>The holder, and the subject the card's protected members belong to.</summary>
  [DataSubjectId]
  public Guid HolderId { get; init; }

  /// <summary>The holder's email, stored as plaintext.</summary>
  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)]
  public string? HolderEmail { get; init; }

  /// <summary>Not protected.</summary>
  public string Tier { get; init; } = "";
}

/// <summary>A card was issued. The card is the event's subject; the holder is named, not protected.</summary>
public sealed record CardIssued : IEvent {
  /// <summary>The card, and the event's subject.</summary>
  [StreamId, DataSubjectId]
  public required Guid CardId { get; init; }

  /// <summary>The holder.</summary>
  public Guid HolderId { get; init; }

  /// <summary>The holder's email, sealed under the card's key.</summary>
  [Protected(DataClass.PersonalData)]
  public string? HolderEmail { get; init; }

  /// <summary>Not protected.</summary>
  public string Tier { get; init; } = "";
}

/// <summary>Projects an issued card.</summary>
public sealed class MembershipCardPerspective : IPerspectiveFor<MembershipCardModel, CardIssued> {
  /// <inheritdoc />
  public MembershipCardModel Apply(MembershipCardModel currentData, CardIssued @event) => new() {
    CardId = @event.CardId,
    HolderId = @event.HolderId,
    HolderEmail = @event.HolderEmail,
    Tier = @event.Tier,
  };
}

/// <summary>
/// A badge whose holder, the data subject, is a physical field stored only in its own column (#2980): the read model's
/// subject is not in its document, so the row's recorded subjects are read from the column.
/// </summary>
[PerspectiveStorage(FieldStorageMode.Split)]
public sealed record BadgeModel {
  /// <summary>The badge: the stream the row is keyed by.</summary>
  [StreamId]
  public Guid BadgeId { get; init; }

  /// <summary>The holder, the subject, in a column of its own.</summary>
  [PhysicalField]
  [DataSubjectId]
  public Guid OwnerId { get; init; }

  /// <summary>The holder's name, stored as plaintext.</summary>
  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)]
  public string? OwnerName { get; init; }

  /// <summary>Not protected.</summary>
  public string Level { get; init; } = "";
}

/// <summary>A badge was issued. The badge is the event's subject; the holder is named, not protected.</summary>
public sealed record BadgeIssued : IEvent {
  /// <summary>The badge, and the event's subject.</summary>
  [StreamId, DataSubjectId]
  public required Guid BadgeId { get; init; }

  /// <summary>The holder.</summary>
  public Guid OwnerId { get; init; }

  /// <summary>The holder's name, sealed under the badge's key.</summary>
  [Protected(DataClass.PersonalData)]
  public string? OwnerName { get; init; }

  /// <summary>Not protected.</summary>
  public string Level { get; init; } = "";
}

/// <summary>Projects an issued badge.</summary>
public sealed class BadgePerspective : IPerspectiveFor<BadgeModel, BadgeIssued> {
  /// <inheritdoc />
  public BadgeModel Apply(BadgeModel currentData, BadgeIssued @event) => new() {
    BadgeId = @event.BadgeId,
    OwnerId = @event.OwnerId,
    OwnerName = @event.OwnerName,
    Level = @event.Level,
  };
}
