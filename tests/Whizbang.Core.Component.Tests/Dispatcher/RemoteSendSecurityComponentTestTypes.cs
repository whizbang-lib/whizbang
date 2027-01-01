// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Messaging;

// Types for RemoteSendSecurityComponentTests (#3079). None has a receptor in this assembly, so a send of one is handled
// nowhere locally: it only goes to the outbox, for another service.

namespace Whizbang.Core.Component.Tests.RemoteSendSecurity;

/// <summary>A command another service handles.</summary>
public record RsRemoteCommand(Guid Id) : ICommand;

/// <summary>A command another service handles, which the application lists in <c>ExemptMessageTypes</c>.</summary>
public record RsExemptRemoteCommand(Guid Id) : ICommand;

/// <summary>A framework-style control-plane command another service handles.</summary>
public record RsControlPlaneRemoteCommand(Guid Id) : ICommand, IControlPlaneMessage;
