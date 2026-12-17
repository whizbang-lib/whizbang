// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Transports.HotChocolate.Postgres.Integration.Tests.Baseline;

/// <summary>
/// The pins compare a schema without its descriptions (#3166): every description is removed whole, whatever it holds,
/// and the shape that is left is compared exactly.
/// </summary>
public sealed class PinnedSchemaTests {
  private const string DESCRIBED = """"
    "A type with a \"quoted\" description."
    type Query {
      "A field."
      items(
        "An argument whose description holds \"quotes\", a comma, and key: String."
        first: Int
        """
        A block description
        over two lines, with "quotes".
        """
        where: ItemFilter = { name: "a, b" }
      ): [Item!]!
    }

    """Described in a block on one line."""
    input ItemFilter {
      "The name."
      name: String
    }

    type Item {
      name: String!
    }

    enum Kind {
      "A value."
      ALPHA
      BETA
    }
    """";

  private const string BARE = """
    type Query {
      items(first: Int, where: ItemFilter = { name: "a, b" }): [Item!]!
    }

    input ItemFilter {
      name: String
    }

    type Item {
      name: String!
    }

    enum Kind {
      ALPHA
      BETA
    }
    """;

  [Test]
  public async Task Descriptions_AreRemovedWhole_AndTheShapeIsComparedExactlyAsync() {
    await Assert.That(PinnedSchema.Normalize(DESCRIBED)).IsEqualTo(PinnedSchema.Normalize(BARE));
    await Assert.That(PinnedSchema.Normalize(DESCRIBED)).Contains("= { name: \"a, b\" }")
      .Because("a default value is the schema's, not a description");
    await Assert.That(PinnedSchema.Normalize(BARE.Replace("first: Int", "first: Int!", StringComparison.Ordinal)))
      .IsNotEqualTo(PinnedSchema.Normalize(BARE));
  }

  [Test]
  public async Task Members_NameEachTypeFieldArgumentAndValue_SoAnAddedArgumentOnlyAddsAsync() {
    var members = PinnedSchema.Members(DESCRIBED);
    var withAnother = PinnedSchema.Members(BARE.Replace("first: Int,", "first: Int, last: Int,", StringComparison.Ordinal));

    await Assert.That(members).Contains("Query.items: [Item!]!");
    await Assert.That(members).Contains("Query.items(first: Int)");
    await Assert.That(members).Contains("ItemFilter.name: String");
    await Assert.That(members).Contains("Kind.ALPHA");
    await Assert.That(members.Where(m => !withAnother.Contains(m))).IsEmpty();
    await Assert.That(withAnother).Contains("Query.items(last: Int)");
    await Assert.That(PinnedSchema.Members("scalar Long\nunion U = Item\ntype Item { a: Int }\nschema { query: Item }")).Contains("Long").And.Contains("U");
  }
}
