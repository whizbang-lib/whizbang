// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Core.Exceptions;
using Whizbang.Testing.Containers;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// A suite that needs a shared container fails when Docker is there and the container does not become ready, and skips only
/// where Docker is absent, off CI (#3458). A skip there used to let a run that proved nothing report "Passed!".
/// </summary>
public class SharedContainerRequirementTests {
  private const string NEVER_READY = "Could not verify connection after 15 attempts";

  private delegate Task InitializeOrSkip(
    Func<CancellationToken, Task<bool>> isDockerAvailable, Func<CancellationToken, Task> initialize, bool isCi, CancellationToken ct);

  private static InitializeOrSkip _container(string service) => service switch {
    "RabbitMQ" => SharedRabbitMqContainer.InitializeOrSkipAsync,
    "PostgreSQL" => SharedPostgresContainer.InitializeOrSkipAsync,
    _ => throw new ArgumentOutOfRangeException(nameof(service), service, "No such shared container.")
  };

  private static Task<bool> _dockerIsThereAsync(CancellationToken _) => Task.FromResult(true);

  private static Task<bool> _dockerIsAbsentAsync(CancellationToken _) => Task.FromResult(false);

  private static Task _neverReadyAsync(CancellationToken _) => throw new InvalidOperationException(NEVER_READY);

  [Test]
  [Arguments("RabbitMQ", false)]
  [Arguments("RabbitMQ", true)]
  [Arguments("PostgreSQL", false)]
  [Arguments("PostgreSQL", true)]
  public async Task InitializeOrSkip_DockerIsThereAndTheContainerNeverBecomesReady_FailsAndSaysWhyAsync(string service, bool isCi) {
    var thrown = await _thrownByAsync(() => _container(service)(_dockerIsThereAsync, _neverReadyAsync, isCi, CancellationToken.None));

    await Assert.That(thrown).IsTypeOf<InvalidOperationException>();
    await Assert.That(thrown!.Message).Contains(NEVER_READY);
  }

  [Test]
  [Arguments("RabbitMQ")]
  [Arguments("PostgreSQL")]
  public async Task InitializeOrSkip_DockerIsAbsentOffCi_SkipsWithoutStartingAnythingAsync(string service) {
    var thrown = await _thrownByAsync(() => _container(service)(_dockerIsAbsentAsync, _neverReadyAsync, false, CancellationToken.None));

    await Assert.That(thrown).IsTypeOf<SkipTestException>();
    await Assert.That(thrown!.Message).Contains(service);
  }

  [Test]
  [Arguments("RabbitMQ")]
  [Arguments("PostgreSQL")]
  public async Task InitializeOrSkip_DockerIsAbsentOnCi_FailsAsync(string service) {
    var thrown = await _thrownByAsync(() => _container(service)(_dockerIsAbsentAsync, _neverReadyAsync, true, CancellationToken.None));

    await Assert.That(thrown).IsTypeOf<InvalidOperationException>();
    await Assert.That(thrown!.Message).Contains(service);
  }

  [Test]
  [Arguments("RabbitMQ")]
  [Arguments("PostgreSQL")]
  public async Task InitializeOrSkip_TheContainerIsReady_LetsTheTestRunAsync(string service) {
    var started = 0;

    await _container(service)(_dockerIsThereAsync, _ => { started++; return Task.CompletedTask; }, true, CancellationToken.None);

    await Assert.That(started).IsEqualTo(1);
  }

  [Test]
  public async Task IsDockerAvailable_TheCheckIsCanceled_IsNotReadAsNoDockerAsync() {
    // A canceled check says nothing about Docker; read as "no Docker", it would skip the test.
    var thrown = await _thrownByAsync(() => SharedRabbitMqContainer.IsDockerAvailableAsync(
      "/docker", (_, ct) => Task.FromCanceled<ProcessRunner.Result>(ct), new CancellationToken(canceled: true)));

    await Assert.That(thrown).IsAssignableTo<OperationCanceledException>();
  }

  [Test]
  [Arguments(0, true)]
  [Arguments(1, false)]
  public async Task IsDockerAvailable_ReadsTheExitCodeOfDockerInfoAsync(int exitCode, bool expected) {
    var available = await SharedRabbitMqContainer.IsDockerAvailableAsync(
      "/docker", (_, _) => Task.FromResult(new ProcessRunner.Result(exitCode, "", "")), CancellationToken.None);

    await Assert.That(available).IsEqualTo(expected);
  }

  [Test]
  public async Task IsDockerAvailable_NoCliOrOneThatCannotStart_IsNoDockerAsync() {
    static Task<ProcessRunner.Result> cannotStartAsync(string _, CancellationToken ct) => throw new InvalidOperationException("No such file.");

    await Assert.That(await SharedRabbitMqContainer.IsDockerAvailableAsync(null, cannotStartAsync, CancellationToken.None)).IsFalse();
    await Assert.That(await SharedRabbitMqContainer.IsDockerAvailableAsync("/docker", cannotStartAsync, CancellationToken.None)).IsFalse();
  }

  [Test]
  [Arguments("true", true)]
  [Arguments("1", true)]
  [Arguments("True", true)]
  [Arguments("false", false)]
  [Arguments("False", false)]
  [Arguments("0", false)]
  [Arguments("", false)]
  [Arguments(null, false)]
  public async Task IsCiValue_ReadsTheVariableAsCiSystemsSetItAsync(string? value, bool expected) {
    await Assert.That(SharedContainerRequirement.IsCiValue(value)).IsEqualTo(expected);
  }

  [Test]
  public async Task IsCi_ReadsTheCiVariableAsync() {
    await Assert.That(SharedContainerRequirement.IsCi).IsEqualTo(SharedContainerRequirement.IsCiValue(Environment.GetEnvironmentVariable("CI")));
  }

  private static async Task<Exception?> _thrownByAsync(Func<Task> act) {
    try {
      await act();
      return null;
    } catch (Exception ex) {
      return ex;
    }
  }
}
