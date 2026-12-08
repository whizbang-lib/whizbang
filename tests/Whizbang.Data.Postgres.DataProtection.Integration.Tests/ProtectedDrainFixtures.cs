// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Perspectives;
using Whizbang.Data.EFCore.Custom;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>The context the protected drains run on: the generator maps this assembly's perspective models into it.</summary>
[WhizbangDbContext(Schema = "public")]
public partial class ProtectedDrainDbContext(DbContextOptions<ProtectedDrainDbContext> options) : DbContext(options);

/// <summary>
/// A protected enrollment: its members are sealed under slices the events that build it never use, so its keys are
/// resolved for the model, not borrowed from reading an event.
/// </summary>
public sealed record EnrollmentModel {
  /// <summary>The enrollment, and the subject its protected members belong to.</summary>
  [StreamId, DataSubjectId]
  public Guid EnrollmentId { get; init; }

  /// <summary>Sealed under the subject's contact key.</summary>
  [Protected(DataClass.PersonalData, purpose: "Contact")]
  public string? Email { get; init; }

  /// <summary>Sealed under the subject's financial key.</summary>
  [Protected(DataClass.Financial, Storage = ProtectedStorage.Ciphertext)]
  public int Score { get; init; }

  /// <summary>Not protected.</summary>
  public string Region { get; init; } = "";
}

/// <summary>Opens an enrollment. Protected: the event store holds no plaintext, and the drain learns its subject from it.</summary>
public sealed record EnrollmentOpened : IEvent {
  /// <summary>The enrollment, and the subject.</summary>
  [StreamId, DataSubjectId]
  public required Guid EnrollmentId { get; init; }

  /// <summary>The email.</summary>
  [Protected(DataClass.PersonalData)]
  public string? Email { get; init; }

  /// <summary>The score.</summary>
  public int Score { get; init; }

  /// <summary>The region.</summary>
  public string Region { get; init; } = "";
}

/// <summary>
/// Restates an enrollment's region and score. Not protected and naming no subject: the drain's batch prefetch learns
/// nothing from it, so the model it folds to is resolved by the runner's own key seam.
/// </summary>
public sealed record EnrollmentRestated : IEvent {
  /// <summary>The enrollment.</summary>
  [StreamId]
  public required Guid EnrollmentId { get; init; }

  /// <summary>The email.</summary>
  public string? Email { get; init; }

  /// <summary>The score.</summary>
  public int Score { get; init; }

  /// <summary>The region.</summary>
  public string Region { get; init; } = "";
}

/// <summary>Projects both events into <see cref="EnrollmentModel"/>.</summary>
public sealed class EnrollmentPerspective :
    IPerspectiveFor<EnrollmentModel, EnrollmentOpened>,
    IPerspectiveFor<EnrollmentModel, EnrollmentRestated> {
  /// <inheritdoc />
  public EnrollmentModel Apply(EnrollmentModel currentData, EnrollmentOpened @event) => new() {
    EnrollmentId = @event.EnrollmentId,
    Email = @event.Email,
    Score = @event.Score,
    Region = @event.Region,
  };

  /// <inheritdoc />
  public EnrollmentModel Apply(EnrollmentModel currentData, EnrollmentRestated @event) => new() {
    EnrollmentId = @event.EnrollmentId,
    Email = @event.Email,
    Score = @event.Score,
    Region = @event.Region,
  };
}
