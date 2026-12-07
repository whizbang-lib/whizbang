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

  /// <summary>Stored in the service's default storage (shipped: ciphertext).</summary>
  [Protected(DataClass.PersonalData, purpose: "Contact")]
  public string? Email { get; init; }

  /// <summary>Stored plaintext, so it stays queryable.</summary>
  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)]
  public string? Nickname { get; init; }

  /// <summary>Stored sealed whatever the default.</summary>
  [Protected(DataClass.Financial, Storage = ProtectedStorage.Ciphertext)]
  public int Score { get; init; }

  /// <summary>Not protected.</summary>
  public string Region { get; init; } = "";
}

/// <summary>Opens or restates an account.</summary>
public sealed record ProtectedAccountOpened : IEvent {
  /// <summary>The account.</summary>
  [StreamId]
  public required Guid AccountId { get; init; }

  /// <summary>The email.</summary>
  public string? Email { get; init; }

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
  };
}
