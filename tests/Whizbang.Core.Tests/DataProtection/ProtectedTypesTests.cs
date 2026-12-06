// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.ValueObjects;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>Tests for <see cref="ProtectedTypes"/>, registered by hand as the generator registers a type.</summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedTypes.cs</code-under-test>
public class ProtectedTypesTests {
  internal sealed record OneSubject(Guid CustomerId, string? Name, string? TaxId, string? AdInterests);

  internal sealed record TwoSubjects(Guid? PayerId, MessageId PayeeId, string? PayerName, string? PayeeName);

  internal sealed record NotProtected(Guid Id);

  internal sealed record UnknownSubject(Guid Id, string? Secret);

  static ProtectedTypesTests() {
    ProtectedTypes.Register(typeof(OneSubject),
      static p => [ProtectedTypes.SubjectIdOf(((OneSubject)p).CustomerId)],
      ["CustomerId"],
      [
        new ProtectedMember("Name", DataClass.PersonalData, null, 0),
        new ProtectedMember("TaxId", DataClass.Financial, null, 0),
        new ProtectedMember("AdInterests", DataClass.PersonalData, "Marketing", 0),
      ]);
    ProtectedTypes.Register(typeof(TwoSubjects),
      static p => [ProtectedTypes.SubjectIdOf(((TwoSubjects)p).PayerId), ProtectedTypes.SubjectIdOf(((TwoSubjects)p).PayeeId)],
      ["PayerId", "PayeeId"],
      [
        new ProtectedMember("PayerName", DataClass.PersonalData, null, 0),
        new ProtectedMember("PayeeName", DataClass.PersonalData, null, 1),
      ]);
    // As the generator registers a declaration the analyzer refuses (WHIZ133, WHIZ146): the member's subject is unknown.
    ProtectedTypes.Register(typeof(UnknownSubject), static _ => [], [], [new ProtectedMember("Secret", DataClass.Other, null, -1)]);
  }

  private static string _wireName(Type type) => $"{type.FullName}, {type.Assembly.GetName().Name}";

  [Test]
  public async Task Registered_TypesAreProtected_WithTheirMembers_AndAnotherTypeIsNotAsync() {
    await Assert.That(ProtectedTypes.Any).IsTrue();
    await Assert.That(ProtectedTypes.IsProtected(typeof(OneSubject))).IsTrue();
    await Assert.That(ProtectedTypes.IsProtected(typeof(NotProtected))).IsFalse();
    await Assert.That(ProtectedTypes.Types()).Contains(typeof(TwoSubjects));
    await Assert.That(ProtectedTypes.MembersOf(typeof(OneSubject)).Count).IsEqualTo(3);
    await Assert.That(ProtectedTypes.MembersOf(typeof(NotProtected)).Count).IsEqualTo(0);
  }

