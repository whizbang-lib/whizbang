// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The runner knows which event types can never change the row, so a live batch of only those writes none. An Apply that
/// returns no change on a condition is not one: its answer depends on the row, so the row must record its event.
/// </summary>
/// <docs>fundamentals/perspectives/perspectives-with-actions</docs>
[Category("Generators")]
public class PerspectiveRunnerNeverChangingEventTests {
  private const string TEMPLATE = """
using Whizbang.Core;
using Whizbang.Core.Perspectives;
using System;

namespace TestNamespace {
  public record OpenedEvent : IEvent {
    [StreamId] public Guid Id { get; init; }
  }

  public record ClosedEvent : IEvent {
    [StreamId] public Guid Id { get; init; }
    public bool Hard { get; init; }
  }

  public record AccountModel {
    [StreamId] public Guid Id { get; init; }
    public string Status { get; init; } = "";
  }

  public class AccountPerspective :
      IPerspectiveFor<AccountModel, OpenedEvent>,
      IPerspectiveWithActionsFor<AccountModel, ClosedEvent> {
    public AccountModel Apply(AccountModel currentData, OpenedEvent @event) => currentData with { Status = "open" };

    __CLOSED_APPLY__
  }
}
""";

  private const string NEVER_CHANGING_SET = "=> @event is global::TestNamespace.ClosedEvent";

  [Test]
  [RequiresAssemblyFiles()]
  [Arguments("public ApplyResult<AccountModel> Apply(AccountModel currentData, ClosedEvent @event) => ApplyResult<AccountModel>.None();")]
  [Arguments("public ApplyResult<AccountModel> Apply(AccountModel currentData, ClosedEvent @event) { return ApplyResult<AccountModel>.None(); }")]
  [Arguments("public ApplyResult<AccountModel> Apply(AccountModel currentData, ClosedEvent @event) => ModelAction.None;")]
  [Arguments("public ApplyResult<AccountModel> Apply(AccountModel currentData, ClosedEvent @event) => (null, ModelAction.None);")]
  public async Task AnApplyThatCanOnlyReturnNoChange_IsANeverChangingEventAsync(string closedApply) =>
    await Assert.That(_runnerFor(closedApply)).Contains($"protected override bool NeverChangesTheRow(global::Whizbang.Core.IEvent @event) {NEVER_CHANGING_SET}");

  [Test]
  [RequiresAssemblyFiles()]
  [Arguments("public ApplyResult<AccountModel> Apply(AccountModel currentData, ClosedEvent @event) => @event.Hard ? ApplyResult<AccountModel>.Purge() : ApplyResult<AccountModel>.None();")]
  [Arguments("public ApplyResult<AccountModel> Apply(AccountModel currentData, ClosedEvent @event) { if (@event.Hard) { return ApplyResult<AccountModel>.Purge(); } return ApplyResult<AccountModel>.None(); }")]
  [Arguments("public ApplyResult<AccountModel> Apply(AccountModel currentData, ClosedEvent @event) => ApplyResult<AccountModel>.Purge();")]
  [Arguments("public ApplyResult<AccountModel> Apply(AccountModel currentData, ClosedEvent @event) => ApplyResult<AccountModel>.Update(currentData);")]
  [Arguments("public ApplyResult<AccountModel> Apply(AccountModel currentData, ClosedEvent @event) => (currentData, ModelAction.None);")]
  public async Task AnApplyThatMightChangeTheRow_IsNotOneAsync(string closedApply) =>
    await Assert.That(_runnerFor(closedApply)).DoesNotContain("protected override bool NeverChangesTheRow(");

  private static string _runnerFor(string closedApply) {
    var result = GeneratorTestHelper.RunGenerator<PerspectiveRunnerGenerator>(TEMPLATE.Replace("__CLOSED_APPLY__", closedApply));
    return GeneratorTestHelper.GetRunnerSource(result, "AccountPerspectiveRunner.g.cs")!;
  }
}
