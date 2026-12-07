// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace Whizbang.Core.OperatingMode;

/// <summary>What the environment fence does when it finds the database restored or moved, or the broker owned by another environment.</summary>
/// <docs>operations/operating-mode/environment-fence#on-restore-detected</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceTests.cs:Fence_OnRestoreDetected_RefuseStart_FailsResolution_AndKeepsMessagingHeldAsync</tests>
public enum RestoreResponse {
  /// <summary>The instance starts, forced to at least <see cref="OperatingModes.ISOLATED"/>, and says why. The default.</summary>
  Isolate = 0,

  /// <summary>The instance refuses to start.</summary>
  RefuseStart = 1,
}

/// <summary>A broker namespace that belongs to one environment.</summary>
/// <param name="Namespace">The namespace's fully qualified host name (compared without regard to case).</param>
/// <param name="Owner">The <c>Whizbang:EnvironmentId</c> that legitimately owns it.</param>
/// <docs>operations/operating-mode/environment-fence#protected-namespaces</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeOptionsTests.cs:ProtectedNamespace_OwnerConnectsInAnyMode_OtherEnvironmentsAndRestoredCopiesNeverConnectAsync</tests>
public sealed record ProtectedNamespace(string Namespace, string Owner);

/// <summary>A custom mode: the built-in mode it starts from and the capability outcomes it overrides.</summary>
/// <docs>operations/operating-mode/modes-and-capabilities#custom-modes</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeMatrixTests.cs:CustomMode_StartsFromItsBaseMode_AndAppliesItsOverridesAsync</tests>
public sealed class OperatingModeDefinition {
  /// <summary>The built-in mode it starts from; null for a built-in mode's own overrides. A custom mode without one starts from Isolated.</summary>
  public string? BasedOn { get; set; }

  /// <summary>The outcome per capability, overriding the base; capability names compare without regard to case.</summary>
  public IDictionary<string, CapabilityOutcome> Capabilities { get; } = new Dictionary<string, CapabilityOutcome>(StringComparer.OrdinalIgnoreCase);

  /// <summary>
  /// The targets an <see cref="CapabilityOutcome.Allowlist"/> capability may reach in this mode, per capability: an
  /// exact target, or a domain that the target is in (<c>example.com</c> accepts <c>a@example.com</c> and
  /// <c>mail.example.com</c>).
  /// </summary>
  public IDictionary<string, IList<string>> Allowlists { get; } = new Dictionary<string, IList<string>>(StringComparer.OrdinalIgnoreCase);
}

/// <summary>The environment fence's settings (<c>Whizbang:EnvironmentFence</c>).</summary>
/// <docs>operations/operating-mode/environment-fence</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeOptionsTests.cs</tests>
public sealed class EnvironmentFenceOptions {
  /// <summary>The configuration section.</summary>
  public const string SECTION = "Whizbang:EnvironmentFence";

  /// <summary>What the fence does on a restored copy or a foreign broker.</summary>
  public RestoreResponse OnRestoreDetected { get; set; } = RestoreResponse.Isolate;

  /// <summary>Broker namespaces, each with the environment that owns it.</summary>
  public IList<ProtectedNamespace> ProtectedNamespaces { get; } = [];

  /// <summary>
  /// Rebind the environment at the next start that finds a mismatch (audited, a new binding id). Remove it once used:
  /// every start that finds it still set logs a warning.
  /// </summary>
  public bool RebindEnvironment { get; set; }

  /// <summary>
  /// Environment ids whose restored copies rebind automatically when this instance's environment id is listed too
  /// (for example <c>sand,dev,qa</c>): lower environments restored into one another. Never list production.
  /// </summary>
  /// <docs>operations/operating-mode/environment-fence#auto-rebind</docs>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/EnvironmentFenceAutoRebindTests.cs</tests>
  public IList<string> AutoRebindFrom { get; } = [];

