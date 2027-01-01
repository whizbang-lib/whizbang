// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// Runs a test's protected serialization as a flow of its own, synchronously on the calling thread: the keys the work
/// names with <c>ProtectedDocuments.Use</c>, and any key lease scope it enters, stay inside it, as they stay inside the
/// pipeline's own flow, and no other test sees them. What a second thread gave these tests, without one.
/// </summary>
internal static class ProtectedFlow {
  /// <summary>Runs <paramref name="work"/> in a copy of the current execution context and returns its result.</summary>
  public static T Run<T>(Func<T> work) {
    var context = ExecutionContext.Capture() ?? throw new InvalidOperationException("The execution context does not flow here.");
    var result = default(T);
    using (var copy = context.CreateCopy()) {
      ExecutionContext.Run(copy, _ => result = work(), null);
    }
    return result!;
  }
}
