// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Messaging;

/// <summary>
/// Declares that a receptor does long work, and how it is run (#3427, #3433).
/// </summary>
/// <remarks>
/// <para>
/// A received message's inbox row stays leased to the instance handling it while its inline receptors run, and the
/// lease is renewed a limited number of times (<c>Whizbang:Workers:LeaseHandle:MaxRenewalsPerWork</c>, about twenty
/// minutes at the defaults). Past that the handler's token is canceled, the attempt fails and the message is retried.
/// A receptor declared <see cref="LongRunningExecution.Inline"/> states its own maximum instead: the lease is renewed
/// for up to <see cref="MaxDuration"/>, and the token is canceled when that is reached. When several declared
/// receptors handle one message, the largest maximum governs.
/// </para>
/// <para>
/// <see cref="MaxDuration"/> is required and positive; there is no way to say "no maximum", so a handler that never
/// returns is still stopped and retried. The work must be safe to run again from the start, as any receptor's must.
/// </para>
/// </remarks>
/// <example>
/// <code>
/// [LongRunning(LongRunningExecution.Inline, MaxDuration = "02:00:00")]
/// public sealed class RebuildCatalogReceptor : IReceptor&lt;RebuildCatalog&gt; {
///   public async ValueTask HandleAsync(RebuildCatalog message, CancellationToken cancellationToken = default) {
///     // Long work; honors cancellationToken, which is canceled two hours after the stage started.
///   }
/// }
/// </code>
/// </example>
/// <param name="execution">How the receptor is run.</param>
/// <docs>fundamentals/receptors/long-running-receptors</docs>
/// <tests>tests/Whizbang.Core.Unit.Messaging.Tests/Messaging/LongRunningDeclarationTests.cs</tests>
/// <tests>tests/Whizbang.Generators.Tests/ReceptorDiscoveryGeneratorLongRunningTests.cs</tests>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class LongRunningAttribute(LongRunningExecution execution) : Attribute {
  /// <summary>How the receptor is run.</summary>
  public LongRunningExecution Execution { get; } = execution;

  /// <summary>
  /// The longest the receptor may run, as a <see cref="TimeSpan"/> text (for example <c>02:00:00</c>). Required for
  /// <see cref="LongRunningExecution.Inline"/> and positive; the build reports a declaration without it (WHIZ904).
  /// </summary>
  public string? MaxDuration { get; set; }
}
