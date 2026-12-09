// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using Whizbang.Central.Client;

namespace Whizbang.Central;

/// <summary>
/// The operator's view of who may call the central service (#2852): services enrolled with the public half of a key pair
/// and their grants, credentials revoked, and cloud identities mapped to enrolled services. The CLI
/// (<c>whizbang central enroll</c>) and the enrollment endpoints (<c>MapWhizbangCentralEnrollment</c>) both go through it.
/// </summary>
/// <docs>fundamentals/security/central-service#enrollment</docs>
/// <tests>tests/Whizbang.Central.Integration.Tests/CentralDirectoryTests.cs</tests>
public interface ICentralEnrollment {
  /// <summary>
  /// Enrolls a credential for <paramref name="service"/>: its public key, which the service's assertions must be signed
  /// by. A new service takes <paramref name="grants"/>, or read and create when none are named; an enrolled one keeps its
  /// grants unless <paramref name="grants"/> names new ones, which replace them for every credential of the service.
  /// </summary>
  /// <param name="service">The service's name.</param>
  /// <param name="publicKeyPem">The credential's public key: an ECDSA P-256 key in PEM.</param>
  /// <param name="grants">The grants, or <see langword="null"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The credential, with the id the service configures and its service's grants.</returns>
  /// <exception cref="ArgumentException">The name is empty, the key not a P-256 public key, or a grant unknown.</exception>
  ValueTask<CentralCredential> EnrollAsync(string service, string publicKeyPem, IReadOnlyCollection<string>? grants = null,
    CancellationToken cancellationToken = default);

  /// <summary>Revokes a credential: no new token is issued for it; tokens already issued expire within their lifetime.</summary>
  /// <param name="credentialId">The credential.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether a credential not already revoked was revoked.</returns>
  ValueTask<bool> RevokeAsync(Guid credentialId, CancellationToken cancellationToken = default);

  /// <summary>Maps an external identity (a trusted issuer's subject) to an enrolled service, whose grants its tokens then carry.</summary>
  /// <param name="issuer">The trusted issuer.</param>
  /// <param name="subject">The identity, as the issuer's subject claim names it.</param>
  /// <param name="service">The enrolled service.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>A task that completes when the mapping is stored.</returns>
  /// <exception cref="InvalidOperationException">The service is not enrolled.</exception>
  ValueTask MapExternalIdentityAsync(string issuer, string subject, string service, CancellationToken cancellationToken = default);

  /// <summary>Removes an external identity's mapping: its tokens are refused from then on.</summary>
  /// <param name="issuer">The trusted issuer.</param>
  /// <param name="subject">The identity.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>Whether a mapping was removed.</returns>
  ValueTask<bool> UnmapExternalIdentityAsync(string issuer, string subject, CancellationToken cancellationToken = default);

  /// <summary>The destroys recorded, newest first: who asked, what the selector was and which keys were removed.</summary>
  /// <param name="limit">The most records to return.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The records.</returns>
  ValueTask<IReadOnlyList<CentralDestroyRecord>> ReadDestroyAuditAsync(int limit = 100, CancellationToken cancellationToken = default);
}

/// <summary>An enrolled credential: the service it belongs to, its id and the service's grants.</summary>
/// <param name="Service">The service.</param>
/// <param name="CredentialId">The credential's id: the service configures it as <c>Whizbang:Central:Client:CredentialId</c>.</param>
/// <param name="Grants">The service's grants.</param>
/// <docs>fundamentals/security/central-service#enrollment</docs>
/// <tests>tests/Whizbang.Central.Integration.Tests/CentralDirectoryTests.cs</tests>
public sealed record CentralCredential(string Service, Guid CredentialId, IReadOnlyList<string> Grants);

/// <summary>
/// One destroy, as the central service recorded it before running it and completed it after: the caller, the selector,
/// whether it was a dry run, and the keys removed (<see langword="null"/> while the destroy has not completed).
/// </summary>
/// <param name="Id">The record's id.</param>
/// <param name="Caller">The calling service.</param>
/// <param name="Identity">How it authenticated: <c>credential:{id}</c>, or <c>external:{issuer}|{subject}</c>.</param>
/// <param name="Selector">The selector, as JSON.</param>
/// <param name="RequestedAt">When the destroy was asked for.</param>
/// <param name="Removed">The keys removed, or <see langword="null"/> while not completed.</param>
/// <param name="CompletedAt">When the destroy completed, or <see langword="null"/>.</param>
/// <docs>fundamentals/security/central-service#destroy-audit</docs>
/// <tests>tests/Whizbang.Central.Integration.Tests/CentralDirectoryTests.cs</tests>
public sealed record CentralDestroyRecord(
  long Id, string Caller, string Identity, string Selector, DateTimeOffset RequestedAt,
  IReadOnlyList<Whizbang.Core.DataProtection.SubjectKeyRef>? Removed, DateTimeOffset? CompletedAt) {
  /// <summary>
  /// The erasure feed's sequence of the erasure this destroy appended (#2852), or <see langword="null"/> when it removed
  /// nothing or has not run: the feed entry names this record, in the destroy's own transaction.
  /// </summary>
  public long? ErasureSequence { get; init; }
}

/// <summary>The checks every enrollment makes, whatever stores it.</summary>
internal static class CentralEnrollmentRules {
  /// <summary>The public key as SubjectPublicKeyInfo DER, refusing anything but an ECDSA P-256 public key.</summary>
  internal static byte[] PublicKey(string publicKeyPem) {
    ArgumentException.ThrowIfNullOrWhiteSpace(publicKeyPem);
    if (!PemEncoding.TryFind(publicKeyPem, out var pem) || publicKeyPem.AsSpan()[pem.Label] is not "PUBLIC KEY") {
      throw new ArgumentException(
        "The credential's public key must be a PEM \"PUBLIC KEY\". Only the public half is enrolled: the private key never leaves the service.",
        nameof(publicKeyPem));
    }
    using var key = ECDsa.Create();
    try {
      key.ImportFromPem(publicKeyPem);
    } catch (ArgumentException ex) {
      throw new ArgumentException($"The credential's public key is not a PEM ECDSA key: {ex.Message}", nameof(publicKeyPem), ex);
    } catch (CryptographicException ex) {
      throw new ArgumentException($"The credential's public key is not a PEM ECDSA key: {ex.Message}", nameof(publicKeyPem), ex);
    }
    if (key.KeySize != 256) {
      throw new ArgumentException($"The credential's key is {key.KeySize} bits; the central service accepts ECDSA P-256 keys.", nameof(publicKeyPem));
    }
    return key.ExportSubjectPublicKeyInfo();
  }

  /// <summary>The service name, refusing an empty one.</summary>
  internal static string Service(string service) {
    ArgumentException.ThrowIfNullOrWhiteSpace(service);
    return service.Trim();
  }

  /// <summary>The grants a new service takes.</summary>
  internal static IReadOnlyList<string> Grants(IReadOnlyCollection<string>? grants) => CentralGrants.Normalize(grants);
}
