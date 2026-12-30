// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core.Hooks;
using Whizbang.Testing.Containers;
using Whizbang.Tests.Shared;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// One bound per start (#3306): no hook of a test project gives up before a container start it waits on can report its
/// own failure. On a loaded build server a class hook that started a dedicated Postgres server failed with "Hook
/// 'ProvisionAsync' exceeded timeout of 300000ms", TUnit's default hook timeout, while the server's own start deadline
/// was fifteen minutes. Each case reads the timeout TUnit itself registered for a real hook of this assembly.
/// </summary>
/// <code-under-test>tests/DefaultHookTimeout.cs</code-under-test>
public class DefaultHookTimeoutTests {
  [Test]
  public async Task TheFloor_OutlastsTwoStartsInARow_AndTheHooksOwnWorkAsync() {
    await Assert.That(TimeSpan.FromMinutes(DefaultHookTimeout.START_DEADLINE_MINUTES))
      .IsEqualTo(ReaperFreeContainers.DefaultStartDeadline)
      .Because("the floor is derived from the start deadline every container start uses by default");
    await Assert.That(DefaultHookTimeout.Floor)
      .IsGreaterThan(ReaperFreeContainers.DefaultStartDeadline * DefaultHookTimeout.STARTS_PER_HOOK);
  }

  [Test]
  public async Task AHookWithNoTimeoutOfItsOwn_RunsUnderTheFloor_NotTunitsFiveMinuteDefaultAsync() =>
    await Assert.That(RegisteredTimeoutOf(typeof(DefaultHookTimeoutTests))).IsEqualTo(DefaultHookTimeout.Floor);

  /// <summary>Its class hook runs before this class's first test, which is when TUnit registers the hook's timeout.</summary>
  [Before(Class)]
  public static Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  /// <summary>
  /// The timeout TUnit registered for <paramref name="type"/>'s one class hook. Called from a test of that class, after
  /// the hook has run, which is when TUnit registers it.
  /// </summary>
  internal static TimeSpan? RegisteredTimeoutOf(Type type) {
    BeforeClassHookMethod hook = Sources.BeforeClassHooks[type].Single().Materialize();
    return hook.Timeout;
  }
}

/// <summary>
/// #3306: TUnit bounds a hook by its class's <c>[Timeout]</c> too. A class whose tests have one second has its class hook
/// raised to the floor, not cut off at one second.
/// </summary>
[Timeout(1_000)]
public class DefaultHookTimeoutClassTimeoutTests {
  [Before(Class)]
  public static Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  [Test]
  public async Task AClassTimeoutShorterThanTheFloor_IsRaisedToItForTheClassHooksAsync(CancellationToken cancellationToken) =>
    await Assert.That(DefaultHookTimeoutTests.RegisteredTimeoutOf(typeof(DefaultHookTimeoutClassTimeoutTests))).IsEqualTo(DefaultHookTimeout.Floor);
}

/// <summary>A hook that declares a longer timeout than the floor keeps it.</summary>
public class DefaultHookTimeoutLongHookTests {
  /// <summary>An hour, as declared on the hook below.</summary>
  internal static readonly TimeSpan Declared = TimeSpan.FromHours(1);

  [Before(Class)]
  [Timeout(3_600_000)]
  public static Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

  [Test]
  public async Task AHookTimeoutLongerThanTheFloor_IsKeptAsync() =>
    await Assert.That(DefaultHookTimeoutTests.RegisteredTimeoutOf(typeof(DefaultHookTimeoutLongHookTests))).IsEqualTo(Declared);
}
