// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace ECommerce.Integration.Tests.Fixtures;

/// <summary>
/// The emulator's log is read while <c>docker logs</c> writes it (#3310). The fixture waited for the command to exit before
/// it read either stream, so a log larger than the pipe buffer (64 KB on Linux) blocked the command writing it, and the
/// setup hung until its start deadline.
/// </summary>
/// <code-under-test>samples/ECommerce/tests/ECommerce.AzureServiceBus.Integration.Tests/Fixtures/DirectServiceBusEmulatorFixture.cs</code-under-test>
public class ContainerLogReadTests {
  private const int ONE_MEGABYTE = 1024 * 1024;

  /// <summary>
  /// The stand-in for docker writes a megabyte to each stream, sixteen pipe buffers, before it exits. The minute is not a
  /// wait: a read that starts before the exit completes at once, and one that starts after it never does.
  /// </summary>
  [Test]
  public async Task ALogLargerThanThePipeBuffer_IsReadWhole_FromBothStreamsAsync(CancellationToken cancellationToken) {
    var docker = Path.Combine(AppContext.BaseDirectory, $"stand-in-docker-{Whizbang.Core.ValueObjects.TrackedGuid.New().Value:N}.sh");
    await File.WriteAllTextAsync(docker, $"""
      #!/bin/sh
      head -c {ONE_MEGABYTE} /dev/zero | tr '\0' a
      head -c {ONE_MEGABYTE} /dev/zero | tr '\0' b >&2
      """, cancellationToken);
#pragma warning disable CA1416 // the suite needs a Unix shell and Docker; CI and the build servers run it on Linux
    File.SetUnixFileMode(docker, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
#pragma warning restore CA1416
    try {
      using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
      deadline.CancelAfter(TimeSpan.FromMinutes(1));

      var log = await DirectServiceBusEmulatorFixture.ReadContainerLogAsync(docker, "any-container", deadline.Token);

      await Assert.That(log.Count(c => c == 'a')).IsEqualTo(ONE_MEGABYTE);
      await Assert.That(log.Count(c => c == 'b')).IsEqualTo(ONE_MEGABYTE);
    } finally {
      File.Delete(docker);
    }
  }
}
