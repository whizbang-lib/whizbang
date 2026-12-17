// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;
using Whizbang.Core.Attributes;
using Whizbang.Core.Lenses;
using Whizbang.Core.Perspectives;
using Whizbang.Transports.HotChocolate;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>A profile with a protected member in every storage, read through generated GraphQL lens fields.</summary>
[SuppressIndexAdvisory("test fixture: a handful of rows read through GraphQL lens fields")]
public sealed record ProfileModel {
  /// <summary>The profile, and the subject its protected members belong to.</summary>
  [StreamId, DataSubjectId]
  public Guid ProfileId { get; init; }

  /// <summary>Not protected.</summary>
  public string Name { get; init; } = "";

  /// <summary>Protected, stored plaintext, so queryable.</summary>
  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Plaintext)]
  public string Nickname { get; init; } = "";

  /// <summary>Stored sealed.</summary>
  [Protected(DataClass.PersonalData, Storage = ProtectedStorage.Ciphertext)]
  public string? Secret { get; init; }

  /// <summary>Stored sealed, with a hashed lookup.</summary>
  [Protected(DataClass.PersonalData, purpose: "Contact", Indexed = true)]
  public string? Email { get; init; }

  /// <summary>A sealed number.</summary>
  [Protected(DataClass.Financial, Storage = ProtectedStorage.Ciphertext)]
  public int Score { get; init; }
}

/// <summary>Opens a profile.</summary>
public sealed record ProfileOpened : IEvent {
  /// <summary>The profile, and the subject.</summary>
  [StreamId, DataSubjectId]
  public required Guid ProfileId { get; init; }

  /// <summary>The name.</summary>
  public string Name { get; init; } = "";

  /// <summary>The nickname.</summary>
  [Protected(DataClass.PersonalData)]
  public string Nickname { get; init; } = "";

  /// <summary>The secret.</summary>
  [Protected(DataClass.PersonalData)]
  public string? Secret { get; init; }

  /// <summary>The email.</summary>
  [Protected(DataClass.PersonalData, purpose: "Contact")]
  public string? Email { get; init; }

  /// <summary>The score.</summary>
  [Protected(DataClass.Financial)]
  public int Score { get; init; }
}

/// <summary>Projects <see cref="ProfileOpened"/> into <see cref="ProfileModel"/>.</summary>
public sealed class ProfilePerspective : IPerspectiveFor<ProfileModel, ProfileOpened> {
  /// <inheritdoc />
  public ProfileModel Apply(ProfileModel currentData, ProfileOpened eventData) => new() {
    ProfileId = eventData.ProfileId,
    Name = eventData.Name,
    Nickname = eventData.Nickname,
    Secret = eventData.Secret,
    Email = eventData.Email,
    Score = eventData.Score,
  };
}

/// <summary>The application's query type, which the generated lens fields extend.</summary>
public sealed class Query;

/// <summary>The profiles, paged, projected, filtered and sorted: the generated lens field's defaults.</summary>
[GraphQLLens(QueryName = "profiles")]
public interface IProfileLens : ILensQuery<ProfileModel>;

/// <summary>The profiles as one list, projected.</summary>
[GraphQLLens(QueryName = "profileList", EnablePaging = false)]
public interface IProfileListLens : ILensQuery<ProfileModel>;

/// <summary>The profiles, paged, with projection off: every row is read whole.</summary>
[GraphQLLens(QueryName = "wholeProfiles", EnableProjection = false)]
public interface IWholeProfileLens : ILensQuery<ProfileModel>;

/// <summary>A lens interface answered by the model's registered lens query, the way an application implements one.</summary>
public abstract class DelegatingProfileLens(ILensQuery<ProfileModel> inner) : ILensQuery<ProfileModel> {
  /// <inheritdoc />
  public IScopedLensAccess<ProfileModel> Scope(QueryScope scope) => inner.Scope(scope);

  /// <inheritdoc />
  public IScopedLensAccess<ProfileModel> ScopeOverride(QueryScope scope, ScopeFilterOverride overrideValues) => inner.ScopeOverride(scope, overrideValues);

  /// <inheritdoc />
  public IScopedLensAccess<ProfileModel> DefaultScope => inner.DefaultScope;

#pragma warning disable CS0618 // the generated lens field resolves ILensQuery<T>.Query
  /// <inheritdoc />
  public IQueryable<PerspectiveRow<ProfileModel>> Query => inner.Query;

  /// <inheritdoc />
  public Task<ProfileModel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => inner.GetByIdAsync(id, cancellationToken);
#pragma warning restore CS0618
}

/// <summary>Answers <see cref="IProfileLens"/>.</summary>
public sealed class ProfileLens(ILensQuery<ProfileModel> inner) : DelegatingProfileLens(inner), IProfileLens;

/// <summary>Answers <see cref="IProfileListLens"/>.</summary>
public sealed class ProfileListLens(ILensQuery<ProfileModel> inner) : DelegatingProfileLens(inner), IProfileListLens;

/// <summary>Answers <see cref="IWholeProfileLens"/>.</summary>
public sealed class WholeProfileLens(ILensQuery<ProfileModel> inner) : DelegatingProfileLens(inner), IWholeProfileLens;
