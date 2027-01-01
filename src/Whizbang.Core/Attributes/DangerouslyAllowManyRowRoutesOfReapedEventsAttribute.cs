// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.Attributes;

/// <summary>
/// Explicit, in-code opt-in that silences <c>WHIZ203</c> on a keyed perspective that routes a <c>[Superseding]</c> or
/// ephemeral event to many rows (<c>IRouteMany</c>). Applying it is a decision: you accept that maintenance may delete
/// an older such event, so a rebuild or a rewind replays the stream without it and the rows it changed come out as if it
/// had never happened.
/// </summary>
/// <remarks>
/// <para>
/// A many-row change is not the whole state of anything: it changes whichever rows match its predicate when it runs.
/// Dropping an older one, which is what superseding and ephemeral reaping do, changes what a replay derives. With this
/// attribute the reapers treat the perspective's many-row routes as they treat any other consumer's and may reap the
/// event; without it they keep every event a keyed perspective routes to many rows.
/// </para>
/// <para>
/// The name is intentionally long and alarming, like <see cref="DangerouslyAllowMixedEphemeralAndSourcedEventsAttribute"/>:
/// nobody types it by accident, it shows up in code review as a named choice, and it is trivially greppable. The analyzer
/// matches it by simple name, so it holds even when the attribute does not bind.
/// </para>
/// </remarks>
/// <docs>operations/diagnostics/whiz203</docs>
/// <tests>tests/Whizbang.Generators.Tests/Analyzers/KeyedPerspectiveAnalyzerTests.cs:AManyRowRouteOfAReapedEvent_ReportsWHIZ203_UnlessDangerouslyAllowedAsync</tests>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class DangerouslyAllowManyRowRoutesOfReapedEventsAttribute : Attribute;
