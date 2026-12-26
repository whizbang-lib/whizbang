// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;

namespace Whizbang.TestAnalyzers.Tests;

/// <summary>
/// WHIZ616 (#3309): a test that waits on a shared resource's first start ran under the five-minute default test timeout,
/// while the start may take fifteen, so a slow image pull was reported as "Test '...' timed out". Which test waits first
/// is not known when the code is written, so the build finds every test whose body can reach a start and requires a
/// timeout that outlasts it.
/// </summary>
public class ContainerStartTimeoutAnalyzerTests {
  /// <summary>The marker attributes as Whizbang.Testing declares them (its own tests hold the names), and a shared start.</summary>
  private const string PRELUDE = """
    using System;
    using System.Threading.Tasks;
    using TUnit.Core;
    using Whizbang.Testing.Containers;

    namespace Whizbang.Testing.Containers {
      [AttributeUsage(AttributeTargets.Method)]
      public sealed class WaitsOnContainerStartAttribute : Attribute;
      public sealed class ContainerStartTimeoutAttribute(int work) : TimeoutAttribute(900_000 + work);
      public sealed class Shared<T> {
        [WaitsOnContainerStart]
        public Task<string> GetAsync() => Task.FromResult("");
        public string Name => "";
      }
    }

    public static class Fixture {
      private static readonly Shared<int> _shared = new();
      public static async Task<string> EnsureStartedAsync() => await _shared.GetAsync();
      public static Task UnrelatedAsync() => Task.CompletedTask;
    }

    """;

  private static async Task<string[]> _reportedAsync(string source) {
    var diagnostics = await AnalyzerHarness.AnalyzeAsync(new ContainerStartTimeoutAnalyzer(), PRELUDE + source);
    await Assert.That(diagnostics.All(d => d.Id == "WHIZ616" && d.Severity == DiagnosticSeverity.Error)).IsTrue();
    return [.. diagnostics.Select(d => d.GetMessage(CultureInfo.InvariantCulture).Split('\'')[1]).Order(StringComparer.Ordinal)];
  }

  [Test]
  public async Task ATestThatWaitsOnAStart_WithNoTimeoutOfItsOwn_ReportsWhiz616Async() {
    var diagnostics = await AnalyzerHarness.AnalyzeAsync(new ContainerStartTimeoutAnalyzer(), PRELUDE + """
      public class Tests {
        [Test]
        public async Task WaitsAsync() => await Fixture.EnsureStartedAsync();
      }
      """);

    await Assert.That(diagnostics).Count().IsEqualTo(1);
    await Assert.That(diagnostics[0].Id).IsEqualTo("WHIZ616");
    await Assert.That(diagnostics[0].Severity).IsEqualTo(DiagnosticSeverity.Error);
    await Assert.That(diagnostics[0].GetMessage(CultureInfo.InvariantCulture))
      .Contains("WaitsAsync").And.Contains("GetAsync").And.Contains("ContainerStartTimeout");
    var line = diagnostics[0].Location.GetLineSpan().StartLinePosition.Line;
    await Assert.That((await diagnostics[0].Location.SourceTree!.GetTextAsync()).Lines[line].ToString()).Contains("Task WaitsAsync()")
      .Because("the diagnostic sits on the test, which is what changes");
  }

  [Test]
  public async Task ATestThatCanReachNoStart_IsNotReportedAsync() =>
    await Assert.That(await _reportedAsync("""
      public class Tests {
        [Test]
        public async Task PlainAsync() { await Fixture.UnrelatedAsync(); _ = new Shared<int>().Name; }
        public async Task NotATestAsync() => await Fixture.EnsureStartedAsync();
      }
      """)).IsEmpty();

