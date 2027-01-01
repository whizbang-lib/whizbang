// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Security.Cryptography;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.CLI.Central;

namespace Whizbang.CLI.Component.Tests.Central;

/// <summary>
/// #2852: <c>whizbang central</c> on the real file system. The private key keygen writes is created, never overwritten, and
/// on Unix readable by its owner only; enroll reads the public key from its file.
/// </summary>
/// <code-under-test>tools/Whizbang.CLI/Central/CentralCommand.cs</code-under-test>
public class CentralCommandFileTests {
  [Test]
  public async Task Keygen_CreatesThePrivateKeyFile_ForItsOwnerOnly_AndNeverOverwritesItAsync() {
    var directory = Directory.CreateTempSubdirectory("whizbang-central-");
    try {
      var path = Path.Combine(directory.FullName, "orders.pem");
      await using var output = new StringWriter();
      await using var error = new StringWriter();

      var exit = await CentralCommand.RunAsync(["keygen", "--out", path], output, error);
      var again = await CentralCommand.RunAsync(["keygen", "--out", path], output, error);

      await Assert.That(exit).IsEqualTo(CentralCommand.EXIT_OK);
      await Assert.That(again).IsEqualTo(CentralCommand.EXIT_FAILED);
      await Assert.That(error.ToString()).Contains(path);
      using var key = ECDsa.Create();
      key.ImportFromPem(await File.ReadAllTextAsync(path));
      await Assert.That(key.KeySize).IsEqualTo(256);
      if (!OperatingSystem.IsWindows()) {
        await Assert.That(File.GetUnixFileMode(path)).IsEqualTo(UnixFileMode.UserRead | UnixFileMode.UserWrite);
      }
    } finally {
      directory.Delete(recursive: true);
    }
  }

  [Test]
  public async Task Enroll_ReadsThePublicKeyFile_AndAMissingOneFailsNamingItAsync() {
    var missing = Path.Combine(Path.GetTempPath(), $"whizbang-central-missing-{Guid.CreateVersion7():N}.pem");
    await using var output = new StringWriter();
    await using var error = new StringWriter();
    using var canceled = new CancellationTokenSource();
    await canceled.CancelAsync();

    var exit = await CentralCommand.RunAsync(["enroll", "--url", "https://central.test", "--service", "s", "--public-key", missing], output, error);
    // A canceled revoke builds its client and stops before anything is sent.
    await Assert.That(async () => await CentralCommand.RunAsync(
      ["revoke", "--url", "https://central.test", "--credential", Guid.CreateVersion7().ToString()], output, error, canceled.Token))
      .Throws<OperationCanceledException>();

    await Assert.That(exit).IsEqualTo(CentralCommand.EXIT_FAILED);
    await Assert.That(error.ToString()).Contains(missing);
  }
}
