// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Whizbang.RepoAnalyzers.Tests;

/// <summary>
/// WHIZ613: the answer of <c>PeriodicTimer.WaitForNextTickAsync</c> is ignored. A disposed timer answers every wait with
/// false at once, so a loop that ignores the answer runs its body again and again without a tick and never ends: the
/// host's stop waits on it forever (#2883, found in #2855). The answer is what ends the loop, so it is never dropped.
/// </summary>
public class IgnoredTimerTickAnalyzerTests {
  private const string RULE_ID = "WHIZ613";

  private const string USINGS = """
    using System;
    using System.Threading;
    using System.Threading.Tasks;

    public sealed class OwnTimer {
      public Task<bool> WaitForNextTickAsync(CancellationToken token) => Task.FromResult(true);
    }

    """;

  [Test]
  public async Task Descriptor_IsTheRepositoryRuleReportedAsAnErrorAsync() {
    var descriptor = new IgnoredTimerTickAnalyzer().SupportedDiagnostics.Single();

    await Assert.That(descriptor.Id).IsEqualTo(RULE_ID);
    await Assert.That(descriptor.DefaultSeverity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(descriptor.IsEnabledByDefault).IsTrue();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ALoopThatDiscardsTheTick_ReportsTheWaitAsync() {
    var diagnostics = await _analyzeAsync("""
      static class C {
        static async Task M(PeriodicTimer timer, CancellationToken token) {
          while (true) {
            _ = await timer.WaitForNextTickAsync(token).ConfigureAwait(false);
          }
        }
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(1);
    await Assert.That(diagnostics[0].Id).IsEqualTo(RULE_ID);
    await Assert.That(diagnostics[0].GetMessage(CultureInfo.InvariantCulture)).Contains("false");
    await Assert.That(diagnostics[0].Location.GetLineSpan().StartLinePosition.Line).IsEqualTo(10)
      .Because("the diagnostic is placed on the wait whose answer is dropped");
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ATickAwaitedAsAStatement_ReportsAsync() {
    var diagnostics = await _analyzeAsync("""
      static class C {
        static async Task M(PeriodicTimer timer) {
          for (;;) {
            await timer.WaitForNextTickAsync();
          }
        }
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(1);
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ATickDroppedThroughATaskAdapter_ReportsAsync() {
    var diagnostics = await _analyzeAsync("""
      static class C {
        static async Task M(PeriodicTimer timer) {
          do {
            await timer.WaitForNextTickAsync().AsTask();
          } while (true);
        }
        static void Blocking(PeriodicTimer timer) {
          while (true) {
            _ = timer.WaitForNextTickAsync().AsTask().GetAwaiter().GetResult();
          }
        }
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(2);
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task ATickThatEndsTheLoop_IsNotReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      static class C {
        static async Task WhileTicking(PeriodicTimer timer, CancellationToken token) {
          while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false)) { }
        }
        static async Task DoWhileTicking(PeriodicTimer timer) {
          do { } while (await timer.WaitForNextTickAsync());
        }
        static async Task BreakOnFalse(PeriodicTimer timer) {
          while (true) {
            if (!await timer.WaitForNextTickAsync()) {
              break;
            }
          }
        }
        static async Task<bool> Returned(PeriodicTimer timer) => await timer.WaitForNextTickAsync();
        static async Task Kept(PeriodicTimer timer) {
          var ticked = await timer.WaitForNextTickAsync();
          GC.KeepAlive(ticked);
        }
        static ValueTask<bool> Handed(PeriodicTimer timer) => timer.WaitForNextTickAsync();
        static async Task Reassigned(PeriodicTimer timer) {
          bool ticked;
          ticked = await timer.WaitForNextTickAsync();
          GC.KeepAlive(ticked);
        }
        static void Continued(PeriodicTimer timer) {
          _ = timer.WaitForNextTickAsync().AsTask().ContinueWith(static t => GC.KeepAlive(t.Result));
        }
      }
      """);

    await Assert.That(diagnostics).IsEmpty();
  }

  [Test]
  [RequiresAssemblyFiles()]
  public async Task AnotherTypesWaitForNextTickAsync_IsNotReportedAsync() {
    var diagnostics = await _analyzeAsync("""
      static class C {
        static async Task M(OwnTimer timer) {
          while (true) {
            await timer.WaitForNextTickAsync(CancellationToken.None);
          }
        }
      }
      """);

    await Assert.That(diagnostics).IsEmpty()
      .Because("only a PeriodicTimer answers false once it is disposed");
  }

  private static async Task<IReadOnlyList<Diagnostic>> _analyzeAsync(string body) {
    var source = USINGS + body;
    var compilationErrors = RepoAnalyzerTestHelper.CreateCompilation(source)
      .GetDiagnostics()
      .Where(d => d.Severity == DiagnosticSeverity.Error)
      .Select(d => d.ToString())
      .ToList();
    await Assert.That(compilationErrors).IsEmpty();

    return await RepoAnalyzerTestHelper.GetDiagnosticsAsync<IgnoredTimerTickAnalyzer>(source);
  }
}
