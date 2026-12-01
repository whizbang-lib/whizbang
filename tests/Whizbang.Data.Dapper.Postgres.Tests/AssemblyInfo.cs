// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;
using Whizbang.Data.Dapper.Postgres.Tests;

// Every test in the project runs under one limit sized to the shared container's connections (#2725). Tests share one
// container and each owns a database on it; they are parallel by default. See PostgresTestBase and
// ai-docs/dapper-test-parallelism.md for when one serializes and why.
[assembly: ParallelLimiter<PostgresContainerLimit>]
