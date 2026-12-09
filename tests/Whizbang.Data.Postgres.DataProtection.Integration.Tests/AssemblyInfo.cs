// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;
using Whizbang.Data.Postgres.DataProtection.Integration.Tests;

// Every test runs under one limit sized to the shared container's connections (#2980): each starts two services.
[assembly: ParallelLimiter<ContainerConnectionLimit>]
