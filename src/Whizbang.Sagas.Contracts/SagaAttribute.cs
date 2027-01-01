// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core;

namespace Whizbang.Sagas;

/// <summary>
/// Marks a partial class as a saga. The
/// <c>Whizbang.Sagas.Generators</c> source generator picks up the
/// marked type and emits, into a sibling <c>.g.cs</c> file, nine
/// nested event classes, a typed <c>Service : BaseSagaService&lt;...&gt;</c>
/// with factory overrides, and an <c>Add{ClassName}()</c> DI extension.
/// </summary>
/// <remarks>
/// Use this form when no project-wide event base is needed —
/// generated event classes inherit
/// <see cref="SagaEventBase"/> (Whizbang's minimal <see cref="IEvent"/>
/// implementation). Consumers with their own event hierarchy supply
/// it via <see cref="SagaAttribute{TEventBase}"/>.
/// </remarks>
/// <remarks>Constructs the attribute with the saga's name.</remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class SagaAttribute(string sagaName) : Attribute {

  /// <summary>Saga name (matches the value emitted as the <c>SagaName</c> const on the marked class).</summary>
  public string SagaName { get; } = sagaName;

  /// <summary>When false, the generator omits <c>HookStartedEvent</c> / <c>HookCompletedEvent</c> and stubs the hook factory overrides to throw.</summary>
  public bool IncludeHooks { get; init; } = true;

  /// <summary>When false, the generator omits the <c>Service</c> class and the DI extension — consumers write a custom <c>Service</c> subclass.</summary>
  public bool GenerateService { get; init; } = true;

  /// <summary>
  /// How long a run of this saga may go without an outcome before it is abandoned: rolled back and closed. Required:
  /// a saga that does not declare it fails the build (WHIZ038), and there is no default.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A duration in the invariant <see cref="TimeSpan"/> constant form, <c>d.hh:mm:ss</c>
  /// (<c>AbandonAfter = "1.00:00:00"</c> for one day, <c>"00:30:00"</c> for thirty minutes), because an attribute
  /// argument cannot be a <see cref="TimeSpan"/>. The saga generator parses it when the project builds and registers
  /// it, so nothing is parsed at run time. It must be greater than zero.
  /// </para>
  /// <para>
  /// Size it from measured run durations: the longest time a run may legitimately take before it should be rolled
  /// back. The deadline is fixed from the run's initiation; a re-drive does not move it.
  /// <c>Whizbang:Sagas:Types:&lt;SagaName&gt;:AbandonAfter</c> may override it per environment.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Sagas/SagaGeneratorAbandonAfterTests.cs:Generator_AbandonAfter_IsRegisteredByTheModuleInitializerAsync</tests>
  public string? AbandonAfter { get; init; }

  /// <summary>
  /// What happens to a closed run's progress once the reclaim grace has passed: <see cref="SagaProgressDisposition.Delete"/>
  /// (the default), <see cref="SagaProgressDisposition.Archive"/> or <see cref="SagaProgressDisposition.Keep"/>.
  /// <c>Whizbang:Sagas:Types:&lt;SagaName&gt;:ProgressDisposition</c> overrides it per environment.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaReclaimGeneratorTests.cs:Generator_ProgressDisposition_IsRegisteredByTheModuleInitializerAsync</tests>
  public SagaProgressDisposition Progress { get; init; } = SagaProgressDisposition.Delete;
}

/// <summary>
/// Generic variant of <see cref="SagaAttribute"/>. Generated event
/// classes inherit <typeparamref name="TEventBase"/> instead of the
/// default <c>SagaEventBase</c> — letting consumers preserve their
/// own event hierarchy (audit metadata, tenant context, notification
/// tags, …) without re-implementing every event class by hand.
/// </summary>
/// <typeparam name="TEventBase">
/// Consumer's event base type. Must be a reference type implementing
/// <see cref="IEvent"/>; the emitted nested event classes derive from
/// it and add the <see cref="ISagaEvent"/>-family interface properties
/// they need.
/// </typeparam>
/// <remarks>Constructs the attribute with the saga's name.</remarks>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
[System.Diagnostics.CodeAnalysis.SuppressMessage("Sonar", "S2326:Unused type parameters should be removed", Justification = "The type argument is what the saga generator reads from the attribute; it carries no data at runtime.")]
public sealed class SagaAttribute<TEventBase>(string sagaName) : Attribute where TEventBase : class, IEvent {

  /// <summary>Saga name (matches the value emitted as the <c>SagaName</c> const on the marked class).</summary>
  public string SagaName { get; } = sagaName;

  /// <summary>When false, the generator omits <c>HookStartedEvent</c> / <c>HookCompletedEvent</c> and stubs the hook factory overrides to throw.</summary>
  public bool IncludeHooks { get; init; } = true;

  /// <summary>When false, the generator omits the <c>Service</c> class and the DI extension — consumers write a custom <c>Service</c> subclass.</summary>
  public bool GenerateService { get; init; } = true;

  /// <summary>
  /// How long a run of this saga may go without an outcome before it is abandoned: rolled back and closed. Required:
  /// a saga that does not declare it fails the build (WHIZ038), and there is no default.
  /// </summary>
  /// <remarks>
  /// <para>
  /// A duration in the invariant <see cref="TimeSpan"/> constant form, <c>d.hh:mm:ss</c>
  /// (<c>AbandonAfter = "1.00:00:00"</c> for one day, <c>"00:30:00"</c> for thirty minutes), because an attribute
  /// argument cannot be a <see cref="TimeSpan"/>. The saga generator parses it when the project builds and registers
  /// it, so nothing is parsed at run time. It must be greater than zero.
  /// </para>
  /// <para>
  /// Size it from measured run durations: the longest time a run may legitimately take before it should be rolled
  /// back. The deadline is fixed from the run's initiation; a re-drive does not move it.
  /// <c>Whizbang:Sagas:Types:&lt;SagaName&gt;:AbandonAfter</c> may override it per environment.
  /// </para>
  /// </remarks>
  /// <docs>fundamentals/sagas/closing-the-books#abandon-timeframe</docs>
  /// <tests>tests/Whizbang.Generators.Tests/Sagas/SagaGeneratorAbandonAfterTests.cs:Generator_AbandonAfter_IsRegisteredByTheModuleInitializerAsync</tests>
  public string? AbandonAfter { get; init; }

  /// <summary>
  /// What happens to a closed run's progress once the reclaim grace has passed: <see cref="SagaProgressDisposition.Delete"/>
  /// (the default), <see cref="SagaProgressDisposition.Archive"/> or <see cref="SagaProgressDisposition.Keep"/>.
  /// <c>Whizbang:Sagas:Types:&lt;SagaName&gt;:ProgressDisposition</c> overrides it per environment.
  /// </summary>
  /// <docs>fundamentals/sagas/closing-the-books#reclaiming-progress</docs>
  /// <tests>tests/Whizbang.Sagas.Tests/Generators/SagaReclaimGeneratorTests.cs:Generator_ProgressDisposition_IsRegisteredByTheModuleInitializerAsync</tests>
  public SagaProgressDisposition Progress { get; init; } = SagaProgressDisposition.Delete;
}
