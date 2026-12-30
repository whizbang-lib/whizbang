// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// The members of a request-exposed perspective model as a query translates them (#3166): each member's stored key, its
/// shape and what it holds, registered by generated code so the GraphQL SQL provider reads no attribute at run time.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Perspectives/PerspectiveQueryMemberRegistry.cs</code-under-test>
[NotInParallel("PerspectiveQueryMemberRegistry tests share static state")]
public class PerspectiveQueryMemberRegistryTests {
  private sealed class UnregisteredModel;
  private sealed class OrderModel;
  private sealed class AddressModel;
  private sealed class CircleModel;
  private sealed class ReplacedModel;

  private static PerspectiveQueryMember _address() =>
    new("Address", "addr", typeof(AddressModel), PerspectiveQueryMemberShape.Composite) {
      Members = [new("City", "City", typeof(string), PerspectiveQueryMemberShape.Scalar)],
    };

  [Test]
  public async Task AnUnregisteredModel_HasNoMembersAsync() {
    await Assert.That(PerspectiveQueryMemberRegistry.MembersOf(typeof(UnregisteredModel))).IsNull();
    await Assert.That(PerspectiveQueryMemberRegistry.Resolve(typeof(UnregisteredModel), ["Name"])).IsNull();
  }

  [Test]
  public async Task ARegisteredModel_ResolvesAMemberAndANestedMemberByTheirNamesAsync() {
    PerspectiveQueryMemberRegistry.Register<OrderModel>([
      new("Name", "nm", typeof(string), PerspectiveQueryMemberShape.Scalar),
      _address(),
    ]);

    var name = PerspectiveQueryMemberRegistry.Resolve(typeof(OrderModel), ["Name"]);
    var city = PerspectiveQueryMemberRegistry.Resolve(typeof(OrderModel), ["Address", "City"]);

    await Assert.That(name!.JsonKey).IsEqualTo("nm");
    await Assert.That(city!.JsonKey).IsEqualTo("City");
    await Assert.That(PerspectiveQueryMemberRegistry.MembersOf(typeof(OrderModel))!.Count).IsEqualTo(2);
  }

  [Test]
  public async Task APathThroughAMissingMemberOrAScalar_ResolvesToNothingAsync() {
    PerspectiveQueryMemberRegistry.Register<OrderModel>([
      new("Name", "nm", typeof(string), PerspectiveQueryMemberShape.Scalar),
      _address(),
    ]);

    await Assert.That(PerspectiveQueryMemberRegistry.Resolve(typeof(OrderModel), ["Missing"])).IsNull();
    await Assert.That(PerspectiveQueryMemberRegistry.Resolve(typeof(OrderModel), ["Name", "Length"])).IsNull();
    await Assert.That(PerspectiveQueryMemberRegistry.Resolve(typeof(OrderModel), [])).IsNull();
  }

  [Test]
  public async Task AListOrADictionary_ResolvesThroughItsElementAsync() {
    var line = new PerspectiveQueryMember("Lines", "Lines", typeof(List<AddressModel>), PerspectiveQueryMemberShape.List) {
      Element = _address() with { Name = "", JsonKey = "" },
    };
    var counts = new PerspectiveQueryMember("Counts", "Counts", typeof(Dictionary<string, int>), PerspectiveQueryMemberShape.Dictionary) {
      Element = new("", "", typeof(int), PerspectiveQueryMemberShape.Scalar),
    };
    PerspectiveQueryMemberRegistry.Register<ReplacedModel>([line, counts]);

    var city = PerspectiveQueryMemberRegistry.Resolve(typeof(ReplacedModel), ["Lines", "City"]);

    await Assert.That(city!.JsonKey).IsEqualTo("City");
    await Assert.That(PerspectiveQueryMemberRegistry.Resolve(typeof(ReplacedModel), ["Counts"])!.Element!.Type).IsEqualTo(typeof(int));
  }

  [Test]
  public async Task AnAbstractMember_CarriesItsDiscriminatorAndEachSubtypesMembersAsync() {
    var shape = new PerspectiveQueryMember("Shape", "Shape", typeof(object), PerspectiveQueryMemberShape.Composite) {
      Members = [new("Label", "Label", typeof(string), PerspectiveQueryMemberShape.Scalar)],
      Discriminator = "$type",
      Subtypes = [new PerspectiveQueryMemberSubtype("circle", typeof(CircleModel), [
        new("Radius", "Radius", typeof(double), PerspectiveQueryMemberShape.Scalar),
      ])],
    };

    await Assert.That(shape.Discriminator).IsEqualTo("$type");
    await Assert.That(shape.Subtypes.Single().Discriminator).IsEqualTo("circle");
    await Assert.That(shape.Subtypes.Single().Members.Single().Name).IsEqualTo("Radius");
    await Assert.That(shape.Member("Label")!.JsonKey).IsEqualTo("Label");
  }

  [Test]
  public async Task AMemberWithoutMembers_FindsNoneAsync() {
    var scalar = new PerspectiveQueryMember("Name", "Name", typeof(string), PerspectiveQueryMemberShape.Scalar);

    await Assert.That(scalar.Members).IsEmpty();
    await Assert.That(scalar.Subtypes).IsEmpty();
    await Assert.That(scalar.Element).IsNull();
    await Assert.That(scalar.Discriminator).IsNull();
    await Assert.That(scalar.EnumAsName).IsFalse();
    await Assert.That(scalar.Member("Anything")).IsNull();
  }

  [Test]
  public async Task AnEnumStoredByName_SaysSoAsync() {
    var kind = new PerspectiveQueryMember("Kind", "Kind", typeof(DayOfWeek), PerspectiveQueryMemberShape.Scalar) { EnumAsName = true };

    await Assert.That(kind.EnumAsName).IsTrue();
  }

  [Test]
  public async Task RegisteringAgain_ReplacesTheModelsMembersAsync() {
    PerspectiveQueryMemberRegistry.Register<ReplacedModel>([new("Old", "Old", typeof(string), PerspectiveQueryMemberShape.Scalar)]);
    PerspectiveQueryMemberRegistry.Register<ReplacedModel>([new("New", "New", typeof(string), PerspectiveQueryMemberShape.Scalar)]);

    await Assert.That(PerspectiveQueryMemberRegistry.Resolve(typeof(ReplacedModel), ["Old"])).IsNull();
    await Assert.That(PerspectiveQueryMemberRegistry.Resolve(typeof(ReplacedModel), ["New"])).IsNotNull();
  }

  [Test]
  public async Task NullArguments_AreRefusedAsync() {
    await Assert.That(() => PerspectiveQueryMemberRegistry.Register<OrderModel>(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => PerspectiveQueryMemberRegistry.MembersOf(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => PerspectiveQueryMemberRegistry.Resolve(null!, ["Name"])).Throws<ArgumentNullException>();
    await Assert.That(() => PerspectiveQueryMemberRegistry.Resolve(typeof(OrderModel), null!)).Throws<ArgumentNullException>();
    await Assert.That(() => new PerspectiveQueryMember(null!, "k", typeof(string), PerspectiveQueryMemberShape.Scalar))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new PerspectiveQueryMember("n", null!, typeof(string), PerspectiveQueryMemberShape.Scalar))
      .Throws<ArgumentNullException>();
    await Assert.That(() => new PerspectiveQueryMember("n", "k", null!, PerspectiveQueryMemberShape.Scalar))
      .Throws<ArgumentNullException>();
  }
}
