// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Workers;

namespace Whizbang.Core.Tests.Workers;

/// <summary>
/// One instance's shared "database unavailable" state (#2915): a lost or refused connection opens one jittered backoff
/// window for every component, a refusal asks for the longer floor, failures inside the window do not grow it, anything
/// else leaves the state alone, and the first success closes it.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Workers/DatabaseAvailability.cs</code-under-test>
[Category("Core")]
[Category("Workers")]
public class DatabaseAvailabilityTests {
  private static DatabaseAvailability _create(FakeTimeProvider time, double draw = 0.5) =>
    new(new DatabaseAvailabilityOptions {
      InitialBackoff = TimeSpan.FromSeconds(2),
      MaxBackoff = TimeSpan.FromSeconds(60),
      RefusalFloor = TimeSpan.FromSeconds(5),
    }, time, () => draw);

  [Test]
  public async Task ANewState_IsAvailableWithNothingToWaitAsync() {
    var availability = _create(new FakeTimeProvider());

    await Assert.That(availability.IsAvailable).IsTrue();
    await Assert.That(availability.WaitBeforeAttempt).IsEqualTo(TimeSpan.Zero);
  }

  [Test]
  public async Task ALostConnection_OpensAJitteredWindowEveryComponentWaitsOutAsync() {
    var time = new FakeTimeProvider();
    var availability = _create(time);
    var changes = new List<bool>();
    availability.AvailabilityChanged += changes.Add;

    var wait = availability.ReportFailure(FakeDbException.WithSqlState("08006"));

    await Assert.That(wait).IsEqualTo(TimeSpan.FromSeconds(1))
      .Because("half of the 2 s initial bound: the draw is fixed at 0.5");
    await Assert.That(availability.IsAvailable).IsFalse();
    await Assert.That(availability.WaitBeforeAttempt).IsEqualTo(TimeSpan.FromSeconds(1));
    await Assert.That(changes).IsEquivalentTo([false]);

    time.Advance(TimeSpan.FromMilliseconds(400));
    await Assert.That(availability.WaitBeforeAttempt).IsEqualTo(TimeSpan.FromMilliseconds(600))
      .Because("another component about to connect waits out what is left of the one window");
  }

  [Test]
  public async Task AFailureInsideTheWindow_ReturnsTheRemainderWithoutGrowingItAsync() {
    var time = new FakeTimeProvider();
    var availability = _create(time);
    _ = availability.ReportFailure(FakeDbException.WithSqlState("08001"));
    time.Advance(TimeSpan.FromMilliseconds(250));

    var second = availability.ReportFailure(FakeDbException.WithSqlState("08001"));

    await Assert.That(second).IsEqualTo(TimeSpan.FromMilliseconds(750))
      .Because("components that fail together in one window are one failure of the instance, not several");
  }

  [Test]
  public async Task AFailureAfterTheWindowPassed_OpensALongerWindowAsync() {
    var time = new FakeTimeProvider();
    var availability = _create(time);
    _ = availability.ReportFailure(FakeDbException.WithSqlState("08006"));
    time.Advance(TimeSpan.FromSeconds(1));

    var second = availability.ReportFailure(FakeDbException.WithSqlState("08006"));

    await Assert.That(second).IsEqualTo(TimeSpan.FromSeconds(2))
      .Because("the retry at the end of the window failed again, so the bound doubled to 4 s and half of it is drawn");
  }

  [Test]
  public async Task ARefusedConnection_WaitsAtLeastTheRefusalFloorAsync() {
    var availability = _create(new FakeTimeProvider(), draw: 0d);

    var tooMany = availability.ReportFailure(FakeDbException.WithSqlState("53300"));

    await Assert.That(tooMany).IsEqualTo(TimeSpan.FromSeconds(5))
      .Because("a server out of connection slots is given at least the refusal floor before the next attempt");
  }

  [Test]
  public async Task AServerStartingUp_WaitsAtLeastTheRefusalFloorAsync() {
    var availability = _create(new FakeTimeProvider(), draw: 0d);

    await Assert.That(availability.ReportFailure(FakeDbException.WithSqlState("57P03"))).IsEqualTo(TimeSpan.FromSeconds(5));
  }

  [Test]
  public async Task AFailureThatIsNotUnavailability_LeavesTheStateAloneAsync() {
    var availability = _create(new FakeTimeProvider());
    var changes = new List<bool>();
    availability.AvailabilityChanged += changes.Add;

    await Assert.That(availability.ReportFailure(FakeDbException.WithSqlState("40P01"))).IsEqualTo(TimeSpan.Zero);
    await Assert.That(availability.ReportFailure(new InvalidOperationException("a defect"))).IsEqualTo(TimeSpan.Zero);
    await Assert.That(availability.IsAvailable).IsTrue();
    await Assert.That(changes).IsEmpty();
  }

  [Test]
  public async Task ASuccess_ClosesTheWindowAndResetsTheBackoffAsync() {
    var time = new FakeTimeProvider();
    var availability = _create(time);
    var changes = new List<bool>();
    availability.AvailabilityChanged += changes.Add;
    _ = availability.ReportFailure(FakeDbException.WithSqlState("08006"));

    availability.ReportSuccess();

    await Assert.That(availability.IsAvailable).IsTrue();
    await Assert.That(availability.WaitBeforeAttempt).IsEqualTo(TimeSpan.Zero);
    await Assert.That(changes).IsEquivalentTo([false, true]);
    await Assert.That(availability.ReportFailure(FakeDbException.WithSqlState("08006"))).IsEqualTo(TimeSpan.FromSeconds(1))
      .Because("a new run of failures starts from the initial bound, not from where the last run ended");
  }