  /// <summary>
  /// Whether <paramref name="brokerNamespace"/> is protected against an instance of <paramref name="environmentId"/>:
  /// it is listed and its owner is another environment (or no environment id is set).
  /// </summary>
  /// <param name="brokerNamespace">A namespace host name; null is never protected.</param>
  /// <param name="environmentId">This instance's environment id.</param>
  /// <returns>Whether this instance must not connect to it.</returns>
  /// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeOptionsTests.cs:ProtectedNamespace_AddedInCodeWithoutANamespaceOrOwner_NeverMatches_OrProtectsAgainstEveryInstanceAsync</tests>
  public bool IsProtectedAgainst(string? brokerNamespace, string? environmentId) =>
    _entry(brokerNamespace) is { } entry
    // An entry without an owner is owned by no environment, the same as an empty owner from configuration: it protects
    // against every instance, including one with no environment id.
    && !string.Equals(entry.Owner?.Trim() ?? string.Empty, environmentId?.Trim(), StringComparison.Ordinal);

  /// <summary>Whether <paramref name="brokerNamespace"/> is listed at all, whoever owns it.</summary>
  /// <param name="brokerNamespace">A namespace host name; null is never listed.</param>
  /// <returns>Whether it is listed.</returns>
  public bool IsListed(string? brokerNamespace) => _entry(brokerNamespace) is not null;

