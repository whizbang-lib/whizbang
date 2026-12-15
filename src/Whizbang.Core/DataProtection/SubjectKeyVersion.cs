// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.DataProtection;

/// <summary>
/// One version of one subject key (#3089): the key's (subject, class, purpose) and the version a sealed value's envelope
/// pins. Rotating a key makes a new version current; the earlier ones stay until they are retired.
/// </summary>
/// <param name="Key">The key.</param>
/// <param name="Version">The version.</param>
/// <docs>fundamentals/security/subject-data-protection#data-key-versions</docs>
/// <tests>tests/Whizbang.Core.Tests/DataProtection/SubjectKeyCacheTests.cs</tests>
public readonly record struct SubjectKeyVersion(SubjectKeyRef Key, int Version);
