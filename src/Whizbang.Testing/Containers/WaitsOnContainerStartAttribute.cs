// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Testing.Containers;

/// <summary>
/// Marks a method that waits on a container start bounded by <see cref="ReaperFreeContainers.DefaultStartDeadline"/>
/// (#3309). The build (WHIZ616) follows it to every test whose body can reach it and requires
/// <see cref="ContainerStartTimeoutAttribute"/> there, so no test times out before the start it waits on can fail.
/// </summary>
/// <remarks>
/// Needed only where the wait itself is written: a method that calls a marked one is found without it, as long as it is
/// in the test project. A helper in an assembly of its own that waits on a start carries the attribute too.
/// </remarks>
/// <tests>tests/Whizbang.Testing.Tests/Containers/ContainerStartTimeoutAttributeTests.cs</tests>
[AttributeUsage(AttributeTargets.Method)]
public sealed class WaitsOnContainerStartAttribute : Attribute;