  [Test]
  public async Task ASuccessWhileAvailable_RaisesNothingAsync() {
    var availability = _create(new FakeTimeProvider());
    var changes = 0;
    availability.AvailabilityChanged += _ => changes++;

    availability.ReportSuccess();

    await Assert.That(changes).IsEqualTo(0);
  }

  [Test]
  public async Task ASecondFailureWhileUnavailable_RaisesNoSecondChangeAsync() {
    var time = new FakeTimeProvider();
    var availability = _create(time);
    var changes = 0;
    availability.AvailabilityChanged += _ => changes++;

    _ = availability.ReportFailure(FakeDbException.WithSqlState("08006"));
    time.Advance(TimeSpan.FromSeconds(5));
    _ = availability.ReportFailure(FakeDbException.WithSqlState("08006"));

    await Assert.That(changes).IsEqualTo(1);
  }

  [Test]
  public async Task WithNoSubscriber_ReportsStillWorkAsync() {
    var availability = _create(new FakeTimeProvider());

    _ = availability.ReportFailure(FakeDbException.WithSqlState("08006"));
    availability.ReportSuccess();

    await Assert.That(availability.IsAvailable).IsTrue();
  }

  [Test]
  public async Task RefusesConnections_TooManyConnectionsAndNotYetAccepting_AreRefusalsAsync() {
    await Assert.That(_classify("53300").RefusesConnections).IsTrue();
    await Assert.That(_classify("57P03").RefusesConnections).IsTrue();
    await Assert.That(_classify("08006").RefusesConnections).IsFalse();
    await Assert.That(_classify("53200").RefusesConnections).IsFalse();
  }

  [Test]
  public async Task MeansDatabaseUnavailable_OnlyConnectionAndResourceFailuresAsync() {
    await Assert.That(_classify("08006").MeansDatabaseUnavailable).IsTrue();
    await Assert.That(_classify("57P01").MeansDatabaseUnavailable).IsTrue();
    await Assert.That(_classify("53300").MeansDatabaseUnavailable).IsTrue();
    await Assert.That(_classify("40P01").MeansDatabaseUnavailable).IsFalse();
    await Assert.That(_classify("57014").MeansDatabaseUnavailable).IsFalse();
  }

  [Test]
  public async Task FloorFor_ARefusal_IsTheRefusalFloorAndAnythingElseIsZeroAsync() {
    var options = new DatabaseAvailabilityOptions { RefusalFloor = TimeSpan.FromSeconds(9) };

    await Assert.That(options.FloorFor(FakeDbException.WithSqlState("53300"))).IsEqualTo(TimeSpan.FromSeconds(9));
    await Assert.That(options.FloorFor(FakeDbException.WithSqlState("08006"))).IsEqualTo(TimeSpan.Zero);
    await Assert.That(options.FloorFor(new InvalidOperationException("a defect"))).IsEqualTo(TimeSpan.Zero);
    await Assert.That(() => DatabaseAvailabilityOptions.RefusalFloorFor(null!, TimeSpan.Zero)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Options_DefaultsAreOneSecondOneMinuteAndFiveSecondsAsync() {
    var options = new DatabaseAvailabilityOptions();

    await Assert.That(options.InitialBackoff).IsEqualTo(TimeSpan.FromSeconds(1));
    await Assert.That(options.MaxBackoff).IsEqualTo(TimeSpan.FromMinutes(1));
    await Assert.That(options.RefusalFloor).IsEqualTo(TimeSpan.FromSeconds(5));
    await Assert.That(DatabaseAvailabilityOptions.SECTION).IsEqualTo("Whizbang:DatabaseAvailability");
  }

  [Test]
  public async Task Validator_RefusesValuesNoBackoffCouldHonor_NamingTheKeyAsync() {
    var validator = new DatabaseAvailabilityOptionsValidator();

    var ok = validator.Validate(null, new DatabaseAvailabilityOptions());
    var bad = validator.Validate(null, new DatabaseAvailabilityOptions {
      InitialBackoff = TimeSpan.Zero,
      MaxBackoff = TimeSpan.FromSeconds(-1),
      RefusalFloor = TimeSpan.FromSeconds(-1),
    });

    await Assert.That(ok.Succeeded).IsTrue();
    await Assert.That(bad.Failed).IsTrue();
    await Assert.That(bad.Failures!.Count()).IsEqualTo(3);
    await Assert.That(bad.FailureMessage).Contains("Whizbang:DatabaseAvailability:InitialBackoff");
    await Assert.That(bad.FailureMessage).Contains("Whizbang:DatabaseAvailability:MaxBackoff");
    await Assert.That(bad.FailureMessage).Contains("Whizbang:DatabaseAvailability:RefusalFloor");
    await Assert.That(() => validator.Validate(null, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Construction_AndReports_RefuseNullsAsync() {
    var availability = _create(new FakeTimeProvider());

    await Assert.That(() => new DatabaseAvailability(null!, new FakeTimeProvider())).Throws<ArgumentNullException>();
    await Assert.That(() => new DatabaseAvailability(new DatabaseAvailabilityOptions(), null!)).Throws<ArgumentNullException>();
    await Assert.That(() => availability.ReportFailure(null!)).Throws<ArgumentNullException>();
  }

  private static TransientDatabaseFailure _classify(string sqlState) {
    TransientDatabaseFailure.TryClassify(FakeDbException.WithSqlState(sqlState), out var failure);
    return failure!;
  }
}
