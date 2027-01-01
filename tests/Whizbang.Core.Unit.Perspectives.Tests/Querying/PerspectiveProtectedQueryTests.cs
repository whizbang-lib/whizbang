// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Attributes;
using Whizbang.Core.DataProtection;
using Whizbang.Core.Perspectives;
using Whizbang.Core.Querying;

namespace Whizbang.Core.Tests.Querying;

/// <summary>
/// The protected-member guard of Whizbang's SQL engine (#3166, #2918): a sealed member cannot be filtered or ordered by;
/// an indexed sealed member answers equality and membership through its lookup hash; a plaintext member is queried as any
/// other.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Querying/PerspectiveProtectedQuery.cs</code-under-test>
[NotInParallel("ProtectedTypes is process-wide")]
public class PerspectiveProtectedQueryTests {
  private sealed class GuardedModel;
  private sealed class OtherModel;

  static PerspectiveProtectedQueryTests() {
    ProtectedTypes.RegisterDocument(typeof(GuardedModel), _ => [null], ["Id"], [
      new ProtectedMember("Nickname", "PersonalData", null, 0) { Storage = ProtectedStorage.Plaintext },
      new ProtectedMember("Secret", "PersonalData", null, 0) { Storage = ProtectedStorage.Ciphertext },
      new ProtectedMember("Email", "PersonalData", "Contact", 0) { Indexed = true },
    ]);
  }

  private static QueryMemberPath _data(string name) =>
    new(PerspectiveRowPart.Data, [new PerspectiveQueryMember(name, name, typeof(string), PerspectiveQueryMemberShape.Scalar)]);

  private static PerspectiveQuery _filter(QueryPredicate filter) => new(filter, []);

  [Test]
  public async Task APlaintextMember_IsLeftAsItIsAsync() {
    var query = _filter(new QueryComparison(_data("Nickname"), QueryComparisonOperator.Equal, "ada"));

    var guarded = PerspectiveProtectedQuery.Guard(typeof(GuardedModel), query, ProtectedStorage.Ciphertext);

    await Assert.That(guarded).IsSameReferenceAs(query);
  }

  [Test]
  public async Task ASealedMember_CannotBeComparedMatchedOrOrderedAsync() {
    QueryPredicate[] refused = [
      new QueryComparison(_data("Secret"), QueryComparisonOperator.Equal, "s"),
      new QueryComparison(_data("Secret"), QueryComparisonOperator.GreaterThan, "s"),
      new QueryMembership(_data("Secret"), ["s"]),
      new QueryTextMatch(_data("Secret"), QueryTextMatchKind.Contains, "s"),
      new QueryTextMatch(_data("Email"), QueryTextMatchKind.Contains, "a"),
    ];

    foreach (var predicate in refused) {
      await Assert.That(() => PerspectiveProtectedQuery.Guard(typeof(GuardedModel), _filter(new QueryNot(predicate)), ProtectedStorage.Ciphertext))
        .Throws<ProtectedDataException>();
    }
    await Assert.That(() => PerspectiveProtectedQuery.Guard(
        typeof(GuardedModel), new PerspectiveQuery(null, [new QueryMemberOrder(_data("Secret"), Descending: false)]), ProtectedStorage.Ciphertext))
      .Throws<ProtectedDataException>();
  }

  [Test]
  public async Task AnIndexedSealedMember_AnswersEqualityThroughItsLookupHashAsync() {
    var query = _filter(new QueryAnyOf([
      new QueryComparison(_data("Email"), QueryComparisonOperator.Equal, "a@example.com"),
      new QueryComparison(_data("Email"), QueryComparisonOperator.NotEqual, "a@example.com"),
      new QueryMembership(_data("Email"), ["a@example.com", null]),
    ]));

    var guarded = (QueryAnyOf)PerspectiveProtectedQuery.Guard(
      typeof(GuardedModel), query, ProtectedStorage.Ciphertext, (member, value, type) => $"hash({member.Purpose}:{value}:{type.Name})").Filter!;

    var equal = (QueryProtectedLookup)guarded.Operands[0];
    var notEqual = (QueryProtectedLookup)guarded.Operands[1];
    var membership = (QueryProtectedLookup)guarded.Operands[2];
    await Assert.That(equal.Hashes.Single()).IsEqualTo("hash(Contact:a@example.com:String)");
    await Assert.That(notEqual.NotEqual).IsTrue();
    await Assert.That(membership.Hashes).Count().IsEqualTo(2);
    await Assert.That(membership.Hashes[1]).IsNull();
  }

