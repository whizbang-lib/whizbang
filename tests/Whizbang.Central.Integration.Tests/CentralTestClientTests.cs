// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Central.Client;
using Whizbang.Core.DataProtection;

namespace Whizbang.Central.Integration.Tests;

/// <summary>
/// #3402: a service a fixture enrolls judges what the central service answered, however long one read of the key
/// database took on a loaded machine. Only a call that never returns reaches the client's limit.
/// </summary>
/// <code-under-test>tests/Whizbang.Central.Integration.Tests/CentralTestClient.cs</code-under-test>
[Category("Integration")]
[Category("Postgres")]
public class CentralTestClientTests {
  /// <summary>Longer than any limit these fixtures once gave a call (five seconds), far short of a hang.</summary>
  private static readonly TimeSpan _slowRead = TimeSpan.FromSeconds(6);

  [Test]
  public async Task AnEnrolledService_WhoseReadOfTheKeyDatabaseIsSlow_GetsTheAnswer_NotUnavailableAsync() {
    await using var database = await KeyDatabase.CreateAsync();
    var clock = new FakeTimeProvider(DateTimeOffset.Parse("2031-06-01T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture));
    await using var central = await MigrationHost.StartAsync(database, clock, localKey: true, vault: null);
    var slow = new SlowReads(_slowRead);
    await using var service = await central.EnrollAsync("reader", CentralGrants.All, services =>
      services.AddHttpClient(CentralRoutes.HTTP_CLIENT).AddHttpMessageHandler(() => slow));
    slow.Arm();

    var feed = await service.GetRequiredService<ISubjectKeyStore>().ReadErasuresAsync(0, 10);

    await Assert.That(feed).IsEmpty().Because("the slow read was answered, and the key database holds no erasure");
    await Assert.That(slow.Delayed).IsEqualTo(1).Because("the read the test made is the one that was slow");
  }

  /// <summary>Holds every request, once armed, for a fixed time before it reaches the central service.</summary>
  private sealed class SlowReads(TimeSpan delay) : DelegatingHandler {
    private volatile bool _armed;
    private int _delayed;

    public int Delayed => _delayed;

    public void Arm() => _armed = true;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) {
      if (_armed) {
        Interlocked.Increment(ref _delayed);
        await Task.Delay(delay, cancellationToken); // review-checks:allow the slow read under test: a fixed stand-in for a key-database read on a loaded machine; the verdict waits on its answer, not on the clock
      }
      return await base.SendAsync(request, cancellationToken);
    }
  }
}
