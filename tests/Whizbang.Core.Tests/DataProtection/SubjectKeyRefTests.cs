// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>Tests for <see cref="SubjectKeyRef"/>, <see cref="SubjectKey"/> and <see cref="DataClass"/>.</summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/SubjectKeyRef.cs</code-under-test>
public class SubjectKeyRefTests {
  private static readonly Guid _subject = Guid.CreateVersion7();

  [Test]
  public async Task EmptyPurpose_IsTheClassDefaultKey_EqualToANullPurposeAsync() {
    var empty = new SubjectKeyRef(_subject, DataClass.PersonalData, "");
    var none = new SubjectKeyRef(_subject, DataClass.PersonalData);

    await Assert.That(empty.Purpose).IsNull();
    await Assert.That(empty).IsEqualTo(none);
    await Assert.That(empty.Subject).IsEqualTo(_subject);
    await Assert.That(empty.DataClass).IsEqualTo(DataClass.PersonalData);
  }

  [Test]
  public async Task Purpose_IsPartOfTheIdentityAsync() {
    var marketing = new SubjectKeyRef(_subject, DataClass.PersonalData, "Marketing");

    await Assert.That(marketing.Purpose).IsEqualTo("Marketing");
    await Assert.That(marketing).IsNotEqualTo(new SubjectKeyRef(_subject, DataClass.PersonalData));
  }

  [Test]
  [Arguments(null)]
  [Arguments("")]
  public async Task MissingDataClass_ThrowsAsync(string? dataClass) {
    await Assert.That(() => new SubjectKeyRef(_subject, dataClass!)).Throws<ArgumentException>();
  }

  [Test]
  public async Task TurnkeyClasses_AreTheirOwnNamesAsync() {
    await Assert.That(DataClass.PersonalData).IsEqualTo("PersonalData");
    await Assert.That(DataClass.Health).IsEqualTo("Health");
    await Assert.That(DataClass.Financial).IsEqualTo("Financial");
    await Assert.That(DataClass.Other).IsEqualTo("Other");
  }

  [Test]
  public async Task SubjectKey_KeepsItsIdVersionAndMaterialAsync() {
    var id = Guid.CreateVersion7();
    var material = new byte[SubjectKey.KEY_BYTES];
    material[0] = 7;

    var key = new SubjectKey(id, 2, material);

    await Assert.That(key.DekId).IsEqualTo(id);
    await Assert.That(key.Version).IsEqualTo(2);
    await Assert.That(key.Material.Span[0]).IsEqualTo((byte)7);
  }

  [Test]
  public async Task SubjectKey_CopiesItsMaterial_SoTheCallersBufferCannotChangeItAsync() {
    var material = new byte[SubjectKey.KEY_BYTES];
    var key = new SubjectKey(Guid.CreateVersion7(), 1, material);

    material[0] = 9;

    await Assert.That(key.Material.Span[0]).IsEqualTo((byte)0);
  }

  [Test]
  public async Task SubjectKey_RefusesAnEmptyId_AVersionBelowOne_AndShortMaterialAsync() {
    var material = new byte[SubjectKey.KEY_BYTES];

    await Assert.That(() => new SubjectKey(Guid.Empty, 1, material)).Throws<ArgumentException>();
    await Assert.That(() => new SubjectKey(Guid.CreateVersion7(), 0, material)).Throws<ArgumentException>();
    await Assert.That(() => new SubjectKey(Guid.CreateVersion7(), 1, new byte[16])).Throws<ArgumentException>();
  }

  [Test]
  public async Task ProtectedAttribute_KeepsItsClassPurposeAndSubjectAsync() {
    var attribute = new ProtectedAttribute(DataClass.Health, "Research") { Subject = "PatientId" };
    var plain = new ProtectedAttribute(DataClass.Financial);

    await Assert.That(attribute.DataClass).IsEqualTo(DataClass.Health);
    await Assert.That(attribute.Purpose).IsEqualTo("Research");
    await Assert.That(attribute.Subject).IsEqualTo("PatientId");
    await Assert.That(plain.Purpose).IsNull();
    await Assert.That(plain.Subject).IsNull();
  }

  [Test]
  public async Task ProtectedDataException_CarriesItsMessageAndCauseAsync() {
    var cause = new InvalidOperationException("cause");

    await Assert.That(new ProtectedDataException().Message).IsNotNull();
    await Assert.That(new ProtectedDataException("why").Message).IsEqualTo("why");
    await Assert.That(new ProtectedDataException("why", cause).InnerException).IsSameReferenceAs(cause);
  }

  [Test]
  public async Task CreateRandom_MakesIndependentKeysAtVersionOneAsync() {
    var first = SubjectKey.CreateRandom();
    var second = SubjectKey.CreateRandom();

    await Assert.That(first.Version).IsEqualTo(1);
    await Assert.That(first.DekId).IsNotEqualTo(second.DekId);
    await Assert.That(first.Material.Span.SequenceEqual(second.Material.Span)).IsFalse();
  }
}
