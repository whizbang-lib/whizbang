// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

// #3010: the consumer's own contracts, outside the namespace the origin owns, so what the consumer writes under them is its
// own lane's history and never the origin's.
namespace Whizbang.Data.EFCore.Postgres.Tests.ConsumerLocal;

/// <summary>A note the consumer records on a stream of its own while it receives the origin's events.</summary>
public sealed record LocalNoteRecorded(Guid NoteId, int Sequence);
