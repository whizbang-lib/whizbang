// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Time.Testing;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using Whizbang.Core.Messaging;
using Whizbang.Core.Observability;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// #2683: a host whose stop the test drives. The detached stages' grace period is configured through
/// <c>Whizbang:DetachedStages:ShutdownGracePeriod</c> and runs on a fake clock, so a test moves time past it by a signal
/// of its own and never waits on the real clock.
/// </summary>
internal sealed class DetachedStageGraceEnvironment {
  /// <summary>The grace period configured for every test that uses this environment.</summary>
  public static readonly TimeSpan GRACE = TimeSpan.FromSeconds(5);

  public FakeTimeProvider Time { get; } = new();
  public CancellationTokenSource Stopping { get; } = new();
  public FakeLogCollector Logs { get; } = new();

  /// <summary>Registers the framework defaults, the fake clock, the controllable host and the configured grace period.</summary>
  public void AddTo(IServiceCollection services, TimeSpan? grace = null) {
    services.TryAddWhizbangDefaults();
    services.AddLogging(builder => builder.AddProvider(new FakeLoggerProvider(Logs)));
    services.AddSingleton<TimeProvider>(Time);
    services.AddSingleton<IHostApplicationLifetime>(new StoppingHostLifetime(Stopping.Token));
    services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
      .AddInMemoryCollection(new Dictionary<string, string?> {
        ["Whizbang:DetachedStages:ShutdownGracePeriod"] = (grace ?? GRACE).ToString("c", System.Globalization.CultureInfo.InvariantCulture),
      })
      .Build());
  }

  /// <summary>
  /// Stops the host and runs out the grace period, asserting that the stop alone left the stage's token alone and that
  /// the end of the grace period canceled it.
  /// </summary>
  public async Task StopAndRunOutTheGraceAsync(CancellationToken handed, TimeSpan? grace = null) {
    await Stopping.CancelAsync();
    await Assert.That(handed.IsCancellationRequested).IsFalse()
      .Because("the host's stop starts the grace period; it does not end a detached stage at once");
    Time.Advance(grace ?? GRACE);
    await Assert.That(handed.IsCancellationRequested).IsTrue()
      .Because("a detached stage still running when the grace period ends is canceled");
  }

  /// <summary>True when a stage cut short by the host's stop was logged with its stage and message.</summary>
  public bool LoggedStopped(string stage, Guid messageId) =>
    Logs.GetSnapshot().Any(r => r.Level == LogLevel.Information
      && r.Message.Contains(stage, StringComparison.Ordinal)
      && r.Message.Contains(messageId.ToString(), StringComparison.Ordinal)
      && r.Message.Contains("host is stopping", StringComparison.Ordinal));
}

/// <summary>Holds one detached stage until its token is canceled, signaling the token it was handed when it starts.</summary>
internal sealed class GraceProbe(LifecycleStage held) : IReceptorInvoker {
  public TaskCompletionSource<CancellationToken> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

  public async ValueTask InvokeAsync(IMessageEnvelope envelope, LifecycleStage stage, ILifecycleContext? context = null,
      CancellationToken cancellationToken = default) {
    if (stage != held) {
      return;
    }
    Started.TrySetResult(cancellationToken);
    await CancellationSignal.WhenCanceledAsync(cancellationToken).ConfigureAwait(false);
  }
}

/// <summary>A stage that runs until its token is canceled, and ends on that cancellation itself, not on any clock.</summary>
internal static class CancellationSignal {
  /// <summary>Completes as canceled at the moment <paramref name="cancellationToken"/> is canceled.</summary>
  public static async Task WhenCanceledAsync(CancellationToken cancellationToken) {
    var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    await using (cancellationToken.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), canceled)) {
      await canceled.Task.ConfigureAwait(false);
    }
    cancellationToken.ThrowIfCancellationRequested();
  }
}
