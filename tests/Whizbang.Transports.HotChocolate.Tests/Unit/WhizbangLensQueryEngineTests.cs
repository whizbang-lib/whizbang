// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Whizbang.Core.Configuration;
using Whizbang.Core.Querying;
using Whizbang.Transports.HotChocolate.Querying;

namespace Whizbang.Transports.HotChocolate.Tests.Unit;

/// <summary>
/// Which engine a schema's generated lens fields run on (#3166): the service's one setting,
/// <see cref="WhizbangCoreOptions.QueryEngine"/>, found through the schema's services or the application's, and Whizbang's
/// SQL engine when the service sets nothing.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Querying/WhizbangLensQueryEngine.cs</code-under-test>
public class WhizbangLensQueryEngineTests {
  private sealed class RootAccessor(IServiceProvider application) : IRootServiceProviderAccessor {
    public IServiceProvider ServiceProvider { get; } = application;
  }

  [Test]
  public async Task NoSetting_IsTheWhizbangSqlEngineAsync() {
    await using var services = new ServiceCollection().BuildServiceProvider();

    await Assert.That(WhizbangLensQueryEngine.Of(services)).IsEqualTo(QueryEngine.WhizbangSql);
  }

  [Test]
  public async Task TheOptions_DecideAsync() {
    await using var services = new ServiceCollection()
      .AddSingleton(Options.Create(new WhizbangCoreOptions { QueryEngine = QueryEngine.EFCore }))
      .BuildServiceProvider();

    await Assert.That(WhizbangLensQueryEngine.Of(services)).IsEqualTo(QueryEngine.EFCore);
  }

  [Test]
  public async Task TheOptionsSingleton_DecidesWhenNoOptionsWrapperIsRegisteredAsync() {
    await using var services = new ServiceCollection()
      .AddSingleton(new WhizbangCoreOptions { QueryEngine = QueryEngine.EFCore })
      .BuildServiceProvider();

    await Assert.That(WhizbangLensQueryEngine.Of(services)).IsEqualTo(QueryEngine.EFCore);
  }

  [Test]
  public async Task ASchemasServices_ReachTheApplicationsThroughTheRootAccessorAsync() {
    await using var application = new ServiceCollection()
      .AddSingleton(Options.Create(new WhizbangCoreOptions { QueryEngine = QueryEngine.EFCore }))
      .BuildServiceProvider();
    await using var schema = new ServiceCollection()
      .AddSingleton<IRootServiceProviderAccessor>(new RootAccessor(application))
      .BuildServiceProvider();

    await Assert.That(WhizbangLensQueryEngine.Of(schema)).IsEqualTo(QueryEngine.EFCore);
  }

  [Test]
  public async Task NullArguments_AreRefusedAsync() {
    await Assert.That(() => WhizbangLensQueryEngine.Of(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => WhizbangLensQueryEngine.IsSql(null!)).Throws<ArgumentNullException>();
  }
}
