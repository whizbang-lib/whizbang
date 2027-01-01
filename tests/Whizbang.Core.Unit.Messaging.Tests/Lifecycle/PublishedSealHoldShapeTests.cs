// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Messaging;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// #2666: counting a held cut's refusals kept the published shapes a consumer compiled against. The four-value record
/// call still binds and records through the counting overload as a whole-stream cut, and the two-value truncate result
/// still constructs and deconstructs, with the refusal count set by name.
/// </summary>
[Category("Lifecycle")]
public class PublishedSealHoldShapeTests {
  [Test]
  public async Task ThePublishedFourValueRecord_StillBinds_AndRecordsAsAWholeStreamCutAsync() {
    var coordinator = new CountingCoordinator();
    var stream = Guid.Parse("01900000-0000-7000-8000-000000000003");
    var now = new DateTimeOffset(2026, 11, 30, 7, 0, 0, TimeSpan.Zero);

    Task published = ((IWorkCoordinator)coordinator).RecordCutAwaitingSealAsync(stream, "archive", now, CancellationToken.None);
    await published;

    await Assert.That(coordinator.Calls).IsEqualTo(1)
      .Because("the published call is answered by the counting overload, so a held cut is still counted");
    await Assert.That(coordinator.Last).IsEqualTo((stream, (string?)"archive", (long?)null, now))
      .Because("the published call names no version: it records a whole-stream cut");
  }

  [Test]
  public async Task ThePublishedTwoValueTruncateResult_StillConstructsAndDeconstructs_AndRefusalsAreSetByNameAsync() {
    var held = new StreamTruncateResult("awaiting_seal", 0) { HeldRefusals = 3 };

    var (status, truncated) = held;

    await Assert.That(status).IsEqualTo("awaiting_seal");
    await Assert.That(truncated).IsEqualTo(0L);
    await Assert.That(held.HeldRefusals).IsEqualTo(3)
      .Because("the refusal count is a named member, not a third positional value that would break the published shape");
    await Assert.That(new StreamTruncateResult("truncated", 2).HeldRefusals).IsEqualTo(0);
  }

  private sealed class CountingCoordinator : Whizbang.Core.Tests.Workers.NoOpWorkCoordinator, IWorkCoordinator {
    public int Calls { get; private set; }
    public (Guid, string?, long?, DateTimeOffset) Last { get; private set; }

    Task<int> IWorkCoordinator.RecordCutAwaitingSealAsync(Guid streamId, string? task, long? throughVersion, DateTimeOffset now, CancellationToken cancellationToken) {
      Calls++;
      Last = (streamId, task, throughVersion, now);
      return Task.FromResult(Calls);
    }
  }
}