  [Test]
  public async Task ATestUnderContainerStartTimeout_OnItsMethodClassBaseClassOrAssembly_IsNotReportedAsync() {
    await Assert.That(await _reportedAsync("""
      public class OnTheMethod {
        [Test]
        [ContainerStartTimeout(1000)]
        public async Task WaitsAsync() => await Fixture.EnsureStartedAsync();
      }
      [ContainerStartTimeout(1000)]
      public class OnTheClass {
        [Test]
        public async Task WaitsAsync() => await Fixture.EnsureStartedAsync();
      }
      public class OnTheBaseClass : OnTheClass {
        [Test]
        public async Task AlsoWaitsAsync() => await Fixture.EnsureStartedAsync();
      }
      """)).IsEmpty();

    var compilation = AnalyzerHarness.Compile([
      PRELUDE + "public class Tests { [Test] public async Task WaitsAsync() => await Fixture.EnsureStartedAsync(); }",
      "[assembly: Whizbang.Testing.Containers.ContainerStartTimeout(1000)]"]);
    await Assert.That(await AnalyzerHarness.AnalyzeAsync(
      new ContainerStartTimeoutAnalyzer(), compilation, ImmutableDictionary<string, string>.Empty)).IsEmpty();
  }

  [Test]
  public async Task APlainTimeout_IsReported_AlsoWhenItIsCloserThanAContainerStartTimeoutAsync() =>
    await Assert.That(await _reportedAsync("""
      [ContainerStartTimeout(1000)]
      public class Tests {
        [Test]
        [Timeout(60_000)]
        public async Task CloserAsync() => await Fixture.EnsureStartedAsync();
        [Test]
        public async Task CoveredAsync() => await Fixture.EnsureStartedAsync();
      }
      """)).IsEquivalentTo(["CloserAsync"]);

  [Test]
  public async Task AStartReachedThroughThisProjectsCode_IsFoundHoweverItIsReachedAsync() =>
    await Assert.That(await _reportedAsync("""
      public interface IStore { Task OpenAsync(); }
      public sealed class ContainerStore : IStore { public Task OpenAsync() => Fixture.EnsureStartedAsync(); }
      public abstract class Base { public abstract Task RunAsync(); public virtual Task WalkAsync() => Task.CompletedTask; }
      public sealed class Derived : Base { public override Task RunAsync() => Fixture.EnsureStartedAsync(); }
      public sealed class StartsInItsConstructor { public StartsInItsConstructor() => Fixture.EnsureStartedAsync().Wait(); }
      public static class Holder {
        public static readonly Lazy<Task<string>> Field = new(() => Fixture.EnsureStartedAsync());
        public static Lazy<Task<string>> Auto { get; } = new(() => Fixture.EnsureStartedAsync());
        public static Task<string> Getter => Fixture.EnsureStartedAsync();
        public static Task<string> OnlySet { set => _ = Fixture.EnsureStartedAsync(); }
      }
      public class Tests {
        private static async Task _helperAsync() => await Fixture.EnsureStartedAsync();
        private static Task _runAsync(Func<Task> body) => body();
        [Test] public async Task ThroughAHelperAsync() => await _helperAsync();
        [Test] public async Task ThroughAnInterfaceAsync(IStore store) => await store.OpenAsync();
        [Test] public async Task ThroughAnOverrideAsync(Base run) => await run.RunAsync();
        [Test] public async Task ThroughAnotherVirtualAsync(Base run) => await run.WalkAsync();
        [Test] public void ThroughAConstructor() => _ = new StartsInItsConstructor();
        [Test] public async Task ThroughAFieldAsync() => await Holder.Field.Value;
        [Test] public async Task ThroughAnAutoPropertyAsync() => await Holder.Auto.Value;
        [Test] public async Task ThroughAGetterAsync() => await Holder.Getter;
        [Test] public void ThroughASetter() => Holder.OnlySet = Task.FromResult("");
        [Test] public async Task ThroughAMethodGroupAsync() => await _runAsync(_helperAsync);
        [Test] public async Task ThroughALambdaAsync() => await _runAsync(async () => await _helperAsync());
        [Test] public async Task ThroughALocalFunctionAsync() {
          await LocalAsync();
          static async Task LocalAsync() => await _helperAsync();
        }
      }
      """)).IsEquivalentTo([
        "ThroughAConstructor", "ThroughAFieldAsync", "ThroughAGetterAsync", "ThroughAHelperAsync", "ThroughALambdaAsync",
        "ThroughALocalFunctionAsync", "ThroughAMethodGroupAsync", "ThroughASetter", "ThroughAnAutoPropertyAsync",
        "ThroughAnInterfaceAsync", "ThroughAnOverrideAsync"]);

