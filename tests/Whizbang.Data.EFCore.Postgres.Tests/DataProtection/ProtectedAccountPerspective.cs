// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;

namespace Whizbang.Data.EFCore.Postgres.Tests.DataProtection;

/// <summary>A perspective model with protected members in every storage, as an application declares it (#2918).</summary>
[SuppressIndexAdvisory("test fixture: the plaintext member is filtered over a handful of rows")]
public sealed record ProtectedAccountModel {
  /// <summary>The account, and the subject its protected members belong to.</summary>
  [StreamId, DataSubjectId]
  public Guid AccountId { get; init; }

  /// <summary>Stored in the service's default storage (shipped: ciphertext), with a hashed lookup.</summary>
  [Protected(DataClass.PersonalData, purpose: "Contact", Indexed = true)]
  public string? Email { get; init; }

  /// <summary>A date in the service's default storage: redacted, it reads as its own default.</summary>
  [Protected(DataClass.PersonalData)]
  public DateTime OpenedAt { get; init; }

  /// <summary>An optional date in the service's default storage.</summary>
  [Protected(DataClass.PersonalData)]
  public DateTime? ClosedAt { get; init; }

  /// <summary>Stored plaintext, so it stays queryable.</summary>
  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)]
  public string? Nickname { get; init; }

  /// <summary>Stored sealed whatever the default.</summary>
  [Protected(DataClass.Financial, Storage = ProtectedStorage.Ciphertext, Indexed = true)]
  public int Score { get; init; }

  /// <summary>Not protected.</summary>
  public string Region { get; init; } = "";
}

/// <summary>Opens or restates an account.</summary>
/// <remarks>
/// Not itself protected: every unscoped host in this shared test assembly reads the events its perspectives read, and a
/// protected one would stop each of them from starting without a subject key store (the startup check is fail-closed).
/// Protected messages that hosts read live in projects of their own for that reason: the startup check's in
/// Whizbang.Core.Unit.DataProtection.Tests, the live drain of a protected event in
/// Whizbang.Data.Postgres.DataProtection.Integration.Tests.
/// </remarks>
public sealed record ProtectedAccountOpened : IEvent {
  /// <summary>The account.</summary>
  [StreamId]
  public required Guid AccountId { get; init; }

  /// <summary>The email.</summary>
  public string? Email { get; init; }

  /// <summary>When the account opened.</summary>
  public DateTime OpenedAt { get; init; }

  /// <summary>When the account closed.</summary>
  public DateTime? ClosedAt { get; init; }

  /// <summary>The nickname.</summary>
  public string? Nickname { get; init; }

  /// <summary>The score.</summary>
  public int Score { get; init; }

  /// <summary>The region.</summary>
  public string Region { get; init; } = "";
}

/// <summary>Projects <see cref="ProtectedAccountOpened"/> into <see cref="ProtectedAccountModel"/>.</summary>
public sealed class ProtectedAccountPerspective : IPerspectiveFor<ProtectedAccountModel, ProtectedAccountOpened> {
  /// <inheritdoc />
  public ProtectedAccountModel Apply(ProtectedAccountModel currentData, ProtectedAccountOpened @event) => new() {
    AccountId = @event.AccountId,
    Email = @event.Email,
    Nickname = @event.Nickname,
    Score = @event.Score,
    Region = @event.Region,
    OpenedAt = @event.OpenedAt,
    ClosedAt = @event.ClosedAt,
  };
}
