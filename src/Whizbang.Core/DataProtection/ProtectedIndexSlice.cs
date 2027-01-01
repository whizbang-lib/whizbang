// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// A (data class, purpose) pair: the unit an index key belongs to. Hashed lookups on protected perspective model members
/// use one key per slice, shared by every subject, so a lookup finds a row whoever's it is.
/// </summary>
/// <param name="DataClass">The data class.</param>
/// <param name="Purpose">The purpose, or <see langword="null"/> for the class's default key.</param>
/// <docs>fundamentals/security/subject-data-protection#hashed-lookups</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/ProtectedIndexTests.cs</tests>
public readonly record struct ProtectedIndexSlice(string DataClass, string? Purpose);
