// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;

namespace Whizbang.Central.Tests;

/// <summary>The central directory in memory, holding exactly what the Postgres one stores, for the issuer's unit tests.</summary>
internal sealed class InMemoryCentralDirectory : ICentralDirectory {
  internal Dictionary<string, IReadOnlyList<string>> Services { get; } = new(StringComparer.Ordinal);
  internal Dictionary<Guid, CredentialRecord> Credentials { get; } = [];
  internal Dictionary<(string Issuer, string Subject), string> Identities { get; } = [];
  internal HashSet<string> Assertions { get; } = new(StringComparer.Ordinal);
  internal List<SigningKeyRecord> SigningKeys { get; } = [];
  internal List<CentralDestroyRecord> Destroys { get; } = [];
  internal int Ensured { get; private set; }

  public ValueTask EnsureReadyAsync(CancellationToken cancellationToken) {
    Ensured++;
    return ValueTask.CompletedTask;
  }

  public ValueTask<CentralCredential> EnrollAsync(string service, string publicKeyPem, IReadOnlyCollection<string>? grants = null,
      CancellationToken cancellationToken = default) {
    var name = CentralEnrollmentRules.Service(service);
    var key = CentralEnrollmentRules.PublicKey(publicKeyPem);
    var asked = CentralEnrollmentRules.Grants(grants);
    if (grants is not null || !Services.TryGetValue(name, out _)) {
      Services[name] = asked;
    }
    var id = Guid.CreateVersion7();
    Credentials[id] = new CredentialRecord(id, name, Services[name], key, Revoked: false);
    return ValueTask.FromResult(new CentralCredential(name, id, Services[name]));
  }

  public ValueTask<bool> RevokeAsync(Guid credentialId, CancellationToken cancellationToken = default) {
    if (!Credentials.TryGetValue(credentialId, out var credential) || credential.Revoked) {
      return ValueTask.FromResult(false);
    }
    Credentials[credentialId] = credential with { Revoked = true };
    return ValueTask.FromResult(true);
  }

  public ValueTask MapExternalIdentityAsync(string issuer, string subject, string service, CancellationToken cancellationToken = default) {
    ArgumentException.ThrowIfNullOrWhiteSpace(issuer);
    ArgumentException.ThrowIfNullOrWhiteSpace(subject);
    if (!Services.ContainsKey(service)) {
      throw new InvalidOperationException($"'{service}' is not an enrolled service.");
    }
    Identities[(issuer, subject)] = service;
    return ValueTask.CompletedTask;
  }

  public ValueTask<bool> UnmapExternalIdentityAsync(string issuer, string subject, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult(Identities.Remove((issuer, subject)));

  public ValueTask<IReadOnlyList<CentralDestroyRecord>> ReadDestroyAuditAsync(int limit = 100, CancellationToken cancellationToken = default) =>
    ValueTask.FromResult<IReadOnlyList<CentralDestroyRecord>>([.. Destroys.AsEnumerable().Reverse().Take(limit)]);

  public ValueTask<CredentialRecord?> FindCredentialAsync(Guid credentialId, CancellationToken cancellationToken) =>
    ValueTask.FromResult(Credentials.TryGetValue(credentialId, out var credential)
      ? credential with { Grants = Services[credential.Service] }
      : null);

  public ValueTask<ServiceRecord?> FindExternalIdentityAsync(string issuer, string subject, CancellationToken cancellationToken) =>
    ValueTask.FromResult(Identities.TryGetValue((issuer, subject), out var service) ? new ServiceRecord(service, Services[service]) : null);

  public ValueTask<bool> RecordAssertionAsync(string assertionId, DateTimeOffset expiresAt, CancellationToken cancellationToken) =>
    ValueTask.FromResult(Assertions.Add(assertionId));

  public ValueTask<IReadOnlyList<SigningKeyRecord>> SigningKeysAsync(DateTimeOffset since, CancellationToken cancellationToken) =>
    ValueTask.FromResult<IReadOnlyList<SigningKeyRecord>>([.. SigningKeys.Where(k => k.CreatedAt > since).OrderByDescending(static k => k.CreatedAt)]);

  public ValueTask AddSigningKeyIfDueAsync(SigningKeyRecord key, DateTimeOffset dueBefore, CancellationToken cancellationToken) {
    if (!SigningKeys.Any(k => k.CreatedAt > dueBefore)) {
      SigningKeys.Add(key);
    }
    return ValueTask.CompletedTask;
  }

  public ValueTask<long> BeginDestroyAsync(CentralCaller caller, SubjectKeySelector selector, CancellationToken cancellationToken) {
    var id = Destroys.Count + 1L;
    Destroys.Add(new CentralDestroyRecord(id, caller.Service, caller.Identity, System.Text.Json.JsonSerializer.Serialize(
      Client.SelectorWire.From(selector), Client.CentralJsonContext.Default.SelectorWire), DateTimeOffset.UnixEpoch, null, null));
    return ValueTask.FromResult(id);
  }

  public ValueTask CompleteDestroyAsync(long id, IReadOnlyList<SubjectKeyRef> removed, CancellationToken cancellationToken) {
    Destroys[(int)id - 1] = Destroys[(int)id - 1] with { Removed = removed, CompletedAt = DateTimeOffset.UnixEpoch };
    return ValueTask.CompletedTask;
  }
}
