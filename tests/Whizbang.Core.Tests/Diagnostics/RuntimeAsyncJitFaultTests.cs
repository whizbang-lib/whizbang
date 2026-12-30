// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Runtime.CompilerServices;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Diagnostics;

namespace Whizbang.Core.Tests.Diagnostics;

/// <summary>
/// When a process is exposed to the .NET 11.0.0 and 11.0.1 JIT fault that loses a local across an await (#3391): an
/// affected runtime, a JIT, and the quick first compile on. The effective setting is worked out as the runtime does it
/// (dotnet/runtime v11.0.0: Configuration::GetKnobBooleanValue, CLRConfig EnvGetString and GetConfigDWORD).
/// </summary>
/// <code-under-test>src/Whizbang.Core/Diagnostics/RuntimeAsyncJitFault.cs</code-under-test>
[Category("Diagnostics")]
public class RuntimeAsyncJitFaultTests {
  private const string QUICK_JIT = "System.Runtime.TieredCompilation.QuickJit";
  private const string TIERED = "System.Runtime.TieredCompilation";

  private static JitRuntime _runtime(string version = "11.0.1", bool jit = true,
      Dictionary<string, object?>? config = null, Dictionary<string, string?>? environment = null) =>
    new(Version.Parse(version), jit,
      name => config?.GetValueOrDefault(name), name => environment?.GetValueOrDefault(name));

  [Test]
  [Arguments("11.0.0", true)]
  [Arguments("11.0.1", true)]
  [Arguments("11.0.2", false)]
  [Arguments("11.0.10", false)]
  [Arguments("11.1.0", false)]
  [Arguments("10.0.13", false)]
  [Arguments("12.0.0", false)]
  public async Task OnlyTheRuntimesWithoutTheFix_AreExposedAsync(string version, bool exposed) {
    await Assert.That(RuntimeAsyncJitFault.IsExposed(_runtime(version))).IsEqualTo(exposed);
  }

  [Test]
  public async Task EveryCombinationOfTheFourConditions_IsExposedOnlyWhenAllHoldAsync() {
    foreach (var affected in new[] { true, false }) {
      foreach (var jit in new[] { true, false }) {
        foreach (var tiered in new[] { true, false }) {
          foreach (var quick in new[] { true, false }) {
            var runtime = _runtime(affected ? "11.0.0" : "11.0.2", jit,
              new() { [TIERED] = tiered ? "true" : "false", [QUICK_JIT] = quick ? "true" : "false" });

            await Assert.That(RuntimeAsyncJitFault.IsExposed(runtime)).IsEqualTo(affected && jit && tiered && quick)
              .Because($"affected={affected}, jit={jit}, tiered={tiered}, quick={quick}");
          }
        }
      }
    }
  }

  /// <summary>The runtime compares a runtimeconfig.json value with "true" exactly; anything else is off.</summary>
  [Test]
  [Arguments("true", true)]
  [Arguments("false", false)]
  [Arguments("True", false)]
  [Arguments("1", false)]
  [Arguments("", false)]
  [Arguments(null, true)]
  public async Task ARuntimeConfigValue_IsOnOnlyWhenItIsExactlyTrue_AndOnWhenMissingAsync(string? value, bool on) {
    await Assert.That(RuntimeAsyncJitFault.IsExposed(_runtime(config: new() { [QUICK_JIT] = value }))).IsEqualTo(on);
    await Assert.That(RuntimeAsyncJitFault.IsExposed(_runtime(config: new() { [TIERED] = value }))).IsEqualTo(on);
  }

  /// <summary>
  /// The runtime reads an environment value as hexadecimal, as C's strtoul does: leading whitespace, a sign and 0x are
  /// allowed, reading stops at the first other character, and "false" is therefore 0xfa, which is on. A value it cannot
  /// read, or one over 32 bits, counts as not set.
  /// </summary>
  [Test]
  [Arguments("0", false)]
  [Arguments("00", false)]
  [Arguments("0x0", false)]
  [Arguments("0X0", false)]
  [Arguments(" \t0", false)]
  [Arguments("-0", false)]
  [Arguments("+0", false)]
  [Arguments("0 off", false)]
  [Arguments("0x", false)]
  [Arguments("0xoff", false)]
  [Arguments("1", true)]
  [Arguments("0x1", true)]
  [Arguments("-1", true)]
  [Arguments("A", true)]
  [Arguments("10", true)]
  [Arguments("00000000001", true)]
  [Arguments("FFFFFFFF", true)]
  [Arguments("false", true)]
  public async Task AnEnvironmentValue_IsReadAsHexadecimal_AndWinsOverTheRuntimeConfigAsync(string value, bool on) {
    var opposite = on ? "false" : "true";

    await Assert.That(RuntimeAsyncJitFault.IsExposed(_runtime(
      config: new() { [QUICK_JIT] = opposite }, environment: new() { ["DOTNET_TC_QuickJit"] = value }))).IsEqualTo(on);
    await Assert.That(RuntimeAsyncJitFault.IsExposed(_runtime(
      config: new() { [TIERED] = opposite }, environment: new() { ["DOTNET_TieredCompilation"] = value }))).IsEqualTo(on);
  }

  [Test]
  [Arguments("true")]
  [Arguments("off")]
  [Arguments("   ")]
  [Arguments("-")]
  [Arguments("100000000")]
  public async Task AnEnvironmentValueTheRuntimeCannotRead_LeavesTheRuntimeConfigInChargeAsync(string value) {
    Dictionary<string, string?> environment = new() { ["DOTNET_TC_QuickJit"] = value };

    await Assert.That(RuntimeAsyncJitFault.IsExposed(_runtime(
      config: new() { [QUICK_JIT] = "false" }, environment: environment))).IsFalse();
    await Assert.That(RuntimeAsyncJitFault.IsExposed(_runtime(environment: environment))).IsTrue();
  }

  [Test]
  [Arguments(null, "0", false)]
  [Arguments("", "0", false)]
  [Arguments("1", "0", true)]
  [Arguments("0", "1", false)]
  [Arguments("off", "0", true)]
  public async Task TheComPlusPrefix_IsReadOnlyWhenTheDotnetOneIsNotSetAsync(string? dotnet, string complus, bool on) {
    await Assert.That(RuntimeAsyncJitFault.IsExposed(_runtime(environment: new() {
      ["DOTNET_TC_QuickJit"] = dotnet,
      ["COMPlus_TC_QuickJit"] = complus,
    }))).IsEqualTo(on);
    await Assert.That(RuntimeAsyncJitFault.IsExposed(_runtime(environment: new() {
      ["DOTNET_TieredCompilation"] = dotnet,
      ["COMPlus_TieredCompilation"] = complus,
    }))).IsEqualTo(on);
  }

  [Test]
  public async Task Current_ReadsThisProcessAsync() {
    var current = JitRuntime.Current;

    await Assert.That(current.Version).IsEqualTo(Environment.Version);
    await Assert.That(current.CompilesAtRunTime).IsEqualTo(RuntimeFeature.IsDynamicCodeCompiled);
    await Assert.That(current.Configuration("APP_CONTEXT_BASE_DIRECTORY")).IsEqualTo(AppContext.GetData("APP_CONTEXT_BASE_DIRECTORY"));
    await Assert.That(current.EnvironmentVariable("PATH")).IsEqualTo(Environment.GetEnvironmentVariable("PATH"));
  }
}
