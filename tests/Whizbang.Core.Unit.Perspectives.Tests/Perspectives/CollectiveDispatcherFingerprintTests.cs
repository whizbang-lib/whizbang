// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Linq.Expressions;
using Microsoft.Extensions.DependencyInjection;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Lenses;
using Whizbang.Core.Messaging;
using Whizbang.Core.Perspectives;

namespace Whizbang.Core.Tests.Perspectives;

/// <summary>
/// <see cref="CollectiveDispatcher.FingerprintAsync"/> and the defaults of the seams it reaches (#3028 addendum A.5): the
/// executor of the entry's model and the resolver of the collective's scope kind render the fingerprints, a missing one is
/// no fingerprint, and a seam a driver does not implement renders none.
/// </summary>
[Category("Unit")]
[Category("CollectiveEvents")]
public class CollectiveDispatcherFingerprintTests {
  private static readonly CollectiveSpecFingerprints _rendered = new([1], [2]);

  [Test]
  public async Task FingerprintAsync_ThroughTheModelsExecutor_AndTheScopesResolver_ReturnsWhatItRendersAsync() {
    var executor = new RenderingExecutor(typeof(JobModel));
    var dispatcher = _build([new StubResolver("tenant")], [new RenderingExecutor(typeof(OtherModel)), executor]);

    var rendered = await dispatcher.FingerprintAsync(_entry, new Archive(new TenantScope("t-1")), new object());

    await Assert.That(rendered).IsSameReferenceAs(_rendered);
    await Assert.That(executor.Handler).IsTypeOf<JobHandler>().Because("the handler is the one the container serves");
    await Assert.That(executor.Resolver!.ScopeKind).IsEqualTo("tenant");
  }

  [Test]
  public async Task FingerprintAsync_WithNoResolverOrNoExecutor_ReturnsNoneAsync() {
    var evt = new Archive(new TenantScope("t-1"));

    var noResolver = await _build([new StubResolver("workspace")], [new RenderingExecutor(typeof(JobModel))])
      .FingerprintAsync(_entry, evt, new object());
    var noExecutor = await _build([new StubResolver("tenant")], [new RenderingExecutor(typeof(OtherModel))])
      .FingerprintAsync(_entry, evt, new object());

    await Assert.That(noResolver).IsNull();
    await Assert.That(noExecutor).IsNull();
  }

