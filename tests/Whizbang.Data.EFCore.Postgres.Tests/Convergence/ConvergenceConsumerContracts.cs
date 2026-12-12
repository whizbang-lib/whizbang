// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Data.EFCore.Postgres.Tests.ConvergenceConsumer;

// The events a scenario's CONSUMER writes itself (#3047), in a namespace the origin's owned domain does not cover, as a
// deployed service's own contracts sit outside the domains the services it consumes announce.

/// <summary>A note the consumer appends to a stream of its own, as a service writes its own history beside what it receives.</summary>
public sealed record NoteTaken(Guid NoteId, int Sequence);
