// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Generic;

namespace Whizbang.Core.Messaging;

/// <summary>
/// The author registry: the one answer to "what does this service write", the counterpart of
/// <see cref="IConsumerRegistry"/> (#2059). Readers ask it rather than derive their own copy.
/// </summary>
/// <remarks>
/// <para>
/// Today it lists the commands and events this service's receptors return, unwrapped the way the cascade unwraps a
/// response: tuple elements (nested tuples too), array and collection elements, <c>Routed&lt;T&gt;</c> and nullable
/// values (#2900). A message built and dispatched at runtime is not in it, so a reader that must hold for every write
/// keeps a per-message check as well.
/// </para>
/// <para>
/// The default implementation is the source-generated registry (<see cref="WhizbangReceptorRegistryQueryAdapter"/>),
/// scoped to the host's own service like the consumed set.
/// </para>
/// </remarks>
/// <docs>extending/internals/receptor-registry-query#what-a-service-writes</docs>
/// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryWrittenMessagesTests.cs</tests>
public interface IAuthorRegistry {
  /// <summary>
  /// The message types this service writes, known at compile time, in the assembly-qualified wire form, deduplicated and
  /// in ordinal order.
  /// </summary>
  /// <remarks>
  /// <see langword="null"/> means the registry cannot say, and it is the default for implementations that predate the
  /// question. A reader checks what it can know and leaves the rest to its per-message backstop.
  /// </remarks>
  /// <returns>The written message types, or <see langword="null"/> when they cannot be known.</returns>
  /// <tests>tests/Whizbang.Core.Tests/Generated/WhizbangReceptorRegistryQueryWrittenMessagesTests.cs:ARegistryThatPredatesTheQuestion_AnswersUnknownAsync</tests>
  IReadOnlyList<string>? GetWrittenMessageTypes() => null;
}
