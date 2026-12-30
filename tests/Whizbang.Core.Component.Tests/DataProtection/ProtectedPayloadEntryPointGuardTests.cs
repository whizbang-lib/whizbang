// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;

namespace Whizbang.Core.Tests.DataProtection;

/// <summary>
/// The gravity guard of subject-scoped data protection (#2850): every library file that resolves a message payload's
/// serialization metadata by its runtime type (the way any payload, a protected one included, is written or read) is
/// either an entry point that enters the payload's keys (<c>EnterForWrite</c>, <c>EnterForRead</c> or a lease from
/// <c>ProtectedPayloadLeases</c>), or is listed here with why it cannot carry a protected payload or fails loudly when it
/// does. A new serialize or deserialize site fails this test until it is wired or classified.
/// </summary>
/// <code-under-test>src/Whizbang.Core/DataProtection/ProtectedPayloadLeases.cs</code-under-test>
public partial class ProtectedPayloadEntryPointGuardTests {
  // The entry points: each resolves the keys of the payload it serializes or deserializes.
  private static readonly string[] _wired = [
    "src/Whizbang.Core/Dispatcher.cs",
    "src/Whizbang.Core/Messaging/EnvelopeSerializer.cs",
    "src/Whizbang.Core/Messaging/JsonLifecycleMessageDeserializer.cs",
    "src/Whizbang.Data.EFCore.Postgres/EFCoreEventStore.cs",
    "src/Whizbang.Data.Dapper.Postgres/DapperPostgresEventStore.cs",
    "src/Whizbang.Data.Dapper.Postgres/EventEnvelopeJsonbAdapter.cs",
    "src/Whizbang.Data.Dapper.Custom/DapperEventStoreBase.cs",
  ];

  // Files that resolve type metadata by runtime type but never hand a protected payload to a protected member's converter
  // without a lease. Each reason says why; "fails loudly" means a protected payload there throws ProtectedDataException
  // (never plaintext) and is a deferred capability.
  private static readonly Dictionary<string, string> _exempt = new(StringComparer.Ordinal) {
    ["src/Whizbang.Core/Serialization/JsonContextRegistry.cs"] = "defines the lookup; serializes nothing itself",
    ["src/Whizbang.Core/Messaging/StoredTypeResolver.cs"] = "the shared lookup by stored name; serializes nothing itself",
    ["src/Whizbang.Generators/MessageJsonContextGenerator.cs"] = "the generator; emits the converters the entry points drive",
    ["src/Whizbang.Core/Offloads/BodyClaimRehydrator.cs"] = "reads an envelope whose payload stays JSON; no member converter runs",
    ["src/Whizbang.Core/Lifecycle/SupersedingEvents.cs"] = "reads the key of a received superseding payload; a protected superseding event fails loudly (deferred)",
    ["src/Whizbang.Core/Minting/CompositeBatches.cs"] = "composite fan-out of a protected event fails loudly (deferred)",
    ["src/Whizbang.Data.Postgres/PostgresFanoutChildRefiler.cs"] = "refiling a protected fan-out child fails loudly (deferred)",
  };

  [GeneratedRegex(@"GetTypeInfoByName\(|TypeInfoOf\(|GetTypeInfo\((concreteType|payloadType|eventType|messageType|registration\.EventType|type)\)",
    RegexOptions.None, matchTimeoutMilliseconds: 5000)]
  private static partial Regex _runtimeTypedPayload();

  private static string _root() {
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Whizbang.slnx"))) {
      directory = directory.Parent;
    }
    return directory?.FullName ?? throw new InvalidOperationException("The repository root was not found.");
  }

  [Test]
  public async Task EveryRuntimeTypedPayloadSite_IsAWiredEntryPoint_OrClassifiedAsync() {
    var root = _root();
    var sites = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
      .Where(path => !path.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !path.Contains($"{Path.DirectorySeparatorChar}Templates{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !path.Contains($"{Path.DirectorySeparatorChar}.whizbang{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && !path.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)
        && _runtimeTypedPayload().IsMatch(File.ReadAllText(path)))
      .Select(path => Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/'))
      .ToList();

    var unclassified = sites.Where(site => !_wired.Contains(site) && !_exempt.ContainsKey(site)).ToList();
    var unwired = _wired.Where(site => !File.ReadAllText(Path.Combine(root, site)).Contains("ProtectedPayloadLease", StringComparison.Ordinal)
      && !File.ReadAllText(Path.Combine(root, site)).Contains("EnterFor", StringComparison.Ordinal)).ToList();

    await Assert.That(unclassified).IsEmpty()
      .Because("a new site that writes or reads a payload by its runtime type must enter the payload's keys, or say why not");
    await Assert.That(unwired).IsEmpty().Because("an entry point resolves the keys of the payload it serializes or deserializes");
    await Assert.That(_wired.Concat(_exempt.Keys).Except(sites)).IsEmpty()
      .Because("a listed file the scan no longer finds is one it no longer guards: the lookup it uses was renamed or moved");
  }
}
