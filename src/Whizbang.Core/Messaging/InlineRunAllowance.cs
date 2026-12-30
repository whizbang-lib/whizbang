// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// What a dispatch that holds a lease lets a stage tell it (#3427): the stage is about to run a receptor declared
/// long-running, so the work may run for the stated maximum instead of the default renewal cap.
/// </summary>
/// <docs>fundamentals/receptors/long-running-receptors</docs>
/// <tests>tests/Whizbang.Core.Unit.Workers.Tests/Workers/InboxDispatchWorkerLongHandlerLeaseTests.cs</tests>
internal interface IInlineRunBudget {
  /// <summary>Allows the dispatch of <paramref name="workId"/> to run for <paramref name="maxDuration"/> from now.</summary>
  /// <param name="workId">The row being dispatched.</param>
  /// <param name="maxDuration">The largest maximum the stage's declared receptors state; above zero.</param>
  void Allow(Guid workId, TimeSpan maxDuration);
}

/// <summary>
/// The allowance a lifecycle context carries to the invoker (<see cref="LifecycleExecutionContext.RunAllowance"/>): the
/// dispatch to tell, and the row it is dispatching. A value, so a dispatch with no declared receptor allocates nothing
/// for it.
/// </summary>
/// <param name="Budget">The dispatch that holds the row's lease.</param>
/// <param name="WorkId">The row being dispatched.</param>
/// <docs>fundamentals/receptors/long-running-receptors</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/ReceptorInvokerLongRunningTests.cs</tests>
internal readonly record struct InlineRunAllowance(IInlineRunBudget Budget, Guid WorkId);
