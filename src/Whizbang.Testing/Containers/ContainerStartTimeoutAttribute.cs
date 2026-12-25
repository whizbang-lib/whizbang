// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core;

namespace Whizbang.Testing.Containers;

/// <summary>
/// The timeout of a test that starts a container in its own body: the start's deadline plus the test's own work, so the
/// test never times out before the start can fail naming what it waited for (#3306).
/// </summary>
/// <param name="workMilliseconds">How long the test's own work may take once its container has started.</param>
/// <tests>tests/Whizbang.Testing.Tests/Containers/ContainerStartTimeoutAttributeTests.cs</tests>
#pragma warning disable S3993 // TUnit refuses an AttributeUsage of its own on a TUnit attribute (TUnit0028); the base's applies
public sealed class ContainerStartTimeoutAttribute(int workMilliseconds) :
  TimeoutAttribute(checked((int)ReaperFreeContainers.DefaultStartDeadline.TotalMilliseconds + workMilliseconds));
#pragma warning restore S3993
