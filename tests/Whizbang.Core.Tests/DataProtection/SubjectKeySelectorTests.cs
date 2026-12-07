// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>Tests for <see cref="SubjectKeySelector"/>.</summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectKeySelector.cs</code-under-test>
public class SubjectKeySelectorTests {
  private static readonly Guid _alice = Guid.CreateVersion7();
  private static readonly Guid _bob = Guid.CreateVersion7();
  private static readonly SubjectKeyRef _aliceDefault = new(_alice, DataClass.PersonalData);
  private static readonly SubjectKeyRef _aliceMarketing = new(_alice, DataClass.PersonalData, "Marketing");
  private static readonly SubjectKeyRef _aliceFinancial = new(_alice, DataClass.Financial);
  private static readonly SubjectKeyRef _bobDefault = new(_bob, DataClass.PersonalData);

  [Test]
  public async Task AnOpenSelector_IsRefusedByTheDestroyGuard_AndMatchesEverythingAsync() {
    var open = new SubjectKeySelector();

    await Assert.That(open.IsOpen).IsTrue();
    await Assert.That(open.Matches(_bobDefault)).IsTrue();
    await Assert.That(() => open.ThrowIfOpen()).Throws<ArgumentException>();
  }

  [Test]
  public async Task AnEmptySet_IsAConstraint_ThatMatchesNothingAsync() {
    var none = new SubjectKeySelector { Subjects = [] };

    await Assert.That(none.IsOpen).IsFalse();
    await Assert.That(none.Matches(_aliceDefault)).IsFalse();
    none.ThrowIfOpen();
  }

  [Test]
  public async Task ForSubject_MatchesEveryKeyOfTheSubjectOnlyAsync() {
    var selector = SubjectKeySelector.ForSubject(_alice);

    await Assert.That(selector.Matches(_aliceDefault)).IsTrue();
    await Assert.That(selector.Matches(_aliceMarketing)).IsTrue();
    await Assert.That(selector.Matches(_aliceFinancial)).IsTrue();
    await Assert.That(selector.Matches(_bobDefault)).IsFalse();
  }

  [Test]
  public async Task ForClass_MatchesEveryPurposeOfTheClass_AndNoOtherClassAsync() {
    var selector = SubjectKeySelector.ForClass(_alice, DataClass.PersonalData);

    await Assert.That(selector.Matches(_aliceDefault)).IsTrue();
    await Assert.That(selector.Matches(_aliceMarketing)).IsTrue();
    await Assert.That(selector.Matches(_aliceFinancial)).IsFalse();
    await Assert.That(selector.Matches(_bobDefault)).IsFalse();
  }

  [Test]
  public async Task ForPurpose_MatchesThatPurposeAlone_AndANullPurposeIsTheDefaultKeyAsync() {
    var marketing = SubjectKeySelector.ForPurpose(_alice, DataClass.PersonalData, "Marketing");
    var defaultKey = SubjectKeySelector.ForPurpose(_alice, DataClass.PersonalData, null);

    await Assert.That(marketing.Matches(_aliceMarketing)).IsTrue();
    await Assert.That(marketing.Matches(_aliceDefault)).IsFalse();
    await Assert.That(defaultKey.Matches(_aliceDefault)).IsTrue();
    await Assert.That(defaultKey.Matches(_aliceMarketing)).IsFalse();
  }

  [Test]
  public async Task PurposesAlone_CeaseAPurposeAcrossEverySubjectAsync() {
    var selector = new SubjectKeySelector { Purposes = ["Marketing"] };

    await Assert.That(selector.IsOpen).IsFalse();
    await Assert.That(selector.Matches(_aliceMarketing)).IsTrue();
    await Assert.That(selector.Matches(new SubjectKeyRef(_bob, DataClass.Other, "Marketing"))).IsTrue();
    await Assert.That(selector.Matches(_aliceDefault)).IsFalse();
  }

  [Test]
  public async Task ClassesAlone_SweepAClassAcrossEverySubjectAsync() {
    var selector = new SubjectKeySelector { Classes = [DataClass.Financial] };

    await Assert.That(selector.Matches(_aliceFinancial)).IsTrue();
    await Assert.That(selector.Matches(_bobDefault)).IsFalse();
  }

  [Test]
  public async Task AnEmptyPurposeEntry_MatchesTheDefaultKeyAsync() {
    var selector = new SubjectKeySelector { Purposes = [""] };

    await Assert.That(selector.Matches(_aliceDefault)).IsTrue();
    await Assert.That(selector.Matches(_aliceMarketing)).IsFalse();
  }
}
