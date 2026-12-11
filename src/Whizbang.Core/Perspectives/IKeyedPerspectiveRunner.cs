// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Perspectives;

/// <summary>
/// The runner of a keyed perspective (#3013), whose stream owns many rows. Its rebuild and rewind replace the stream's
/// rows whole (delete, then replay from the stream's start, in one transaction), so the rebuilder replays it stream by
/// stream in place: a blue-green rebuild of a keyed perspective runs in place, and its streams are never written
/// through the set-based batch, which writes one row per stream.
/// </summary>
/// <docs>fundamentals/perspectives/keyed-perspectives#rebuild-and-rewind</docs>
/// <tests>tests/Whizbang.Core.Unit.Perspectives.Tests/Perspectives/Keyed/KeyedPerspectiveRebuilderTests.cs</tests>
public interface IKeyedPerspectiveRunner : IPerspectiveRunner;
