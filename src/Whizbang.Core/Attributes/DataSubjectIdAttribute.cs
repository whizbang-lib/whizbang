// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Attributes;

/// <summary>
/// Marks the member that identifies the subject a message's protected data belongs to. It is the erasure key: every
/// <see cref="ProtectedAttribute">protected</see> member of the type is encrypted under a key of this subject, and the
/// stored event is tagged with it so the subject's data can be found again.
/// </summary>
/// <remarks>
/// <para>
/// The member is a <see cref="Guid"/>, a nullable <see cref="Guid"/> or a Whizbang id (<see cref="IWhizbangId"/>), and it
/// stays readable: an identifier is never protected (WHIZ144). A type may name more than one subject, a transfer between
/// two parties for example; each protected member then names its subject with <see cref="ProtectedAttribute.Subject"/>
/// (WHIZ146).
/// </para>
/// <para>
/// The attribute targets a property, a field or a record's primary-constructor parameter; on a parameter it marks the
/// property of the same name, so no <c>[property: ...]</c> specifier is needed.
/// </para>
/// </remarks>
/// <docs>fundamentals/security/subject-data-protection#declaring-protected-data</docs>
/// <tests>tests/Whizbang.Generators.Tests/ProtectedDataAnalyzerTests.cs</tests>
[AttributeUsage(AttributeTargets.Property | AttributeTargets.Field | AttributeTargets.Parameter, AllowMultiple = false, Inherited = true)]
public sealed class DataSubjectIdAttribute : Attribute;
