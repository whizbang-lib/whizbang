// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Commands.System;
using Whizbang.Core.RunControl;
using Whizbang.Core.RunRequests;
using Whizbang.Core.Security;
using Whizbang.Core.ValueObjects;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.RunRequests;

/// <summary>
/// #3290: the instance that receives a run-now command records its request: once per request id, refused with its reason
/// when this service will not run it (an unknown name by name, a paused or standing-down instance, the authorizer), and
/// otherwise waiting for the duty holder, with the local worker woken for a request tick.
/// </summary>
/// <docs>operations/infrastructure/run-on-demand#how-a-request-runs</docs>
/// <code-under-test>src/Whizbang.Core/RunRequests/RunRequestIntake.cs</code-under-test>
/// <code-under-test>src/Whizbang.Core/Commands/System/RunNowCommands.cs</code-under-test>
[Category("Workers")]
public sealed class RunRequestIntakeTests {
  private static readonly Guid _request = Guid.Parse("01000000-0000-0000-0000-000000000001");

  [Test]
  public async Task ACommand_IsRecordedPending_UnderItsRequestId_AndWakesTheLocalWorkerAsync() {
    await using var host = new RunRequestHost(s => s.AddMaintenanceStep<AlphaStep>());

    var submitted = await host.Intake.SubmitAsync(
      new RunMaintenanceNowCommand(["perform_maintenance", AlphaStep.NAME]) {
        RequestId = _request,
        Reason = "confirm a fix",
        RequestedBy = "operator-a",
        ReportBack = true,
      }, CancellationToken.None);

    await Assert.That(submitted!.Recorded).IsTrue();
    var row = host.Store.Row(_request);
    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Pending);
    await Assert.That(row.Kind).IsEqualTo(RunRequestKinds.MAINTENANCE);
    await Assert.That(row.Targets).IsEquivalentTo([AlphaStep.NAME, "perform_maintenance"])
      .Because("the names are stored sorted, so the same work coalesces however it was spelled");
    await Assert.That(row.Reason).IsEqualTo("confirm a fix");
    await Assert.That(row.RequestedBy).IsEqualTo("operator-a");
    await Assert.That(row.ReportBack).IsTrue();
    await Assert.That(row.RequestedAt).IsEqualTo(RunRequestHost.Start);
    await Assert.That(row.WaitsForIdleGate).IsTrue().Because("the idle gate stays the default for maintenance");
    await Assert.That(host.Worker.RequestTickPending).IsTrue()
      .Because("the receiving instance wakes its own worker, so a request it can run starts on its next request tick");
  }

  [Test]
  public async Task ARedeliveredCommand_MakesOneRequestAsync() {
    await using var host = new RunRequestHost();
    var command = new RunIntegrityNowCommand(RunNowActionNames.CHECKPOINT) { RequestId = _request };

    var first = await host.Intake.SubmitAsync(command, CancellationToken.None);
    var again = await host.Intake.SubmitAsync(command, CancellationToken.None);

    await Assert.That(first!.Recorded).IsTrue();
    await Assert.That(again!.Recorded).IsFalse().Because("a redelivered command finds its request already recorded");
    await Assert.That(host.Store.Rows).Count().IsEqualTo(1);
  }

  [Test]
  public async Task ACommandWithoutARequestId_IsKeyedByItsMessageIdAsync() {
    await using var host = new RunRequestHost();
    var messageId = MessageId.New();
    var previous = MessageContextAccessor.CurrentContext;
    MessageContextAccessor.CurrentContext = new MessageContext { MessageId = messageId };
    try {
      await host.Intake.SubmitAsync(new RunWorkerNowCommand([RunNowActionNames.DEAD_LETTER_RECOVERY]), CancellationToken.None);
    } finally {
      MessageContextAccessor.CurrentContext = previous;
    }

    await Assert.That(host.Store.Rows.Single().RequestId).IsEqualTo(messageId.Value)
      .Because("the message id is what a redelivery carries again, so it keys the one request");
  }

  [Test]
  public async Task ACommandOutsideAMessage_IsKeyedByAFreshIdAsync() {
    await using var host = new RunRequestHost();
    var previous = MessageContextAccessor.CurrentContext;
    MessageContextAccessor.CurrentContext = null;
    try {
      await host.Intake.SubmitAsync(new RunWorkerNowCommand([RunNowActionNames.DEAD_LETTER_RECOVERY]), CancellationToken.None);
    } finally {
      MessageContextAccessor.CurrentContext = previous;
    }

    await Assert.That(host.Store.Rows.Single().RequestId).IsNotEqualTo(Guid.Empty);
  }

  [Test]
  public async Task UnknownNames_AreRefusedByName_AndTheRefusalIsRecordedAsync() {
    await using var host = new RunRequestHost();

    var row = await host.SubmitAsync(RunRequestHost.Maintenance(_request, "perform_maintenance", "no-such-task", "nor-this"));

    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(row.Error!).Contains("no-such-task, nor-this").Because("each unknown name is refused by name");
    await Assert.That(row.Error!).Contains("registered: retention_settings_sync").Because("the refusal says what is registered");
    await Assert.That(row.CompletedAt).IsEqualTo(RunRequestHost.Start);
    await Assert.That(host.Store.Doorbells).IsEqualTo(0).Because("a refused request wakes no one");
    await Assert.That(host.IntakeLogger.Saw("refused")).IsTrue();
  }

  [Test]
  public async Task Names_AreMatchedWithoutRegardToCase_AndStoredAsRegisteredAsync() {
    await using var host = new RunRequestHost();

    var row = await host.SubmitAsync(RunRequestHost.Integrity(_request, "  Deep-Audit "));

    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Pending);
    await Assert.That(row.Targets).IsEquivalentTo([RunNowActionNames.DEEP_AUDIT]);
  }

  [Test]
  public async Task AnIntegrityOrWorkerRequestNamingNothing_IsRefused_AndAMaintenanceOneRunsEverythingAsync() {
    await using var host = new RunRequestHost();

    var integrity = await host.SubmitAsync(RunRequestHost.Integrity(_request, " "));
    var maintenance = await host.SubmitAsync(RunRequestHost.Maintenance(Guid.Parse("01000000-0000-0000-0000-000000000002")));

    await Assert.That(integrity.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(integrity.Error!).Contains("names what to run");
    await Assert.That(maintenance.Status).IsEqualTo(RunRequestStatus.Pending);
    await Assert.That(maintenance.Targets).IsEmpty().Because("a maintenance request that names nothing runs every task and step");
  }

  [Test]
  public async Task AKindNothingRegisters_IsRefusedAsync() {
    await using var host = new RunRequestHost();

    var row = await host.SubmitAsync(new RunRequestSubmission { RequestId = _request, Kind = "application-kind", Targets = ["x"] });

    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(row.Error!).Contains("no run request kind 'application-kind'");
  }

  [Test]
  public async Task MoreNamesThanTheLimit_AreRefusedAsync() {
    await using var host = new RunRequestHost(configuration: new() { ["Whizbang:RunRequests:MaxTargets"] = "2" });

    var row = await host.SubmitAsync(RunRequestHost.Maintenance(_request, "perform_maintenance", "operational_retention", "stuck_row_sentinel"));

    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(row.Error!).Contains("more than Whizbang:RunRequests:MaxTargets (2)");
  }

  [Test]
  public async Task WhileRunRequestsAreDisabled_EveryRequestIsRefusedAsync() {
    await using var host = new RunRequestHost(configuration: new() { ["Whizbang:RunRequests:Enabled"] = "false" });

    var row = await host.SubmitAsync(RunRequestHost.Maintenance(_request));

    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(row.Error!).Contains("run requests are disabled");
  }

  [Test]
  [Arguments(RunHaltReason.Pause, "processing is paused")]
  [Arguments(RunHaltReason.StandDown, "stands down")]
  [Arguments(RunHaltReason.Stop, "is stopping")]
  public async Task AHaltedInstance_RefusesWithWhyAsync(RunHaltReason reason, string why) {
    await using var host = new RunRequestHost(s => s.AddSingleton<IWhizbangRunController>(new HaltedController(reason)));

    var row = await host.SubmitAsync(RunRequestHost.Maintenance(_request));

    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(row.Error!).Contains(why);
  }

  [Test]
  public async Task AClosedRunPermit_RefusesAsync() {
    var permit = new WhizbangRunPermit();
    await permit.ChangeAsync(RunState.Paused, CancellationToken.None);
    await using var host = new RunRequestHost(s => s.AddSingleton(permit));

    var row = await host.SubmitAsync(RunRequestHost.Maintenance(_request));

    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(row.Error!).Contains("processing is paused");
  }

  [Test]
  public async Task ARunningInstance_WithARunController_AcceptsAsync() {
    await using var host = new RunRequestHost(s => {
      s.AddSingleton<IWhizbangRunController>(new HaltedController(null));
      s.AddSingleton(new WhizbangRunPermit());
    });

    var row = await host.SubmitAsync(RunRequestHost.Maintenance(_request));

    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Pending);
  }

  [Test]
  public async Task AnOrigin_IsAcceptedOnlyByAChecksThatCanBeLimitedToOneAsync() {
    await using var host = new RunRequestHost();
    var origin = Guid.Parse("0a000000-0000-0000-0000-00000000000a");

    var audit = await host.SubmitAsync(RunRequestHost.Integrity(_request, RunNowActionNames.DEEP_AUDIT) with { OriginServiceId = origin });
    var checkpoint = await host.SubmitAsync(
      RunRequestHost.Integrity(Guid.Parse("01000000-0000-0000-0000-000000000002"), RunNowActionNames.CHECKPOINT) with { OriginServiceId = origin });
    var maintenance = await host.SubmitAsync(
      RunRequestHost.Maintenance(Guid.Parse("01000000-0000-0000-0000-000000000003")) with { OriginServiceId = origin });

    await Assert.That(audit.Status).IsEqualTo(RunRequestStatus.Pending);
    await Assert.That(audit.OriginServiceId).IsEqualTo(origin);
    await Assert.That(checkpoint.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(checkpoint.Error!).Contains("cannot be limited to an origin service: checkpoint");
    await Assert.That(maintenance.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(maintenance.Error!).Contains("a maintenance request cannot be limited to an origin service");
  }

  [Test]
  public async Task AnAuthorizerThatRejects_RecordsTheRequestRefused_WithItsReasonAsync() {
    await using var host = new RunRequestHost(s => s.AddRunRequestAuthorizer<RejectingAuthorizer>());

    var row = await host.SubmitAsync(RunRequestHost.Maintenance(_request));

    await Assert.That(row.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(row.Error!).Contains("refused by the run request authorizer: only the platform team runs maintenance");
  }

  [Test]
  public async Task TheDefaultAuthorizer_AllowsEveryRequestAsync() {
    var authorizer = new DefaultRunRequestAuthorizer();

    var answer = await authorizer.AuthorizeAsync(RunRequestHost.Maintenance(_request), CancellationToken.None);

    await Assert.That(answer.Allowed).IsTrue();
    await Assert.That(answer.Reason).IsNull();
    await Assert.That(async () => await authorizer.AuthorizeAsync(null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => RunRequestAuthorization.Reject(" ")).Throws<ArgumentException>();
  }

  [Test]
  public async Task ARefusalThatAsksForIt_PublishesItsCompletion_AndOneThatDoesNotPublishesNothingAsync() {
    await using var host = new RunRequestHost();

    await host.SubmitAsync(RunRequestHost.Maintenance(_request, "nope") with { ReportBack = true });
    await host.SubmitAsync(RunRequestHost.Maintenance(Guid.Parse("01000000-0000-0000-0000-000000000002"), "nope"));

    var completed = host.Completions.Single();
    await Assert.That(completed.RequestId).IsEqualTo(_request);
    await Assert.That(completed.Status).IsEqualTo(RunRequestStatus.Refused);
    await Assert.That(completed.Error!).Contains("nope");
    await Assert.That(completed.ServiceName).IsEqualTo("run-request-service");
  }

  [Test]
  public async Task ARequestForOpenWork_CoalescesWithIt_AndRingsNoSecondDoorbellAsync() {
    await using var host = new RunRequestHost();

    var first = await host.SubmitAsync(RunRequestHost.Integrity(_request, RunNowActionNames.DEEP_AUDIT));
    var second = await host.SubmitAsync(RunRequestHost.Integrity(Guid.Parse("01000000-0000-0000-0000-000000000002"), "deep-audit"));

    await Assert.That(second.CoalescedInto).IsEqualTo(first.RequestId);
    await Assert.That(host.Store.Doorbells).IsEqualTo(1);
    await Assert.That(host.IntakeLogger.Saw("coalesced with open request")).IsTrue();
  }

  [Test]
  public async Task AMaintenanceRequestThatPassesOverTheGate_DoesNotWaitForItAsync() {
    await using var host = new RunRequestHost();

    var row = await host.SubmitAsync(RunRequestHost.Maintenance(_request) with { SkipIdleGate = true });

    await Assert.That(row.WaitsForIdleGate).IsFalse();
    await Assert.That(row.SkipIdleGate).IsTrue();
  }

  [Test]
  public async Task WithNoStoreRegistered_NothingIsRecorded_AndTheCallerIsToldAsync() {
    var services = new ServiceCollection();
    var logger = new EntryLogger<RunRequestIntake>();
    services.AddSingleton<Microsoft.Extensions.Logging.ILogger<RunRequestIntake>>(logger);
    services.AddWhizbangRunRequests();
    await using var provider = services.BuildServiceProvider();

    var submitted = await provider.GetRequiredService<RunRequestIntake>().SubmitAsync(RunRequestHost.Maintenance(_request), CancellationToken.None);

    await Assert.That(submitted).IsNull();
    await Assert.That(logger.Saw("no run request store is registered")).IsTrue();
  }

  [Test]
  public async Task AHostWithNoClockLoggerOrWorker_StillRecordsTheRequest_OnTheSystemClockAsync() {
    var services = new ServiceCollection();
    var store = new InMemoryRunRequestStore();
    services.AddSingleton<IRunRequestStore>(store);
    services.AddWhizbangRunRequests();
    await using var provider = services.BuildServiceProvider();
    var before = DateTimeOffset.UtcNow; // review-checks:allow the test covers the fallback to the system clock when no TimeProvider is registered; it asserts only that the stamp is not earlier than the call

    var submitted = await provider.GetRequiredService<RunRequestIntake>().SubmitAsync(RunRequestHost.Maintenance(_request), CancellationToken.None);

    await Assert.That(submitted!.Request.Status).IsEqualTo(RunRequestStatus.Pending);
    await Assert.That(submitted.Request.RequestedAt).IsGreaterThanOrEqualTo(before);
  }

  [Test]
  public async Task TheIntake_RefusesNullsAsync() {
    await using var host = new RunRequestHost();

    await Assert.That(() => host.Intake.SubmitAsync((IRunNowCommand)null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => host.Intake.SubmitAsync((RunRequestSubmission)null!, CancellationToken.None)).Throws<ArgumentNullException>();
    await Assert.That(() => new RunRequestIntake(null!, host.IntakeLogger)).Throws<ArgumentNullException>();
    await Assert.That(() => new RunRequestIntake(host.Provider, null!)).Throws<ArgumentNullException>();
  }

  private sealed class RejectingAuthorizer : IRunRequestAuthorizer {
    public ValueTask<RunRequestAuthorization> AuthorizeAsync(RunRequestSubmission submission, CancellationToken cancellationToken) =>
      ValueTask.FromResult(RunRequestAuthorization.Reject("only the platform team runs maintenance"));
  }

  private sealed class HaltedController(RunHaltReason? reason) : IWhizbangRunController {
    public WhizbangRunPermit Permit { get; } = new();
    public RunHaltReason? HaltedFor => reason;
    public IReadOnlyCollection<RunHaltReason> GetHaltedReasons() => reason is { } r ? [r] : [];
    public Task HaltAsync(RunHaltReason reason, CancellationToken cancellationToken) => Task.CompletedTask;
    public Task ResumeAsync(RunHaltReason reason, CancellationToken cancellationToken) => Task.CompletedTask;
  }
}
