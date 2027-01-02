// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.RegularExpressions;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.SourceGuards;

/// <summary>
/// #3539 gravity: the name of every topic, subscription, queue and exchange comes from one function in the shared
/// contracts (<c>Whizbang.Contracts.TransportNames</c>). A name built by hand anywhere else under <c>src</c> is how the
/// RabbitMQ provisioner came to declare a queue the transport did not consume, so a hand-built name fails this guard by
/// shape.
/// </summary>
/// <remarks>
/// A line that has the shape and is not a transport name (a consumer tag, a routing key, a metric label) is allowed
/// when the line above it says why, with a comment containing <c>not a transport name:</c>.
/// </remarks>
/// <docs>fundamentals/contracts/transport-names#one-function-per-name</docs>
[Category("Core")]
public partial class TransportNameSourceGuardTests {
  private const string MARKER = "not a transport name:";

  /// <summary>The one home of the naming rules.</summary>
  private const string SHARED = "src/Whizbang.Contracts/";

  /// <summary>Where a subscription, queue or exchange name could be put together: the transports and their hosting.</summary>
  private static readonly string[] _transportAssemblies = [
    "src/Whizbang.Transports.RabbitMQ/",
    "src/Whizbang.Transports.AzureServiceBus/",
    "src/Whizbang.Hosting.RabbitMQ/",
    "src/Whizbang.Hosting.Azure.ServiceBus/",
  ];

  /// <summary>Where a topic name could be put together: the routing strategies and the fleet control topic.</summary>
  private static readonly string[] _topicSources = [
    "src/Whizbang.Core/Routing/",
    "src/Whizbang.Core/OperatingMode/Fleet/OperatingModeControlTopic.cs",
    "src/Whizbang.Testing/MultiService/",
  ];

  // A fixed topic or a dead-letter suffix written as a literal: wrong anywhere under src.
  [GeneratedRegex("""
    "inbox\.|"whizbang\.operating-mode"|\.dlq"|\.dlx[."]
    """, RegexOptions.IgnorePatternWhitespace)]
  private static partial Regex FixedNameLiteral();

  // "{subscriber}-{topic}" put together by hand, or an entity name lower-cased by hand.
  [GeneratedRegex(@"\}-\{|\.ToLowerInvariant\(\)|\.ToLower\(\)")]
  private static partial Regex BuiltName();

  // The shared inbox topic written as a literal, or a topic lower-cased by hand.
  [GeneratedRegex("""
    "inbox"|\.ToLowerInvariant\(\)|\.ToLower\(\)
    """, RegexOptions.IgnorePatternWhitespace)]
  private static partial Regex BuiltTopic();

  [Test]
  public async Task NoSource_BuildsATransportNameByHandAsync() {
    var files = SourceTree.Repository.Read("src", "*.cs", path => !path.StartsWith(SHARED, StringComparison.Ordinal));
    await Assert.That(files.Count(f => _transportAssemblies.Any(a => f.Path.StartsWith(a, StringComparison.Ordinal)))).IsGreaterThan(20)
      .Because("precondition: the scan read the transport assemblies, or it would pass by reading nothing");
    await Assert.That(files.Count(f => _topicSources.Any(a => f.Path.StartsWith(a, StringComparison.Ordinal)))).IsGreaterThan(20)
      .Because("precondition: the scan read the routing strategies");

    var offenders = new SortedSet<string>(StringComparer.Ordinal);
    foreach (var file in files) {
      var lines = file.Lines();
      for (var i = 0; i < lines.Count; i++) {
        if (IsOffender(file.Path, lines[i], i > 0 ? lines[i - 1] : "")) {
          offenders.Add($"{file.Path}:{i + 1}");
        }
      }
    }

    await Assert.That(offenders).IsEmpty()
      .Because("a transport name comes from Whizbang.Contracts.TransportNames, never from its own copy of the rule "
        + "(a line that is not a transport name says so on the line above: '// " + MARKER + " <why>'): "
        + string.Join(", ", offenders));
  }

  [Test]
  public async Task TheGuard_FindsAHandBuiltName_AndLeavesAloneWhatIsNotOneAsync() {
    const string transport = "src/Whizbang.Transports.RabbitMQ/RabbitMQTransport.cs";
    const string routing = "src/Whizbang.Core/Routing/NamespaceInboxStrategy.cs";
    const string elsewhere = "src/Whizbang.Core/Workers/ClaimWorker.cs";

    // The two copies #3539 found, and the literals around them.
    await Assert.That(IsOffender(transport, "    return _options.DefaultQueueName ?? $\"{subscriberName}-{exchangeName}\";", "")).IsTrue();
    await Assert.That(IsOffender(transport, "      var queueName = $\"{manifest.ServiceName}-{exchangeName}\";", "")).IsTrue();
    await Assert.That(IsOffender(transport, "      var exchangeName = address.ToLowerInvariant();", "")).IsTrue();
    await Assert.That(IsOffender(elsewhere, "  => $\"{queueName}.dlq\";", "")).IsTrue();
    await Assert.That(IsOffender(elsewhere, "  => $\"{exchangeName}.dlx.direct\";", "")).IsTrue();
    await Assert.That(IsOffender(elsewhere, "  const string TOPIC = \"inbox.whizbang\";", "")).IsTrue();
    await Assert.That(IsOffender(elsewhere, "  public const string NAME = \"whizbang.operating-mode\";", "")).IsTrue();
    await Assert.That(IsOffender(routing, "  public NamespaceInboxStrategy(string sharedInboxTopic = \"inbox\")", "")).IsTrue();
    await Assert.That(IsOffender(routing, "    return PREFIX + contractNamespace.ToLowerInvariant();", "")).IsTrue();

    // Not a name: the shared function, a comment, a marked line, and the same shapes where no name is built.
    await Assert.That(IsOffender(transport, "    return TransportNames.RabbitMqQueue(_options.DefaultQueueName, subscriberName, exchangeName);", "")).IsFalse();
    await Assert.That(IsOffender(transport, "    // the queue is $\"{subscriber}-{exchange}\"", "")).IsFalse();
    await Assert.That(IsOffender(transport, "  /// <c>inbox.whizbang</c> and \"inbox.whizbang\"", "")).IsFalse();
    await Assert.That(IsOffender(transport, "      consumerTag: $\"{queueName}-{id}\",", "      // " + MARKER + " a consumer tag")).IsFalse();
    await Assert.That(IsOffender(elsewhere, "    var key = $\"{a}-{b}\".ToLowerInvariant();", "")).IsFalse();
    await Assert.That(IsOffender(elsewhere, "    WorkCategory.Inbox => \"inbox\",", "")).IsFalse();
    await Assert.That(IsOffender(SHARED + "TransportNames.cs", "    return queueName + \".dlq\";", "")).IsFalse();
  }

  /// <summary>Whether a line of a source file builds a transport name by hand.</summary>
  internal static bool IsOffender(string path, string line, string lineAbove) {
    var trimmed = line.TrimStart();
    if (path.StartsWith(SHARED, StringComparison.Ordinal)
        || trimmed.StartsWith("//", StringComparison.Ordinal) || trimmed.StartsWith('*')
        || lineAbove.Contains(MARKER, StringComparison.Ordinal)) {
      return false;
    }
    return FixedNameLiteral().IsMatch(line)
      || (_transportAssemblies.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && BuiltName().IsMatch(line))
      || (_topicSources.Any(a => path.StartsWith(a, StringComparison.Ordinal)) && BuiltTopic().IsMatch(line));
  }
}
