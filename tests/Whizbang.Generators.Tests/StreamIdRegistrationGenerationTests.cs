// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Generators.Tests;

/// <summary>
/// The generated registrations name each model's <c>[StreamId]</c> property when it is a Guid (#2302) or a
/// <c>[WhizbangId]</c> (#3107), or the nullable of either, so a filter on it can also be answered by the row's primary
/// key. A key the row's Guid id cannot be compared with is left out.
/// </summary>
/// <code-under-test>src/Whizbang.Data.EFCore.Postgres.Generators/EFCoreServiceRegistrationGenerator.cs</code-under-test>
/// <docs>fundamentals/perspectives/physical-fields#stream-id-filters</docs>
[Category("Unit")]
public class StreamIdRegistrationGenerationTests {
  private const string REGISTER = "Whizbang.Data.EFCore.Postgres.QueryTranslation.StreamIdRegistry.Register<";

  private const string ORDER_REGISTERED = REGISTER + "global::TestApp.OrderDto>(\"OrderId\");";

  private static string _source(string streamIdDeclaration) => $$"""
    using System;
    using Microsoft.EntityFrameworkCore;
    using Whizbang.Core;
    using Whizbang.Core.Perspectives;
    using Whizbang.Data.EFCore.Custom;

    namespace TestApp;

    public record OrderDto {
      {{streamIdDeclaration}}
      public string Name { get; init; } = string.Empty;
    }

    public class OrderPerspective(IPerspectiveStore<OrderDto> store)
      : IPerspectiveFor<OrderDto, OrderCreated> {
      public OrderDto Apply(OrderDto currentData, OrderCreated @event) => currentData;
    }

    public record OrderCreated : IEvent;

    [WhizbangId]
    public readonly partial struct OrderKey;

    /// <summary>The shape of a strongly-typed id, without [WhizbangId]: the runtime registers no stored form for it.</summary>
    public readonly struct LookalikeKey {
      public Guid Value { get; init; }
      public static LookalikeKey From(Guid value) => new() { Value = value };
    }

    [WhizbangDbContext]
    public class TestDbContext : DbContext {
      public TestDbContext(DbContextOptions<TestDbContext> options) : base(options) { }
    }
    """;

  private static async Task<string> _generatedAsync(string streamIdDeclaration) {
    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(_source(streamIdDeclaration));
    return string.Concat(result.GeneratedSources.Select(s => s.SourceText.ToString()));
  }

  [Test]
  public async Task GuidStreamId_IsRegisteredAsync() {
    var code = await _generatedAsync("[StreamId] public Guid OrderId { get; init; }");

    await Assert.That(code).Contains(ORDER_REGISTERED);
  }

  [Test]
  public async Task NullableGuidStreamId_IsRegisteredAsync() {
    var code = await _generatedAsync("[StreamId] public Guid? OrderId { get; init; }");

    await Assert.That(code).Contains(ORDER_REGISTERED);
  }

  /// <summary>A strongly-typed stream id is answered by the primary key at run time (#3097), so it is registered (#3107).</summary>
  [Test]
  public async Task WhizbangIdStreamId_IsRegisteredAsync() {
    var code = await _generatedAsync("[StreamId] public OrderKey OrderId { get; init; }");

    await Assert.That(code).Contains(ORDER_REGISTERED);
  }

  [Test]
  public async Task NullableWhizbangIdStreamId_IsRegisteredAsync() {
    var code = await _generatedAsync("[StreamId] public OrderKey? OrderId { get; init; }");

    await Assert.That(code).Contains(ORDER_REGISTERED);
  }

  /// <summary>
  /// A type shaped like an id but without <c>[WhizbangId]</c> is not one the runtime rewrites: it registers no stored
  /// form, so registering the property would name a key nothing reads.
  /// </summary>
  [Test]
  public async Task LookalikeIdStreamId_IsNotRegisteredAsync() {
    var code = await _generatedAsync("[StreamId] public LookalikeKey OrderId { get; init; }");

    await Assert.That(code).DoesNotContain(REGISTER);
  }

  [Test]
  public async Task StringStreamId_IsNotRegisteredAsync() {
    var code = await _generatedAsync("[StreamId] public string OrderId { get; init; } = string.Empty;");

    await Assert.That(code).DoesNotContain(REGISTER)
      .Because("the row's id is a Guid, so the database has no primary-key comparison for a string key");
  }

  [Test]
  public async Task NoStreamId_IsNotRegisteredAsync() {
    var code = await _generatedAsync("public Guid OrderId { get; init; }");

    await Assert.That(code).DoesNotContain(REGISTER);
  }

  /// <summary>A stream id the model gets from a base class is registered as its own would be (#2746).</summary>
  [Test]
  public async Task InheritedStreamId_IsRegisteredAsync() {
    var source = _source("").Replace(
      "public record OrderDto {",
      "public record OrderBase { [StreamId] public Guid OrderId { get; init; } }\n\npublic record OrderDto : OrderBase {",
      StringComparison.Ordinal);

    var result = await GeneratorTestHelpers.RunServiceRegistrationGeneratorAsync(source);

    await Assert.That(string.Concat(result.GeneratedSources.Select(s => s.SourceText.ToString()))).Contains(ORDER_REGISTERED);
  }
}
