// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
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

  private interface ILens;
  private sealed class PassThroughLens : ILens;
  private sealed class OtherLens : ILens;
  private sealed class UnresolvableLens(IDisposable missing) : ILens {
    public IDisposable Missing { get; } = missing;
  }

  private sealed class CapturingLogger : ILogger, ILoggerProvider {
    public List<string> Messages { get; } = [];
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      Messages.Add(formatter(state, exception));
    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
  }

  [Test]
  public async Task AVerifiedImplementation_OrNoneRegistered_RunsOnTheSqlEngineAsync() {
    await using var verified = new ServiceCollection().AddScoped<ILens, PassThroughLens>().BuildServiceProvider();
    await using var none = new ServiceCollection().BuildServiceProvider();

    await Assert.That(WhizbangLensQueryEngine.RunsOnSql(verified, typeof(ILens), [typeof(PassThroughLens)])).IsTrue();
    await Assert.That(WhizbangLensQueryEngine.RunsOnSql(none, typeof(ILens), [])).IsTrue();
  }

  [Test]
  public async Task AnImplementationTheBuildDidNotRead_KeepsItsOwnQuery_AndWarnsAsync() {
    var logs = new CapturingLogger();
    await using var services = new ServiceCollection()
      .AddLogging(builder => builder.AddProvider(logs))
      .AddScoped<ILens, OtherLens>()
      .BuildServiceProvider();

    var onSql = WhizbangLensQueryEngine.RunsOnSql(services, typeof(ILens), [typeof(PassThroughLens)]);

    await Assert.That(onSql).IsFalse();
    await Assert.That(logs.Messages.Single()).Contains("WHIZ066").And.Contains(nameof(OtherLens));
  }

  [Test]
  public async Task ALensThatCannotBeResolved_KeepsItsOwnQuery_AndSaysWhyAsync() {
    var logs = new CapturingLogger();
    await using var application = new ServiceCollection()
      .AddLogging(builder => builder.AddProvider(logs))
      .AddScoped<ILens, UnresolvableLens>()
      .BuildServiceProvider();
    // A schema's services reach the application's through the root accessor; without a logger, nothing is written.
    await using var schema = new ServiceCollection()
      .AddSingleton<IRootServiceProviderAccessor>(new RootAccessor(application))
      .BuildServiceProvider();
    await using var silent = new ServiceCollection().AddScoped<ILens, UnresolvableLens>().BuildServiceProvider();

    await Assert.That(WhizbangLensQueryEngine.RunsOnSql(schema, typeof(ILens), [typeof(UnresolvableLens)])).IsFalse();
    await Assert.That(logs.Messages.Single()).Contains("could not be resolved");
    await Assert.That(WhizbangLensQueryEngine.RunsOnSql(silent, typeof(ILens), [])).IsFalse();
  }

  [Test]
  public async Task NullArguments_AreRefusedAsync() {
    await using var services = new ServiceCollection().BuildServiceProvider();
    await Assert.That(() => WhizbangLensQueryEngine.RunsOnSql(null!, typeof(ILens), [])).Throws<ArgumentNullException>();
    await Assert.That(() => WhizbangLensQueryEngine.RunsOnSql(services, null!, [])).Throws<ArgumentNullException>();
    await Assert.That(() => WhizbangLensQueryEngine.RunsOnSql(services, typeof(ILens), null!)).Throws<ArgumentNullException>();
    await Assert.That(() => WhizbangLensQueryEngine.Of(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => WhizbangLensQueryEngine.IsSql(null!)).Throws<ArgumentNullException>();
  }
}
