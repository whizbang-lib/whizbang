// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.IO;
using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.OperatingMode;

/// <summary>
/// #2712 gravity: every transport is registered through <c>TransportRegistration.AddWhizbangTransport</c>, which puts
/// the operating-mode guard around it, so every resolution of <c>ITransport</c> (the outbox and every path that
/// publishes directly) gets the guarded one. A registration of <c>ITransport</c> any other way under <c>src</c> fails
/// this test unless it is allowlisted here with its reason.
/// </summary>
/// <docs>operations/operating-mode/framework-behavior#transport-guard</docs>
[Category("OperatingMode")]
public partial class TransportRegistrationSourceGuardTests {
  private static readonly string _repoRoot = _findRepoRoot();

  /// <summary>Files that may register an ITransport without the guard, each with its reason.</summary>
  private static readonly Dictionary<string, string> _allowlist = new(StringComparer.Ordinal) {
    ["src/Whizbang.Core/OperatingMode/OperatingModeTransportGuard.cs"] = "the one registration that adds the guard",
    ["src/Whizbang.Testing/MultiService/MultiServiceHarness.cs"] = "a test double that wires services to an in-memory wire "
      + "and never reaches a broker",
  };

  [GeneratedRegex(@"(?:Add|TryAdd)(?:Singleton|Scoped|Transient)\s*<\s*(?:[\w.]+\.)?ITransport\s*[,>]|ServiceDescriptor\.\w+\s*<\s*(?:[\w.]+\.)?ITransport\s*[,>]|typeof\s*\(\s*(?:[\w.]+\.)?ITransport\s*\)")]
  private static partial Regex _transportRegistration();

  [GeneratedRegex(@"//[^\n]*|/\*.*?\*/", RegexOptions.Singleline)]
  private static partial Regex _comments();

  [Test]
  public async Task EveryTransportResolution_IsTheGuardedOne_SourceGuardAsync() {
    var offenders = new List<string>();
    foreach (var path in Directory.EnumerateFiles(Path.Combine(_repoRoot, "src"), "*.cs", SearchOption.AllDirectories)) {
      var relative = Path.GetRelativePath(_repoRoot, path).Replace('\\', '/');
      if (relative.Contains("/obj/", StringComparison.Ordinal) || relative.Contains("/bin/", StringComparison.Ordinal)
          || _allowlist.ContainsKey(relative)) {
        continue;
      }
      var code = _comments().Replace(await File.ReadAllTextAsync(path), string.Empty);
      if (_transportRegistration().IsMatch(code)) {
        offenders.Add(relative);
      }
    }

    await Assert.That(offenders).IsEmpty()
      .Because("register a transport with services.AddWhizbangTransport(factory), which guards it by the operating state");
  }

  [Test]
  public async Task TheGuard_FindsARegistrationAndIgnoresAComment_AndEveryAllowlistEntryExistsAsync() {
    await Assert.That(_transportRegistration().IsMatch("services.AddSingleton<ITransport>(sp => x);")).IsTrue();
    await Assert.That(_transportRegistration().IsMatch("services.TryAddSingleton<Whizbang.Core.Transports.ITransport, T>();")).IsTrue();
    await Assert.That(_transportRegistration().IsMatch("ServiceDescriptor.Singleton<ITransport>(x)")).IsTrue();
    await Assert.That(_transportRegistration().IsMatch("sd.ServiceType == typeof(ITransport)")).IsTrue();
    await Assert.That(_transportRegistration().IsMatch("sp.GetRequiredService<ITransport>()")).IsFalse();
    await Assert.That(_transportRegistration().IsMatch(_comments().Replace("// services.AddSingleton<ITransport>(x)", string.Empty))).IsFalse();
    foreach (var file in _allowlist.Keys) {
      await Assert.That(File.Exists(Path.Combine(_repoRoot, file))).IsTrue().Because(file + " is allowlisted but does not exist");
    }
  }

  private static string _findRepoRoot() {
    var dir = AppContext.BaseDirectory;
    while (dir is not null) {
      if (Directory.Exists(Path.Combine(dir, "src", "Whizbang.Core"))) {
        return dir;
      }
      dir = Path.GetDirectoryName(dir);
    }
    throw new InvalidOperationException("Could not locate whizbang repo root from AppContext.BaseDirectory");
  }
}
