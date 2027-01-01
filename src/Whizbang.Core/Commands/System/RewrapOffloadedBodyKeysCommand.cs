// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.Offloads;

namespace Whizbang.Core.Commands.System;

/// <summary>
/// Asks a service to re-wrap the data keys of the offloaded bodies in one body store under one cipher's current key
/// (#2792), so retired key-encryption keys can be dropped from the keyring. The service walks the descriptors the store
/// keeps beside its bodies, moves every format 2 descriptor to the current key without touching any body's ciphertext,
/// and logs what it moved, what it could not (format 1 bodies, bodies whose key is gone, conflicts), and which retired
/// keys are still referenced (<see cref="MessageBodyRewrapReport"/>).
/// </summary>
/// <remarks>
/// <para>
/// A durable system command, like <see cref="RequestAuditRebuildCommand"/>: dispatched in process it runs on this
/// service; sent, it is broadcast, and each service that holds both the named store and the named cipher runs it. A
/// service holding only one of them does nothing. Two services running it over one store at once is safe: a replacement
/// is refused when another got there first, and is reported as a conflict.
/// </para>
/// <para>
/// Run it after every receiver of the store reads stored descriptors (this release or later), and drop a retired key
/// only once the report no longer names it: a receiver on an earlier release opens with the claim's descriptor, which
/// still names the old key.
/// </para>
/// </remarks>
/// <param name="ProviderName">The body store to walk, by the provider name it is registered under.</param>
/// <param name="CipherName">The cipher whose bodies to re-wrap, by the name it is registered under.</param>
/// <docs>fundamentals/security/cryptography#rewrap-command</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/OffloadedBodyKeyRewrapReceptorTests.cs</tests>
[PinnedId("eb24513b-472e-4a61-bc8e-e9fc3737dead")]
public sealed record RewrapOffloadedBodyKeysCommand(string ProviderName, string CipherName) : ICommand, IControlPlaneMessage;
