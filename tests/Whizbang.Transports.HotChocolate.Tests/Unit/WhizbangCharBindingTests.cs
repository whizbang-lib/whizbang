// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using HotChocolate;
using HotChocolate.Execution;
using HotChocolate.Execution.Configuration;
using HotChocolate.Types;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Whizbang.Transports.HotChocolate.Querying;

namespace Whizbang.Transports.HotChocolate.Tests.Unit;

/// <summary>
/// Whizbang binds <c>char</c> to <c>String</c> only when the host has not bound it (#3166): a host's own binding,
/// declared before or after <c>AddWhizbangLenses</c>, is the one the schema uses.
/// </summary>
/// <code-under-test>src/Whizbang.Transports.HotChocolate/Querying/WhizbangCharBinding.cs</code-under-test>
public class WhizbangCharBindingTests {
  private static async Task<string> _schemaAsync(Action<IRequestExecutorBuilder, Action> configure) {
    var services = new ServiceCollection();
    var builder = services.AddGraphQL().WithoutRequestTimeLimit()
      .AddQueryType(d => d.Name(OperationTypeNames.Query).Field("grade").Resolve<char>(_ => 'A'));
    configure(builder, () => builder.AddWhizbangLenses());
    await using var provider = services.BuildServiceProvider();
    return (await provider.GetRequestExecutorAsync()).Schema.ToString();
  }

  [Test]
  public async Task WithNoHostBinding_ACharIsAStringAsync() {
    var sdl = await _schemaAsync((_, whizbang) => whizbang());

    await Assert.That(sdl).Contains("grade: String!");
  }

  [Test]
  public async Task AHostBindingBeforeWhizbangs_IsKeptAsync() {
    var sdl = await _schemaAsync((builder, whizbang) => {
      builder.BindRuntimeType<char, IdType>();
      whizbang();
    });

    await Assert.That(sdl).Contains("grade: ID!");
  }

  [Test]
  public async Task AHostBindingAfterWhizbangs_IsKeptAsync() {
    var sdl = await _schemaAsync((builder, whizbang) => {
      whizbang();
      builder.BindRuntimeType<char, IdType>();
    });

    await Assert.That(sdl).Contains("grade: ID!");
  }

  [Test]
  public async Task KeepingTheHostsBinding_IsLoggedAsync() {
    var logs = new List<string>();
    var schema = SchemaBuilder.New().BindRuntimeType<char, IdType>();
    await using var services = new ServiceCollection()
      .AddLogging(logging => logging.AddProvider(new ListLogger(logs)))
      .BuildServiceProvider();
    await using var silent = new ServiceCollection().BuildServiceProvider();

    await Assert.That(WhizbangCharBinding.TryBind(schema, services)).IsFalse();
    await Assert.That(logs.Single()).Contains("binds char already");
    await Assert.That(WhizbangCharBinding.TryBind(schema, silent)).IsFalse();
    await Assert.That(WhizbangCharBinding.TryBind(SchemaBuilder.New(), silent)).IsTrue();
  }

  [Test]
  public async Task NullArguments_AreRefusedAsync() {
    await using var services = new ServiceCollection().BuildServiceProvider();
    await Assert.That(() => WhizbangCharBinding.TryBind(null!, services)).Throws<ArgumentNullException>();
    await Assert.That(() => WhizbangCharBinding.TryBind(SchemaBuilder.New(), null!)).Throws<ArgumentNullException>();
  }

  private sealed class ListLogger(List<string> messages) : ILogger, ILoggerProvider {
    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
    public bool IsEnabled(LogLevel logLevel) => true;
    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
      messages.Add(formatter(state, exception));
    public ILogger CreateLogger(string categoryName) => this;
    public void Dispose() { }
  }
}
