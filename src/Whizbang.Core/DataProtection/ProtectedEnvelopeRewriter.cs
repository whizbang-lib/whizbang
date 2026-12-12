// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>Every version of one key an eager re-encryption holds (#3089).</summary>
/// <param name="Current">The key's current version.</param>
/// <param name="Previous">The earlier versions the key store still keeps, by version.</param>
internal sealed record SubjectKeyVersions(SubjectKey Current, IReadOnlyDictionary<int, SubjectKey> Previous);

/// <summary>What re-sealing one stored document found.</summary>
/// <param name="Json">The document re-sealed, or <see langword="null"/>.</param>
/// <param name="Resealed">The values re-sealed.</param>
/// <param name="Unreadable">The values that could not be opened.</param>
internal sealed record ResealedDocument(string? Json, int Resealed, int Unreadable);

/// <summary>RED stub (#3089).</summary>
internal static class ProtectedEnvelopeRewriter {
  internal static ResealedDocument Reseal(string json, IReadOnlyDictionary<Guid, SubjectKeyVersions> keys, IFieldCipher cipher) =>
    new(json is null || keys is null || cipher is null ? json : null, 0, 0);
}
