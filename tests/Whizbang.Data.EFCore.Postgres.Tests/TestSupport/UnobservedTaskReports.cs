// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Logging;
using Whizbang.Core.Observability;
using Whizbang.Core.RunControl;
using Whizbang.Testing.Async;

namespace Whizbang.Data.EFCore.Postgres.Tests.TestSupport;

/// <summary>
/// The log entries every live host writes for a faulted task nobody observed, and a way to cause one (#3149).
/// </summary>
/// <remarks>
/// The runtime raises that event for the whole process when it collects the task, whichever test abandoned it and
/// however long ago, and says only what was thrown. A host that logs it cannot know whether the task was its own, so a
/// test that asserts what its own host logged leaves these entries out: with them in, it fails on whatever another test
/// of the run left behind. A host writes one (#3337): through <see cref="UnobservedExceptionDiagnostics"/> where the worker
/// pipeline registers it, and through the exit path (<see cref="WhizbangInstanceExit"/>) otherwise.
/// </remarks>
internal static class UnobservedTaskReports {
  /// <summary>Whether a log entry reports an unobserved task exception, which may be any test's.</summary>
  public static bool Is(string category, EventId eventId) =>
    category == typeof(UnobservedExceptionDiagnostics).FullName
    || (category == typeof(WhizbangInstanceExit).FullName && eventId == WhizbangInstanceExit.UnobservedTaskEventId);

  /// <summary>
  /// Abandons a faulted task, as another test of the process may, and has the runtime report it: every live host has
  /// logged it when this returns. The task is made on a thread that has ended before the collection, so nothing still
  /// holds it, and the runtime raises the event from the finalizer the collection waits for.
  /// </summary>
  public static void Raise(string message) {
    var abandoning = new Thread(() => _ = Task.FromException(new InvalidOperationException(message)));
    abandoning.Start();
    abandoning.Join();
    ReleaseCheck.Collect();
  }
}
