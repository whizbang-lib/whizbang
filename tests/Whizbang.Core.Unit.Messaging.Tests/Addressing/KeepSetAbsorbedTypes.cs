// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Tests.Addressing.KeepSetAbsorbed;

/// <summary>An event in the namespace the keep-set C1 test absorbs, which no one consumes.</summary>
public sealed record AbsorbedHappened([property: StreamId] Guid Id) : IEvent;