  [Test]
  public async Task FingerprintAsync_RefusesNullArgumentsAsync() {
    var dispatcher = _build([], []);
    var evt = new Archive(new TenantScope("t-1"));

    await Assert.That(async () => await dispatcher.FingerprintAsync(null!, evt, new object())).Throws<ArgumentNullException>();
    await Assert.That(async () => await dispatcher.FingerprintAsync(_entry, null!, new object())).Throws<ArgumentNullException>();
    await Assert.That(async () => await dispatcher.FingerprintAsync(_entry, evt, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheSeamsDefaults_RenderNothing_AndASpecInheritsItsOptionsAsync() {
    ICollectiveEventExecutor executor = new ApplyOnlyExecutor();
    ICollectiveDispatcher dispatcher = new DispatchOnlyDispatcher();
    IPerspectiveRunner runner = new RewindOnlyRunnerShell();
    ICollectiveSpecSetters untyped = new SettersOnlySpec();
    ICollectiveSpecSetters typed = new CollectiveSpec<JobModel>(s => s.SetProperty(j => j.Status, "x")) {
      Options = new CollectiveApplyOptions { SoftDeletedRows = SoftDeletedRowTreatment.Skip },
    };
    var evt = new Archive(new TenantScope("t-1"));

    await Assert.That(await executor.FingerprintAsync(_entry, new JobHandler(), evt, new StubResolver("tenant"), new object())).IsNull();
    await Assert.That(await dispatcher.FingerprintAsync(_entry, evt, new object())).IsNull();
    await Assert.That(await runner.DecideCollectivesAgainAsync(Guid.NewGuid(), "p")).IsNull();
    await Assert.That(untyped.UntypedOptions).IsSameReferenceAs(CollectiveApplyOptions.Inherit);
    await Assert.That(untyped.UntypedWhere).IsNull().Because("a spec with no predicate of its own has none to inspect");
    await Assert.That(typed.UntypedOptions.SoftDeletedRows).IsEqualTo(SoftDeletedRowTreatment.Skip);
    await Assert.That(CollectiveRowRedecision.Unchanged.Decisions).IsEmpty();
    await Assert.That(CollectiveRowRedecision.Unchanged.RowDiffers).IsFalse();
  }

  private static readonly CollectiveApplyEntry _entry = new(
    ModelType: typeof(JobModel), EventType: typeof(Archive), HandlerType: typeof(JobHandler), MethodName: "Apply",
    ScopeHandling: CollectiveScopeHandling.Framework, SpecKind: CollectiveSpecKind.Linq, Invoker: static (handler, _, _) => handler);

  private static CollectiveDispatcher _build(IReadOnlyList<ICollectiveScopeResolver> resolvers, IReadOnlyList<ICollectiveEventExecutor> executors) =>
    new(new ServiceCollection().AddSingleton(new JobHandler()).BuildServiceProvider(), [_entry], resolvers, executors);

  private sealed class JobModel {
    public string Status { get; set; } = string.Empty;
  }

  private sealed class OtherModel;

  private sealed record TenantScope(string TenantId) : CollectiveScope {
    public override string ScopeKind => "tenant";
    public override string ScopeIdentity => ScopeKind + ":" + TenantId;
  }

  private sealed record Archive(CollectiveScope Scope) : ICollectiveEvent;

  private sealed class JobHandler;

  private sealed class StubResolver(string kind) : ICollectiveScopeResolver {
    public string ScopeKind => kind;
    public bool AcceptsPerspective<TModel>() where TModel : class => true;
    public Expression<Func<PerspectiveRow<TModel>, bool>> ScopeFilter<TModel>(ICollectiveScope scope)
      where TModel : class => _ => true;
    public IDisposable EnterContext(ICollectiveScope scope) => new Disposable();
    private sealed class Disposable : IDisposable { public void Dispose() { } }
  }

  private sealed class RenderingExecutor(Type modelType) : ICollectiveEventExecutor {
    public object? Handler { get; private set; }
    public ICollectiveScopeResolver? Resolver { get; private set; }
    public Type ModelType { get; } = modelType;
    public Task<int> ApplyAsync(
        CollectiveApplyEntry entry, object handlerInstance, ICollectiveEvent evt, ICollectiveScopeResolver resolver,
        object dbContextOrSession, Guid collectiveEventId, Func<CancellationToken, ValueTask>? onBatchApplied = null,
        CancellationToken cancellationToken = default) => Task.FromResult(0);
    public Task<CollectiveSpecFingerprints?> FingerprintAsync(
        CollectiveApplyEntry entry, object handlerInstance, ICollectiveEvent evt, ICollectiveScopeResolver resolver,
        object dbContextOrSession, CancellationToken cancellationToken = default) {
      Handler = handlerInstance;
      Resolver = resolver;
      return Task.FromResult<CollectiveSpecFingerprints?>(_rendered);
    }
  }

  private sealed class ApplyOnlyExecutor : ICollectiveEventExecutor {
    public Type ModelType => typeof(JobModel);
    public Task<int> ApplyAsync(
        CollectiveApplyEntry entry, object handlerInstance, ICollectiveEvent evt, ICollectiveScopeResolver resolver,
        object dbContextOrSession, Guid collectiveEventId, Func<CancellationToken, ValueTask>? onBatchApplied = null,
        CancellationToken cancellationToken = default) => Task.FromResult(0);
  }

  private sealed class DispatchOnlyDispatcher : ICollectiveDispatcher {
    public Task<CollectiveDispatchResult> DispatchAsync(
        ICollectiveEvent evt, Guid collectiveEventId, object dbContextOrSession,
        Func<CancellationToken, ValueTask>? onBatchApplied = null, CancellationToken cancellationToken = default) =>
      Task.FromResult(new CollectiveDispatchResult(0, 0));
  }

  private sealed class RewindOnlyRunnerShell : IPerspectiveRunner {
    public Type PerspectiveType => typeof(object);

    public Task<PerspectiveCursorCompletion> RunAsync(
        Guid streamId, string perspectiveName, Guid? lastProcessedEventId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task<PerspectiveCursorCompletion> RewindAndRunAsync(
        Guid streamId, string perspectiveName, Guid triggeringEventId, CancellationToken cancellationToken = default) =>
      throw new NotSupportedException();

    public Task BootstrapSnapshotAsync(
        Guid streamId, string perspectiveName, Guid lastProcessedEventId, CancellationToken cancellationToken = default) =>
      Task.CompletedTask;
  }

  private sealed class SettersOnlySpec : ICollectiveSpecSetters {
    public LambdaExpression UntypedSetters => (Expression<Func<int>>)(() => 0);
  }
}
