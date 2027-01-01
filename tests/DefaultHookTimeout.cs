// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using TUnit.Core;
using TUnit.Core.Interfaces;

[assembly: Whizbang.Tests.Shared.HooksOutlastContainerStartsAttribute]

namespace Whizbang.Tests.Shared;

/// <summary>
/// The least time any TUnit hook of a test project may run before TUnit gives up on it (#3306). Compiled into every test
/// project, samples included (Directory.Build.props), like <c>DefaultTestTimeout.cs</c>.
/// </summary>
/// <remarks>
/// <para>
/// One bound per start: a container or emulator start has its own deadline
/// (<c>Whizbang.Testing.Containers.ReaperFreeContainers.DefaultStartDeadline</c>) and fails naming what it waited for when
/// it passes. A hook that waits on such a start must never give up first, or the run reports only "Hook '...' exceeded
/// timeout of 300000ms" while the start itself was still within its deadline (seen on a loaded build server, where a
/// dedicated Postgres server took longer than TUnit's five-minute default hook timeout).
/// </para>
/// <para>
/// TUnit bounds a hook by the closest <c>[Timeout]</c> on the hook, its class or its assembly, a class's test timeout
/// included, else by its default hook timeout. Every one of those is raised to <see cref="Floor"/> here, so no hook bound
/// in any test project is shorter than the starts it may wait on.
/// </para>
/// </remarks>
internal static class DefaultHookTimeout {
  /// <summary>
  /// The start deadline every container start uses by default, in minutes:
  /// <c>ReaperFreeContainers.DefaultStartDeadline</c>, which Whizbang.Testing.Tests holds equal to it.
  /// </summary>
  internal const int START_DEADLINE_MINUTES = 15;

  /// <summary>
  /// How many bounded starts one hook may wait on in a row: an image pull and then the start, or a server and then a
  /// pooler in front of it.
  /// </summary>
  internal const int STARTS_PER_HOOK = 2;

  /// <summary>The hook's own work after its starts (a schema, a seed), in minutes.</summary>
  internal const int HOOK_WORK_MINUTES = 5;

  /// <summary>The least time a hook may run: every start it waits on reports its own failure first.</summary>
  internal static TimeSpan Floor => TimeSpan.FromMinutes((START_DEADLINE_MINUTES * STARTS_PER_HOOK) + HOOK_WORK_MINUTES);

  /// <summary>
  /// The timeout a hook runs under: <paramref name="declared"/> (its own, its class's or its assembly's
  /// <c>[Timeout]</c>) when that is at least <see cref="Floor"/>, else the floor. No declared timeout means TUnit's
  /// five-minute default, so the floor too.
  /// </summary>
  internal static TimeSpan RaiseToFloor(TimeSpan? declared) => declared is { } timeout && timeout >= Floor ? timeout : Floor;
}

/// <summary>
/// Raises every hook of the assembly to <see cref="DefaultHookTimeout.Floor"/> as TUnit registers it (#3306). Applied to
/// every test assembly by <c>tests/DefaultHookTimeout.cs</c> itself, so no project or hook opts in.
/// </summary>
/// <remarks>
/// TUnit runs the hook-registration receivers it finds on the hook, its class and its assembly in <see cref="Order"/>;
/// this one runs last, after <see cref="TimeoutAttribute"/> has set whatever timeout was declared.
/// </remarks>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class HooksOutlastContainerStartsAttribute : Attribute, IHookRegisteredEventReceiver {
  /// <inheritdoc />
  public int Order => int.MaxValue;

  /// <inheritdoc />
  public ValueTask OnHookRegistered(HookRegisteredContext context) {
    context.Timeout = DefaultHookTimeout.RaiseToFloor(context.Timeout);
    return default;
  }
}