  [Test]
  public async Task Register_KeepsTheFirstRegistration_AndRefusesNullArgumentsAsync() {
    ProtectedTypes.Register(typeof(OneSubject), static _ => [], [], []);

    await Assert.That(ProtectedTypes.MembersOf(typeof(OneSubject)).Count).IsEqualTo(3);
    await Assert.That(() => ProtectedTypes.Register(null!, static _ => [], [], [])).Throws<ArgumentNullException>();
    await Assert.That(() => ProtectedTypes.Register(typeof(string), null!, [], [])).Throws<ArgumentNullException>();
    await Assert.That(() => ProtectedTypes.Register(typeof(string), static _ => [], null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => ProtectedTypes.Register(typeof(string), static _ => [], [], null!)).Throws<ArgumentNullException>();
    await Assert.That(() => ProtectedTypes.IsProtected(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => ProtectedTypes.MembersOf(null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task SubjectIdOf_ReadsEachIdForm_AndAnEmptyOrUnsetIdIsNoneAsync() {
    var id = Guid.CreateVersion7();

    await Assert.That(ProtectedTypes.SubjectIdOf(id)).IsEqualTo(id);
    await Assert.That(ProtectedTypes.SubjectIdOf(Guid.Empty)).IsNull();
    await Assert.That(ProtectedTypes.SubjectIdOf((Guid?)id)).IsEqualTo(id);
    await Assert.That(ProtectedTypes.SubjectIdOf((Guid?)null)).IsNull();
    await Assert.That(ProtectedTypes.SubjectIdOf(MessageId.From(id))).IsEqualTo(id);
    await Assert.That(ProtectedTypes.SubjectIdOf(default(MessageId))).IsNull();
    await Assert.That(ProtectedTypes.SubjectIdOf((IWhizbangId?)null)).IsNull();
    await Assert.That(ProtectedTypes.SubjectIdOf("not an id")).IsNull();
  }

  [Test]
  public async Task WriteRefsOf_IsEachMembersSubjectClassAndPurpose_DistinctAsync() {
    var customer = Guid.CreateVersion7();

    var refs = ProtectedTypes.WriteRefsOf(new OneSubject(customer, "Ada", "123", "chess"));

    await Assert.That(refs.Count).IsEqualTo(3);
    await Assert.That(refs).Contains(new SubjectKeyRef(customer, DataClass.PersonalData));
    await Assert.That(refs).Contains(new SubjectKeyRef(customer, DataClass.Financial));
    await Assert.That(refs).Contains(new SubjectKeyRef(customer, DataClass.PersonalData, "Marketing"));
    await Assert.That(ProtectedTypes.WriteRefsOf(new NotProtected(customer)).Count).IsEqualTo(0);
  }

  [Test]
  public async Task WriteRefsOf_TwoSubjects_KeysEachMemberByItsOwnSubjectAsync() {
    var payer = Guid.CreateVersion7();
    var payee = Guid.CreateVersion7();

    var refs = ProtectedTypes.WriteRefsOf(new TwoSubjects(payer, MessageId.From(payee), "P", "Q"));

    await Assert.That(refs).Contains(new SubjectKeyRef(payer, DataClass.PersonalData));
    await Assert.That(refs).Contains(new SubjectKeyRef(payee, DataClass.PersonalData));
  }

  [Test]
  public async Task WriteRefsOf_AProtectedMemberWithNoSubject_ThrowsNamingTheMemberAsync() {
    var payload = new TwoSubjects(null, MessageId.From(Guid.CreateVersion7()), "P", "Q");

    await Assert.That(() => ProtectedTypes.WriteRefsOf(payload)).Throws<ProtectedDataException>()
      .WithMessageContaining("PayerName");
    await Assert.That(() => ProtectedTypes.WriteRefsOf(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => ProtectedTypes.WriteRefsOf(new UnknownSubject(Guid.CreateVersion7(), "s")))
      .Throws<ProtectedDataException>().WithMessageContaining("Secret");
  }

  [Test]
  public async Task SubjectIdsOf_ATypedPayload_IsItsDistinctSetSubjects_OrNoneAsync() {
    var payee = Guid.CreateVersion7();

    await Assert.That(ProtectedTypes.SubjectIdsOf(new TwoSubjects(null, MessageId.From(payee), null, null)))
      .IsEquivalentTo([payee]);
    await Assert.That(ProtectedTypes.SubjectIdsOf(new TwoSubjects(payee, MessageId.From(payee), null, null)))
      .IsEquivalentTo([payee]);
    await Assert.That(ProtectedTypes.SubjectIdsOf(new TwoSubjects(null, default(MessageId), null, null))).IsNull();
    await Assert.That(ProtectedTypes.SubjectIdsOf(new NotProtected(payee))).IsNull();
    await Assert.That(ProtectedTypes.SubjectIdsOf((object?)null)).IsNull();
  }

  [Test]
  public async Task SubjectIdsOf_AReceivedJsonPayload_ReadsTheIdsByTheirJsonNamesAsync() {
    var payer = Guid.CreateVersion7();
    var payee = Guid.CreateVersion7();
    var json = JsonElement.Parse($$"""{"PayerId":"{{payer}}","PayeeId":"{{payee}}","PayerName":"x"}""");

    var ids = ProtectedTypes.SubjectIdsOf(json, _wireName(typeof(TwoSubjects)));

    await Assert.That(ids).IsEquivalentTo([payer, payee]);
    await Assert.That(ProtectedTypes.SubjectIdsOf(json, _wireName(typeof(NotProtected)))).IsNull();
    await Assert.That(ProtectedTypes.SubjectIdsOf(json, null)).IsNull();
    await Assert.That(ProtectedTypes.SubjectIdsOf((object)new NotProtected(payer), _wireName(typeof(NotProtected)))).IsNull();
  }

  [Test]
  public async Task SubjectIdsOf_StoredJson_SkipsAbsentNullEmptyAndUnreadableIdsAsync() {
    var payer = Guid.CreateVersion7();
    var absent = JsonElement.Parse("""{"PayerName":"x"}""");
    var unreadable = JsonElement.Parse("""{"PayerId":"not-a-guid","PayeeId":42}""");
    var empty = JsonElement.Parse($$"""{"PayerId":"{{Guid.Empty}}","PayeeId":null}""");
    var present = JsonElement.Parse($$"""{"PayerId":"{{payer}}"}""");
    var notAnObject = JsonElement.Parse("[1]");

    await Assert.That(ProtectedTypes.SubjectIdsOf(typeof(TwoSubjects), absent).Count).IsEqualTo(0);
    await Assert.That(ProtectedTypes.SubjectIdsOf(typeof(TwoSubjects), unreadable).Count).IsEqualTo(0);
    await Assert.That(ProtectedTypes.SubjectIdsOf(typeof(TwoSubjects), empty).Count).IsEqualTo(0);
    await Assert.That(ProtectedTypes.SubjectIdsOf(typeof(TwoSubjects), present)).IsEquivalentTo([payer]);
    await Assert.That(ProtectedTypes.SubjectIdsOf(typeof(TwoSubjects), notAnObject).Count).IsEqualTo(0);
    await Assert.That(ProtectedTypes.SubjectIdsOf(typeof(NotProtected), present).Count).IsEqualTo(0);
  }

  [Test]
  public async Task ReadRefsFor_CrossesEverySubjectWithEveryDeclaredClassAndPurposeAsync() {
    var payer = Guid.CreateVersion7();
    var customer = Guid.CreateVersion7();

    var refs = ProtectedTypes.ReadRefsFor(typeof(OneSubject), [customer, payer]);

    await Assert.That(refs.Count).IsEqualTo(6);
    await Assert.That(refs).Contains(new SubjectKeyRef(payer, DataClass.PersonalData, "Marketing"));
    await Assert.That(ProtectedTypes.ReadRefsFor(typeof(NotProtected), [customer]).Count).IsEqualTo(0);
    await Assert.That(ProtectedTypes.ReadRefsFor(typeof(OneSubject), []).Count).IsEqualTo(0);
  }
}