  [Test]
  public async Task HooksAndConstructors_AreNotReported_AndDoNotMakeTheirTestsWaitAsync() =>
    await Assert.That(await _reportedAsync("""
      public class Tests {
        public Tests() => Fixture.EnsureStartedAsync().Wait();
        [Before(HookType.Test)]
        public async Task SetUpAsync() => await Fixture.EnsureStartedAsync();
        [Test]
        public async Task PlainAsync() => await Fixture.UnrelatedAsync();
        [Test]
        public async Task RunsTheHookAgainAsync() => await SetUpAsync();
      }
      """)).IsEmpty();

  /// <summary>
  /// A contract test class in another assembly runs its tests over a store the derived class creates: their bodies call the
  /// override, which this project's code never does.
  /// </summary>
  [Test]
  public async Task AClassThatInheritsTestsFromAnotherAssembly_IsReportedWhenItsOverrideWaitsAsync() {
    var contract = AnalyzerHarness.Compile([PRELUDE + """
      public abstract class ContractTests {
        protected abstract Task CreateAsync();
        protected virtual Task NameAsync() => Task.CompletedTask;
        [Test] public async Task StoresAsync() => await CreateAsync();
      }
      """], "Contract", []);
    var compilation = AnalyzerHarness.Compile(["""
      using System.Threading.Tasks;
      using TUnit.Core;
      using Whizbang.Testing.Containers;
      [InheritsTests]
      public class Waits : ContractTests { protected override Task CreateAsync() => new Shared<int>().GetAsync(); }
      [InheritsTests]
      public class WaitsThroughItsBase : Middle;
      public abstract class Middle : ContractTests { protected override Task CreateAsync() => new Shared<int>().GetAsync(); }
      [InheritsTests]
      [ContainerStartTimeout(1000)]
      public class Covered : Middle;
      [InheritsTests]
      public class CallsNoStart : ContractTests {
        private static Task Started { get; } = new Shared<int>().GetAsync();
        private static Task _unusedAsync() => new Shared<int>().GetAsync();
        protected override Task CreateAsync() => Task.CompletedTask;
      }
      [InheritsTests]
      public class OverridesOnlyThisProjects : Own { protected override Task OpenAsync() => new Shared<int>().GetAsync(); }
      public abstract class Own { protected abstract Task OpenAsync(); }
      public class RunsNoTests : ContractTests { protected override Task CreateAsync() => new Shared<int>().GetAsync(); }
      """], "Subject", [contract.ToMetadataReference()]);

    var reported = await AnalyzerHarness.AnalyzeAsync(new ContainerStartTimeoutAnalyzer(), compilation, ImmutableDictionary<string, string>.Empty);

    await Assert.That(reported.Select(d => d.GetMessage(CultureInfo.InvariantCulture).Split('\'')[1])).IsEquivalentTo(["Waits", "WaitsThroughItsBase"]);
  }

  [Test]
  public async Task MethodsThatCallEachOther_AreFollowedOnceAsync() =>
    await Assert.That(await _reportedAsync("""
      public class Tests {
        private static async Task _oneAsync(int left) { if (left > 0) { await _twoAsync(left - 1); } }
        private static async Task _twoAsync(int left) { await _oneAsync(left); await Fixture.EnsureStartedAsync(); }
        [Test] public async Task WaitsAsync() => await _oneAsync(3);
      }
      """)).IsEquivalentTo(["WaitsAsync"]);

  [Test]
  public async Task AProjectWithoutTheMarkerOrWithoutTUnit_IsNotAnalyzedAsync() {
    await Assert.That(await AnalyzerHarness.AnalyzeAsync(new ContainerStartTimeoutAnalyzer(), """
      using System.Threading.Tasks;
      using TUnit.Core;
      public class Tests { [Test] public async Task PlainAsync() => await Task.CompletedTask; }
      """)).IsEmpty();
    await Assert.That(await AnalyzerHarness.AnalyzeAsync(new ContainerStartTimeoutAnalyzer(), """
      using System;
      using System.Threading.Tasks;
      namespace Whizbang.Testing.Containers {
        [AttributeUsage(AttributeTargets.Method)]
        public sealed class WaitsOnContainerStartAttribute : Attribute;
        public static class Start { [WaitsOnContainerStart] public static Task GetAsync() => Task.CompletedTask; }
      }
      """, referenceTUnit: false)).IsEmpty();
  }
}