  [Test]
  public async Task AServiceDefaultOfPlaintext_LeavesAMemberWithoutStorageOfItsOwnQueryableAsync() {
    var query = _filter(new QueryTextMatch(_data("Email"), QueryTextMatchKind.Contains, "a"));

    var guarded = PerspectiveProtectedQuery.Guard(typeof(GuardedModel), query, ProtectedStorage.Plaintext);

    await Assert.That(guarded.Filter).IsSameReferenceAs(query.Filter);
  }

  [Test]
  public async Task AModelWithoutProtectedMembers_AndTheRowsOtherParts_AreLeftAloneAsync() {
    var query = _filter(new QueryAllOf([
      new QueryComparison(_data("Secret"), QueryComparisonOperator.Equal, "s"),
      new QueryComparison(new QueryMemberPath(PerspectiveRowPart.Scope, [PerspectiveRowMembers.Scope[0]]), QueryComparisonOperator.Equal, "t"),
    ]));

    var guarded = PerspectiveProtectedQuery.Guard(typeof(OtherModel), query, ProtectedStorage.Ciphertext);

    await Assert.That(((QueryAllOf)guarded.Filter!).Operands[0]).IsTypeOf<QueryComparison>();
  }

  [Test]
  public async Task NestedPredicates_AreGuardedTooAsync() {
    var element = new QueryComparison(_data("Secret"), QueryComparisonOperator.Equal, "s");
    var list = new QueryMemberPath(PerspectiveRowPart.Data, [new PerspectiveQueryMember("Items", "Items", typeof(object), PerspectiveQueryMemberShape.List)]);
    var subtype = new PerspectiveQueryMemberSubtype("x", typeof(object), []);

    await Assert.That(() => PerspectiveProtectedQuery.Guard(typeof(GuardedModel), _filter(new QueryQuantified(list, QueryQuantifier.Some, element)), ProtectedStorage.Ciphertext))
      .Throws<ProtectedDataException>();
    await Assert.That(() => PerspectiveProtectedQuery.Guard(typeof(GuardedModel), _filter(new QuerySubtype(list, subtype, element)), ProtectedStorage.Ciphertext))
      .Throws<ProtectedDataException>();
    var alone = _filter(new QuerySubtype(list, subtype, null));
    await Assert.That(PerspectiveProtectedQuery.Guard(typeof(GuardedModel), alone, ProtectedStorage.Ciphertext).Filter).IsEqualTo(alone.Filter);
  }

  [Test]
  public async Task AMemberConvertingToPlaintext_IsGuardedAsSealed_UntilItsRowsAreRewrittenAsync() {
    // #3186: Nickname is stored as plaintext now, but its rows may still hold the envelope an earlier storage wrote.
    var conversions = new ProtectedStorageConversions();
    conversions.Replace([(typeof(GuardedModel), "Nickname")]);
    var compare = _filter(new QueryComparison(_data("Nickname"), QueryComparisonOperator.Equal, "ada"));
    var order = new PerspectiveQuery(null, [new QueryMemberOrder(_data("Nickname"), Descending: false)]);

    await Assert.That(() => PerspectiveProtectedQuery.Guard(typeof(GuardedModel), compare, ProtectedStorage.Ciphertext, conversions: conversions))
      .Throws<ProtectedDataException>();
    await Assert.That(() => PerspectiveProtectedQuery.Guard(typeof(GuardedModel), order, ProtectedStorage.Ciphertext, conversions: conversions))
      .Throws<ProtectedDataException>();

    conversions.Replace([]);

    await Assert.That(PerspectiveProtectedQuery.Guard(typeof(GuardedModel), compare, ProtectedStorage.Ciphertext, conversions: conversions))
      .IsSameReferenceAs(compare).Because("once its rows are rewritten the member is queried as any other");
  }

  [Test]
  public async Task AServiceDefaultChangedToPlaintext_IsGuardedAsSealed_WhileTheMemberConvertsAsync() {
    var conversions = new ProtectedStorageConversions();
    conversions.Replace([(typeof(GuardedModel), "Email")]);
    var match = _filter(new QueryTextMatch(_data("Email"), QueryTextMatchKind.Contains, "a"));

    await Assert.That(() => PerspectiveProtectedQuery.Guard(typeof(GuardedModel), match, ProtectedStorage.Plaintext, conversions: conversions))
      .Throws<ProtectedDataException>();
  }

  [Test]
  public async Task NullArguments_AreRefusedAsync() {
    await Assert.That(() => PerspectiveProtectedQuery.Guard(null!, PerspectiveQuery.All, ProtectedStorage.Ciphertext)).Throws<ArgumentNullException>();
    await Assert.That(() => PerspectiveProtectedQuery.Guard(typeof(GuardedModel), null!, ProtectedStorage.Ciphertext)).Throws<ArgumentNullException>();
  }
}
