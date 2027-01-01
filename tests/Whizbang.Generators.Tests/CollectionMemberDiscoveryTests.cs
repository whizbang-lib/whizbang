// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;
using Whizbang.Generators.Shared.Models;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The collections Entity Framework fills in place in a perspective model's mapped document (#3176): the one answer the
/// configuration generator emits property access from and WHIZ206 reports from.
/// </summary>
/// <docs>operations/deployment/native-aot</docs>
public class CollectionMemberDiscoveryTests {
  [RequiresAssemblyFiles]
  private static IReadOnlyList<(string Path, bool HasSetter)> _discover(string types) {
    var source = $$"""
      using System;
      using System.Collections.Generic;
      using System.Collections.Immutable;
      using Whizbang.Core.Perspectives;

      namespace TestApp;

      {{types}}
      """;
    var compilation = AnalyzerTestHelper.CreateCompilationWithFrameworkReferences(source);
    var model = compilation.GetTypeByMetadataName("TestApp.Model")!;
    return [.. CollectionMemberDiscovery.From(model).Select(static c => (c.Path, c.HasSetter))];
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task InheritedMembers_AreWalked_EachNameOnceAsync() {
    var found = _discover("""
      public class Base {
        public virtual List<string> Tags { get; set; } = [];
        public List<string> Notes { get; init; } = [];
      }
      public class Model : Base {
        public override List<string> Tags { get; set; } = [];
      }
      """);

    await Assert.That(found).IsEquivalentTo([("Tags", true), ("Notes", false)])
      .Because("Entity Framework maps an inherited member as its own, and an override is still one member");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task APhysicalFieldLeftInTheDocument_IsStillACollection_AndAJsonbOneIsNotAsync() {
    var found = _discover("""
      public class Model {
        [PhysicalField(ColumnType = "text[]")]
        public List<string> Kept { get; init; } = [];
        [PhysicalField]
        public List<string> Promoted { get; init; } = [];
      }
      """);

    await Assert.That(found).IsEquivalentTo([("Kept", false)])
      .Because("only a field stored in a jsonb column, declared or by default (a collection's default), is left out of the document");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ImmutableAndInterfaceCollections_AreCollections_AndOtherGenericsAreNotAsync() {
    var found = _discover("""
      public class Pair<TFirst, TSecond> { public TFirst? First { get; set; } public TSecond? Second { get; set; } }
      public class Model {
        public ImmutableList<string> Frozen { get; init; } = ImmutableList<string>.Empty;
        public IReadOnlyList<string> Viewed { get; set; } = [];
        public Pair<string, int> Both { get; set; } = new();
        public Guid? Maybe { get; set; }
        public Tier Level { get; set; }
        public Money Cost { get; set; }
      }
      public enum Tier { Low, High }
      public struct Money { public decimal Amount { get; set; } public List<string> Notes { get; set; } }
      """);

    await Assert.That(found).IsEquivalentTo([("Frozen", false), ("Viewed", true), ("Cost.Notes", true)])
      .Because("a struct is walked like a class; a generic that is not a collection, a nullable and an enum are values");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task ACycleThroughAnInheritedMember_StopsTheWalkAsync() {
    var found = _discover("""
      public class NodeBase { public List<Model> Children { get; set; } = []; }
      public class Model : NodeBase { public string Name { get; set; } = ""; }
      """);

    await Assert.That(found).IsEquivalentTo([("Children", true)])
      .Because("the walk visits a type once per path, so a cycle the opaque rule does not see still ends");
  }

  [Test]
  public async Task NoNamedModel_HasNoCollectionsAsync() {
    await Assert.That(CollectionMemberDiscovery.From(null)).IsEmpty()
      .Because("a model type argument that is not a named type (a type parameter) has nothing to walk");
  }

  [Test]
  [RequiresAssemblyFiles]
  public async Task AnOpaqueModel_HasNoCollectionsAsync() {
    var found = _discover("""
      public abstract class Shape { }
      public class Model {
        public Shape? Main { get; set; }
        public List<string> Tags { get; set; } = [];
      }
      """);

    await Assert.That(found).IsEmpty();
  }
}
