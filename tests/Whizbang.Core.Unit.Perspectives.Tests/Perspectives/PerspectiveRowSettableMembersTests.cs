// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Reflection;
using System.Runtime.CompilerServices;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// Every member of <see cref="PerspectiveRow{TModel}"/> has a public setter that is not init-only, and none is
/// <c>required</c> (#3176).
/// </summary>
/// <remarks>
/// <para>
/// EF Core's query precompiler, which native AOT needs, writes the code that materializes a row. The row is generic, and
/// for a member it reaches through a backing field the precompiler names an unsafe accessor after the generic type, with
/// a backtick in the name, so the generated code does not compile (dotnet/efcore#40022). The generated configuration
/// therefore has EF Core use each member's property instead, which it can do only through a setter it may call outside an
/// object initializer: an <c>init</c> or <c>required</c> member is assigned in generated code that does not compile
/// (CS8852).
/// </para>
/// <para>
/// Object initializers still compile, so code that builds a row is unaffected.
/// </para>
/// </remarks>
/// <docs>operations/deployment/native-aot</docs>
public class PerspectiveRowSettableMembersTests {
  private sealed class Model {
    public string Name { get; set; } = string.Empty;
  }

  private static readonly string[] _members = [
    nameof(PerspectiveRow<>.Id),
    nameof(PerspectiveRow<>.Data),
    nameof(PerspectiveRow<>.Metadata),
    nameof(PerspectiveRow<>.Scope),
    nameof(PerspectiveRow<>.CreatedAt),
    nameof(PerspectiveRow<>.UpdatedAt),
    nameof(PerspectiveRow<>.Version),
    nameof(PerspectiveRow<>.DeletedId),
    nameof(PerspectiveRow<>.DeletedAt),
    // The soft-delete key (#3319): a property, so the generated configuration reaches it through its setter too.
    Whizbang.Core.Perspectives.PerspectiveLives.KEY_MEMBER,
  ];

  [Test]
  public async Task EveryMember_HasAPublicSetter_ThatIsNotInitOnlyAsync() {
    var initOnly = _members
      .Select(static name => typeof(PerspectiveRow<Model>).GetProperty(name)!)
      .Where(static p => p.SetMethod is not { IsPublic: true } set
        || set.ReturnParameter.GetRequiredCustomModifiers().Contains(typeof(IsExternalInit)))
      .Select(static p => p.Name)
      .ToList();

    await Assert.That(initOnly).IsEmpty()
      .Because("the precompiled code assigns each member outside an object initializer, which an init setter refuses");
  }

  [Test]
  public async Task NoMember_IsRequiredAsync() {
    var required = typeof(PerspectiveRow<Model>).GetProperties(BindingFlags.Public | BindingFlags.Instance)
      .Where(static p => p.IsDefined(typeof(RequiredMemberAttribute), inherit: false))
      .Select(static p => p.Name)
      .ToList();

    await Assert.That(required).IsEmpty()
      .Because("a required member makes every materialization outside an object initializer a compile error");
  }

  [Test]
  public async Task EveryMember_CanBeAssigned_AfterTheRowIsBuiltAsync() {
    var id = Guid.CreateVersion7();
    var deleting = Guid.CreateVersion7();
    var at = new DateTimeOffset(2026, 12, 22, 9, 0, 0, TimeSpan.Zero);
    // Assigned one by one after construction, as the precompiled code does; an object initializer would not prove it.
#pragma warning disable IDE0017
    var row = new PerspectiveRow<Model>();

    row.Id = id;
    row.Data = new Model { Name = "row" };
    row.Metadata = new PerspectiveMetadata { EventId = "e1" };
    row.Scope = new PerspectiveScope { TenantId = "t1" };
    row.CreatedAt = DateTime.UnixEpoch;
    row.UpdatedAt = DateTime.UnixEpoch.AddDays(1);
    row.Version = 2;
    row.DeletedId = deleting;
    row.DeletedAt = at;
#pragma warning restore IDE0017

    await Assert.That(row.Id).IsEqualTo(id);
    await Assert.That(row.Data.Name).IsEqualTo("row");
    await Assert.That(row.Metadata.EventId).IsEqualTo("e1");
    await Assert.That(row.Scope.TenantId).IsEqualTo("t1");
    await Assert.That(row.CreatedAt).IsEqualTo(DateTime.UnixEpoch);
    await Assert.That(row.UpdatedAt).IsEqualTo(DateTime.UnixEpoch.AddDays(1));
    await Assert.That(row.Version).IsEqualTo(2);
    await Assert.That(row.DeletedId).IsEqualTo(deleting);
    await Assert.That(row.DeletedAt).IsEqualTo(at);
  }
}
