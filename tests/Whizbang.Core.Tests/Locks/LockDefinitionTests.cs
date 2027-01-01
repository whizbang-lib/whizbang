// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Locks;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.Locks;

/// <summary>#1390: a lock definition is validated, registered once by name, and a request is checked against it.</summary>
[Category("Locks")]
public sealed class LockDefinitionTests {
  private static string _name(string what) => what + "-" + ((Guid)TrackedGuid.New()).ToString("N")[^8..];

  [Test]
  public async Task Validate_RefusesABlankNameNoPermitsAndPermitsOutsideASemaphoreAsync() {
    await Assert.That(() => new LockDefinition(" ", LockKind.Exclusive, 1).Validate()).Throws<ArgumentException>();
    await Assert.That(() => new LockDefinition("a", LockKind.Semaphore, 1, Permits: 0).Validate()).Throws<ArgumentException>();
    await Assert.That(() => new LockDefinition("a", LockKind.Exclusive, 1, Permits: 2).Validate()).Throws<ArgumentException>();
    var semaphore = new LockDefinition("a", LockKind.Semaphore, 1, Permits: 4);
    await Assert.That(semaphore.Validate()).IsSameReferenceAs(semaphore);
  }

  [Test]
  public async Task IsOperationBound_IsEveryKindButSessionAsync() {
    await Assert.That(new LockDefinition("a", LockKind.Exclusive, 1).IsOperationBound).IsTrue();
    await Assert.That(new LockDefinition("a", LockKind.Session, 1).IsOperationBound).IsFalse();
  }

  [Test]
  public async Task Registry_KeepsOneDefinitionPerName_AndRefusesASecondUnderTheSameNameAsync() {
    var name = _name("registry");
    var definition = new LockDefinition(name, LockKind.Exclusive, 5);

    LockDefinitionRegistry.Register(definition);
    LockDefinitionRegistry.Register(definition with { });

    await Assert.That(LockDefinitionRegistry.Find(name)).IsEqualTo(definition);
    await Assert.That(LockDefinitionRegistry.GetAll()).Contains(definition);
    await Assert.That(LockDefinitionRegistry.Find(_name("missing"))).IsNull();
    await Assert.That(() => LockDefinitionRegistry.Register(definition with { Order = 6 })).Throws<InvalidOperationException>();
    await Assert.That(() => LockDefinitionRegistry.Register(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task Request_EffectiveMode_IsSharedOnlyForAReadWriteLockAskedSharedAsync() {
    var rw = new LockDefinition("rw", LockKind.ReadWrite, 1);
    var ex = new LockDefinition("ex", LockKind.Exclusive, 1);

    await Assert.That(new LockRequest(rw, "", "k", LockMode.Shared, 1, TimeSpan.FromSeconds(1)).EffectiveMode).IsEqualTo(LockMode.Shared);
    await Assert.That(new LockRequest(ex, "", "k", LockMode.Shared, 1, TimeSpan.FromSeconds(1)).EffectiveMode).IsEqualTo(LockMode.Exclusive);
  }

  [Test]
  public async Task Request_Validate_RefusesABlankKeyNoLeaseAndAWeightOutsideThePermitsAsync() {
    var semaphore = new LockDefinition("s", LockKind.Semaphore, 1, Permits: 2);

    await Assert.That(() => new LockRequest(semaphore, "", " ", LockMode.Exclusive, 1, TimeSpan.FromSeconds(1)).Validate()).Throws<ArgumentException>();
    await Assert.That(() => new LockRequest(semaphore, null!, "k", LockMode.Exclusive, 1, TimeSpan.FromSeconds(1)).Validate()).Throws<ArgumentNullException>();
    await Assert.That(() => new LockRequest(semaphore, "", "k", LockMode.Exclusive, 1, TimeSpan.Zero).Validate()).Throws<ArgumentException>();
    await Assert.That(() => new LockRequest(semaphore, "", "k", LockMode.Exclusive, 3, TimeSpan.FromSeconds(1)).Validate()).Throws<ArgumentException>();
    await Assert.That(() => new LockRequest(semaphore, "", "k", LockMode.Exclusive, 0, TimeSpan.FromSeconds(1)).Validate()).Throws<ArgumentException>();
    await Assert.That(new LockRequest(semaphore, "", "k", LockMode.Exclusive, 2, TimeSpan.FromSeconds(1)).Validate().Weight).IsEqualTo(2);
  }

  [Test]
  public async Task Results_SayWhetherGranted_AndAVacancyWhetherRenewedAsync() {
    var granted = new LockAcquireResult(LockAcquireOutcome.Granted, [], [], []);
    var refused = granted with { Outcome = LockAcquireOutcome.Contended };
    var renewed = new LockVacancy(1, "a", "", "k", null, LockHolderKind.Operation, LockReasons.RENEWED);

    await Assert.That(granted.IsGranted).IsTrue();
    await Assert.That(refused.IsGranted).IsFalse();
    await Assert.That(renewed.Renewed).IsTrue();
    await Assert.That((renewed with { Reason = LockReasons.EXPIRED }).Renewed).IsFalse();
    await Assert.That(LockFilter.All).IsEqualTo(new LockFilter());
  }

  [Test]
  public async Task LockDefinitionAttribute_KeepsItsName_AndDefaultsToAnExclusiveTenantLockWithOnePermitAsync() {
    var attribute = new LockDefinitionAttribute("orders");

    await Assert.That(attribute.Name).IsEqualTo("orders");
    await Assert.That(attribute.Kind).IsEqualTo(LockKind.Exclusive);
    await Assert.That(attribute.Scope).IsEqualTo(LockScope.Tenant);
    await Assert.That(attribute.Permits).IsEqualTo(1);
    await Assert.That(attribute.Order).IsEqualTo(0);
    await Assert.That(attribute.Lease).IsNull();
    await Assert.That(attribute.OnContention).IsEqualTo(LockContention.Unspecified);
    await Assert.That(attribute.WaitTimeout).IsNull();
  }

  [Test]
  public async Task TakesLockAttribute_DefaultsToAnExclusiveUseOfOnePermitAsync() {
    var attribute = new TakesLockAttribute<TestSlotsLock>();

    await Assert.That(attribute.Mode).IsEqualTo(LockMode.Exclusive);
    await Assert.That(attribute.Permits).IsEqualTo(1);
    await Assert.That(attribute.Key).IsNull();
    await Assert.That(attribute.KeyIsScope).IsFalse();
    await Assert.That(attribute.OperationId).IsNull();
    await Assert.That(attribute.OnContention).IsEqualTo(LockContention.Unspecified);
    await Assert.That(attribute.WaitTimeout).IsNull();
  }

  [Test]
  public async Task LockOrderViolationException_IsAnInvalidOperation_WithOrWithoutAMessageAndCauseAsync() {
    var cause = new InvalidOperationException("cause");

    var bare = new LockOrderViolationException();
    var withMessage = new LockOrderViolationException("order");
    var withCause = new LockOrderViolationException("order", cause);

    await Assert.That(bare).IsAssignableTo<InvalidOperationException>();
    await Assert.That(bare.InnerException).IsNull();
    await Assert.That(withMessage.Message).IsEqualTo("order");
    await Assert.That(withCause.Message).IsEqualTo("order");
    await Assert.That(withCause.InnerException).IsSameReferenceAs(cause);
  }
}
