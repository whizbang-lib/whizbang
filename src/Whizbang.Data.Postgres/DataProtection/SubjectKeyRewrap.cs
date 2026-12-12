// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.DataProtection;

namespace Whizbang.Data.Postgres.DataProtection;

/// <summary>
/// How many of the key database's keys are wrapped under its current key encryption key (#3065): what a backend migration
/// has left to re-wrap. Subject keys and index keys are counted apart.
/// </summary>
/// <param name="KeyEncryptionKeyId">The key encryption key new keys are wrapped under.</param>
/// <param name="Keys">Every subject key.</param>
/// <param name="KeysRemaining">The subject keys under another key encryption key.</param>
/// <param name="IndexKeys">Every index key.</param>
/// <param name="IndexKeysRemaining">The index keys under another key encryption key.</param>
/// <docs>fundamentals/security/central-service#backend-migration</docs>
/// <tests>tests/Whizbang.Central.Integration.Tests/CentralKeyMigrationTests.cs</tests>
public sealed record SubjectKeyRewrapStatus(string KeyEncryptionKeyId, long Keys, long KeysRemaining, long IndexKeys, long IndexKeysRemaining);

/// <summary>One bounded batch of a re-wrap (#3065): how many keys it re-wrapped, and where the next batch starts.</summary>
/// <param name="Rewrapped">The keys re-wrapped by this batch.</param>
/// <param name="Next">
/// The last subject key this batch read, to start the next batch after; <see langword="null"/> once the pass reached the end
/// of the subject keys (and re-wrapped the index keys).
/// </param>
/// <docs>fundamentals/security/central-service#backend-migration</docs>
/// <tests>tests/Whizbang.Central.Integration.Tests/CentralKeyMigrationTests.cs</tests>
public sealed record SubjectKeyRewrapBatch(int Rewrapped, SubjectKeyRef? Next);