  private ProtectedNamespace? _entry(string? brokerNamespace) =>
    brokerNamespace is null
      ? null
      : ProtectedNamespaces.FirstOrDefault(p => string.Equals(p.Namespace?.Trim(), brokerNamespace.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// The operating state's settings (#2712): the configured mode (<c>Whizbang:OperatingMode</c>; missing means Normal),
/// the environment id (<c>Whizbang:EnvironmentId</c>), the modes' capability overrides and custom modes
/// (<c>Whizbang:OperatingModes</c>), and the fence's settings (<c>Whizbang:EnvironmentFence</c>).
/// </summary>
/// <docs>operations/operating-mode/changing-the-mode#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeOptionsTests.cs</tests>
public sealed class OperatingModeOptions {
  /// <summary>The configuration key of the mode.</summary>
  public const string MODE_KEY = "Whizbang:OperatingMode";

  /// <summary>The configuration section of the modes.</summary>
  public const string MODES_SECTION = "Whizbang:OperatingModes";

  /// <summary>The configuration key of the environment's id.</summary>
  public const string ENVIRONMENT_ID_KEY = "Whizbang:EnvironmentId";

  /// <summary>The configured mode; <see cref="OperatingModes.NORMAL"/> when nothing is configured.</summary>
  public string Mode { get; set; } = OperatingModes.NORMAL;

  /// <summary>The environment's own id, part of the binding identity and the owner of its protected namespaces.</summary>
  public string? EnvironmentId { get; set; }

  /// <summary>Configured modes: a built-in mode's overrides, or a custom mode. Keyed by mode name, without regard to case.</summary>
  public IDictionary<string, OperatingModeDefinition> Modes { get; } =
    new Dictionary<string, OperatingModeDefinition>(StringComparer.OrdinalIgnoreCase);

  /// <summary>The environment fence's settings.</summary>
  public EnvironmentFenceOptions Fence { get; } = new();
}

/// <summary>Binds <see cref="OperatingModeOptions"/> from configuration without reflection.</summary>
/// <param name="configuration">The host's configuration; null binds nothing.</param>
/// <docs>operations/operating-mode/changing-the-mode#configuration</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeOptionsTests.cs</tests>
public sealed class ConfigureOperatingModeOptions(IConfiguration? configuration) : IConfigureOptions<OperatingModeOptions> {
  /// <inheritdoc />
  public void Configure(OperatingModeOptions options) {
    ArgumentNullException.ThrowIfNull(options);
    if (configuration is null) {
      return;
    }
    var mode = configuration[OperatingModeOptions.MODE_KEY];
    if (!string.IsNullOrWhiteSpace(mode)) {
      options.Mode = OperatingModes.Canonicalize(mode);
    }
    var environmentId = configuration[OperatingModeOptions.ENVIRONMENT_ID_KEY];
    if (!string.IsNullOrWhiteSpace(environmentId)) {
      options.EnvironmentId = environmentId.Trim();
    }
    foreach (var modeSection in configuration.GetSection(OperatingModeOptions.MODES_SECTION).GetChildren()) {
      var name = OperatingModes.Canonicalize(modeSection.Key);
      if (!options.Modes.TryGetValue(name, out var definition)) {
        definition = new OperatingModeDefinition();
        options.Modes[name] = definition;
      }
      var basedOn = modeSection[nameof(OperatingModeDefinition.BasedOn)];
      if (!string.IsNullOrWhiteSpace(basedOn)) {
        definition.BasedOn = OperatingModes.Canonicalize(basedOn);
      }
      foreach (var capability in modeSection.GetSection(nameof(OperatingModeDefinition.Capabilities)).GetChildren()) {
        if (CapabilityOutcomes.Parse(capability.Value) is { } outcome) {
          definition.Capabilities[capability.Key] = outcome;
        }
      }
      foreach (var allowlist in modeSection.GetSection(nameof(OperatingModeDefinition.Allowlists)).GetChildren()) {
        var targets = allowlist.GetChildren().Select(t => t.Value?.Trim()).Where(t => !string.IsNullOrEmpty(t)).Select(t => t!).ToList();
        definition.Allowlists[allowlist.Key] = targets;
      }
    }
    _bindFence(configuration.GetSection(EnvironmentFenceOptions.SECTION), options.Fence);
  }

  /// <summary>
  /// AutoRebindFrom binds from one comma-separated value (an environment variable, <c>sand,dev,qa</c>) or from a list;
  /// each id is trimmed and empty ones are dropped.
  /// </summary>
  private static void _bindAutoRebindFrom(IConfigurationSection section, IList<string> environments) {
    var values = section.Value is { } single ? [single] : section.GetChildren().Select(child => child.Value);
    foreach (var id in values.SelectMany(value => (value ?? string.Empty).Split(',')).Select(id => id.Trim())) {
      if (id.Length > 0) {
        environments.Add(id);
      }
    }
  }

  private static void _bindFence(IConfigurationSection section, EnvironmentFenceOptions fence) {
    var onRestore = section[nameof(EnvironmentFenceOptions.OnRestoreDetected)]?.Trim();
    if (string.Equals(onRestore, nameof(RestoreResponse.RefuseStart), StringComparison.OrdinalIgnoreCase)) {
      fence.OnRestoreDetected = RestoreResponse.RefuseStart;
    } else if (string.Equals(onRestore, nameof(RestoreResponse.Isolate), StringComparison.OrdinalIgnoreCase)) {
      fence.OnRestoreDetected = RestoreResponse.Isolate;
    }
    if (bool.TryParse(section[nameof(EnvironmentFenceOptions.RebindEnvironment)], out var rebind)) {
      fence.RebindEnvironment = rebind;
    }
    _bindAutoRebindFrom(section.GetSection(nameof(EnvironmentFenceOptions.AutoRebindFrom)), fence.AutoRebindFrom);
    foreach (var entry in section.GetSection(nameof(EnvironmentFenceOptions.ProtectedNamespaces)).GetChildren()) {
      var ns = entry[nameof(ProtectedNamespace.Namespace)];
      var owner = entry[nameof(ProtectedNamespace.Owner)];
      if (!string.IsNullOrWhiteSpace(ns)) {
        // An entry without an owner protects the namespace against every environment.
        fence.ProtectedNamespaces.Add(new ProtectedNamespace(ns.Trim(), owner?.Trim() ?? string.Empty));
      }
    }
  }
}
