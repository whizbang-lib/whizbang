// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Testing.Containers;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests.Containers;

/// <summary>
/// A new shared broker may open enough files to recover the queues earlier runs left on it (#3458). With Docker's default
/// soft limit of 1,024 a broker holding 2,712 queues never finished starting again.
/// </summary>
[Category("Integration")]
public class SharedRabbitMqContainerLimitTests {
  [Test]
  [Timeout(120000)]
  public async Task CreateArguments_ABrokerCreatedWithThem_MayOpen65536FilesAsync(CancellationToken cancellationToken) {
    // Only the shared container's setup decides whether Docker is there; this test makes a broker of its own beside it.
    await SharedRabbitMqContainer.InitializeOrSkipAsync(cancellationToken);
    var docker = DockerExecutable.PathOrThrow;
    var name = $"whizbang-test-rabbitmq-limit-{Guid.NewGuid():N}";
    try {
      var created = await ProcessRunner.RunAsync(docker, SharedRabbitMqContainer.CreateArguments(name), cancellationToken);
      await Assert.That(created.ExitCode).IsEqualTo(0).Because(created.StandardError);

      var limit = await ProcessRunner.RunAsync(docker, $"exec {name} sh -c \"ulimit -Sn\"", cancellationToken);

      await Assert.That(limit.StandardOutput.Trim()).IsEqualTo("65536").Because(limit.StandardError);
    } finally {
      await ProcessRunner.RunAsync(docker, $"rm --force --volumes {name}", CancellationToken.None);
    }
  }
}
