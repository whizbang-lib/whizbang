// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;

namespace Whizbang.Central;

/// <summary>
/// What the central service keeps besides keys (#2852): enrolled services and credentials, external identities, its own
/// signing keys (wrapped), the assertions it has accepted (so none is used twice) and the destroy audit.
/// </summary>
/// <docs>fundamentals/security/central-service#enrollment</docs>
/// <docs>fundamentals/security/central-service#destroy-audit</docs>
internal interface ICentralDirectory : ICentralEnrollment {
  /// <summary>Creates the tables when they do not exist; idempotent, and retried after a failure.</summary>
  ValueTask EnsureReadyAsync(CancellationToken cancellationToken);

  /// <summary>An enrolled credential, or <see langword="null"/>.</summary>
  ValueTask<CredentialRecord?> FindCredentialAsync(Guid credentialId, CancellationToken cancellationToken);

  /// <summary>The service an external identity maps to, or <see langword="null"/>.</summary>
  ValueTask<ServiceRecord?> FindExternalIdentityAsync(string issuer, string subject, CancellationToken cancellationToken);

  /// <summary>Records an accepted assertion's id until it expires; <see langword="false"/> when it was already used.</summary>
  ValueTask<bool> RecordAssertionAsync(string assertionId, DateTimeOffset expiresAt, CancellationToken cancellationToken);

  /// <summary>Every signing key created after <paramref name="since"/>, newest first.</summary>
  ValueTask<IReadOnlyList<SigningKeyRecord>> SigningKeysAsync(DateTimeOffset since, CancellationToken cancellationToken);

  /// <summary>Stores <paramref name="key"/> unless a key was created after <paramref name="dueBefore"/>.</summary>
  ValueTask AddSigningKeyIfDueAsync(SigningKeyRecord key, DateTimeOffset dueBefore, CancellationToken cancellationToken);

  /// <summary>Records a destroy before it runs, so one that fails part-way is still on record; returns the record's id.</summary>
  ValueTask<long> BeginDestroyAsync(CentralCaller caller, SubjectKeySelector selector, CancellationToken cancellationToken);

  /// <summary>Completes a destroy's record with the keys it removed.</summary>
  ValueTask CompleteDestroyAsync(long id, IReadOnlyList<SubjectKeyRef> removed, CancellationToken cancellationToken);
}

/// <summary>An enrolled service and its grants.</summary>
internal sealed record ServiceRecord(string Service, IReadOnlyList<string> Grants);

/// <summary>An enrolled credential: its service and grants, its public key (SubjectPublicKeyInfo DER) and whether it is revoked.</summary>
internal sealed record CredentialRecord(Guid CredentialId, string Service, IReadOnlyList<string> Grants, byte[] PublicKey, bool Revoked);

/// <summary>A signing key: its id, its private key wrapped under the key encryption key, its public key and when it was made.</summary>
internal sealed record SigningKeyRecord(string KeyId, byte[] WrappedPrivateKey, string KekId, byte[] PublicKey, DateTimeOffset CreatedAt);

/// <summary>Who called: the service, its grants, and how it authenticated.</summary>
internal sealed record CentralCaller(string Service, IReadOnlyList<string> Grants, string Identity) {
  internal bool Holds(string grant) => Grants.Contains(grant, StringComparer.Ordinal);
}
