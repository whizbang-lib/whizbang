// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// Where the key database's subject pepper comes from (#3065): configuration
/// (<c>Whizbang:DataProtection:KeyDatabase:SubjectPepper</c>), or, behind the central service, its vault. The pepper never
/// lives in the key database, so a copy of it alone cannot map a hashed identity back to a subject.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#pseudonymized-subject-ids</docs>
/// <tests>tests/Whizbang.Central.Tests/SubjectIdentityTests.cs</tests>
public interface ISubjectPepperSource {
  /// <summary>The id of the pepper new identities are hashed under, recorded with every row it hashes.</summary>
  string CurrentId { get; }

  /// <summary>Every pepper id rows may be hashed under: the current one first, then the retired ones.</summary>
  IReadOnlyList<string> Ids { get; }

  /// <summary>The pepper <paramref name="pepperId"/> names (at least 32 bytes).</summary>
  /// <param name="pepperId">One of <see cref="Ids"/>.</param>
  /// <param name="cancellationToken">Cancellation token.</param>
  /// <returns>The pepper.</returns>
  /// <exception cref="System.Security.Cryptography.CryptographicException">The id names no pepper this source holds.</exception>
  ValueTask<ReadOnlyMemory<byte>> GetAsync(string pepperId, CancellationToken cancellationToken);
}

/// <summary>The pepper and the retired peppers configured on <see cref="SubjectKeyDatabaseOptions"/>.</summary>
internal sealed class ConfiguredSubjectPepperSource : ISubjectPepperSource {
  internal ConfiguredSubjectPepperSource(SubjectKeyDatabaseOptions options) {
    _ = options;
    throw new NotImplementedException();
  }

  public string CurrentId => throw new NotImplementedException();

  public IReadOnlyList<string> Ids => throw new NotImplementedException();

  public ValueTask<ReadOnlyMemory<byte>> GetAsync(string pepperId, CancellationToken cancellationToken) => throw new NotImplementedException();
}

/// <summary>
/// How a subject id is stored in the key database (#3065): as itself, or as a keyed hash with the id sealed beside it.
/// </summary>
internal sealed class SubjectIdentity {
  private readonly string _stub = "not built yet";

  private SubjectIdentity() {
  }

  /// <summary>Subject ids stored as themselves: no pepper configured.</summary>
  internal static SubjectIdentity Plain { get; } = new();

  /// <summary>Loads every pepper <paramref name="source"/> holds; new rows are hashed when <paramref name="pseudonymize"/>.</summary>
  internal static ValueTask<SubjectIdentity> LoadAsync(ISubjectPepperSource source, bool pseudonymize, CancellationToken cancellationToken) =>
    throw new NotImplementedException($"{source}{pseudonymize}{cancellationToken}");

  /// <summary>The pepper new rows are hashed under; <see langword="null"/> when they are stored as themselves.</summary>
  internal string? PepperId => throw new NotImplementedException(_stub);

  /// <summary>The identity a new row of <paramref name="subject"/> is stored under.</summary>
  internal Guid Store(Guid subject) => throw new NotImplementedException($"{subject}{_stub}");

  /// <summary>The subject id sealed for storing beside its hash; <see langword="null"/> when rows are stored as themselves.</summary>
  internal byte[]? Seal(Guid subject) => throw new NotImplementedException($"{subject}{_stub}");

  /// <summary>Every identity a row of <paramref name="subject"/> may be stored under: itself, and its hash under each pepper.</summary>
  internal IReadOnlyList<Guid> Candidates(Guid subject) => throw new NotImplementedException($"{subject}{_stub}");

  /// <summary>The subject id a stored identity stands for: the sealed id when there is one, else the identity itself.</summary>
  internal Guid Reveal(Guid stored, byte[]? sealedSubject) => throw new NotImplementedException($"{stored}{sealedSubject}{_stub}");
}
