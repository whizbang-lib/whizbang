// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Attributes;

/// <summary>
/// Marks a type as representing a data subject: a person, a company or any other entity whose data is protected under
/// keys of its own. Informational in this release; the member that names the subject an event belongs to is
/// <see cref="DataSubjectIdAttribute"/>.
/// </summary>
/// <docs>fundamentals/security/subject-data-protection#declaring-protected-data</docs>
/// <tests>tests/Whizbang.Generators.Tests/ProtectedDataAnalyzerTests.cs</tests>
[AttributeUsage(AttributeTargets.Class | AttributeTargets.Struct, AllowMultiple = false, Inherited = true)]
public sealed class DataSubjectAttribute : Attribute;
