// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core.Interfaces;

namespace Whizbang.Data.Postgres.DataProtection.Integration.Tests;

/// <summary>
/// How many of this project's tests run at once against the shared container (#2980). An erasure test runs two services,
/// each with its own pools for the service database, the key database and the snapshot store, plus the drains' claim and
/// perspective workers, so more than a few at once exhaust the container's connections ("too many clients") and the rest
/// fail for a reason that is not theirs. The limit is sized to the container, as the Dapper project's is.
/// </summary>
public sealed class ContainerConnectionLimit : IParallelLimit {
  /// <summary>The most tests that run at once.</summary>
  public const int MAX_CONCURRENT_TESTS = 4;

  /// <inheritdoc />
  public int Limit => MAX_CONCURRENT_TESTS;
}
