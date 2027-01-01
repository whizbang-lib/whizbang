// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Core.OperatingMode;

/// <summary>
/// An application capability and what each mode does with it by default (#2712). Declared with
/// <see cref="OperatingModeServiceCollectionExtensions.AddOperatingCapability"/>; configuration overrides the defaults.
/// A mode the declaration does not name gives the capability <see cref="OperatingCapabilities.EXTERNAL"/>'s outcome in
/// that mode (Suppress in Isolated, Allow in ReadOnly and Normal).
/// </summary>
/// <param name="Name">The capability's name, conventionally dotted and prefixed by the application (<c>billing.email</c>).</param>
/// <param name="Defaults">The outcome per mode; modes compare without regard to case.</param>
/// <docs>operations/operating-mode/modes-and-capabilities#declaring-capabilities</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeMatrixTests.cs:AddOperatingCapability_DeclaresTheDefaultPerMode_AndConfigOverridesItAsync</tests>
public sealed record OperatingCapabilityDeclaration(string Name, IReadOnlyDictionary<string, CapabilityOutcome> Defaults);

/// <summary>Declares an application capability's default outcome per mode.</summary>
/// <docs>operations/operating-mode/modes-and-capabilities#declaring-capabilities</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeServiceCollectionExtensionsTests.cs:AddOperatingCapability_IsSeenByTheStateAsync</tests>
public sealed class OperatingCapabilityBuilder {
  private readonly Dictionary<string, CapabilityOutcome> _defaults = new(StringComparer.OrdinalIgnoreCase);

  /// <summary>Sets the capability's default outcome in <paramref name="mode"/>.</summary>
  /// <param name="mode">A mode name.</param>
  /// <param name="outcome">The outcome.</param>
  /// <returns>The same builder.</returns>
  public OperatingCapabilityBuilder When(string mode, CapabilityOutcome outcome) {
    ArgumentException.ThrowIfNullOrWhiteSpace(mode);
    _defaults[OperatingModes.Canonicalize(mode)] = outcome;
    return this;
  }

  internal OperatingCapabilityDeclaration Build(string name) => new(name, _defaults);
}

/// <summary>A capability was checked that no code declared (<see cref="OperatingModeDiagnostics.UndeclaredCapability"/>).</summary>
/// <docs>operations/operating-mode/modes-and-capabilities#declaring-capabilities</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeMatrixTests.cs:CheckingAnUndeclaredCapability_ThrowsNamingItAsync</tests>
public sealed class UndeclaredCapabilityException : InvalidOperationException {
  /// <summary>Creates the exception.</summary>
  public UndeclaredCapabilityException() : base(OperatingModeDiagnostics.UndeclaredCapability.ToString()) { }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">The message.</param>
  public UndeclaredCapabilityException(string message) : base(message) { }

  /// <summary>Creates the exception.</summary>
  /// <param name="message">The message.</param>
  /// <param name="innerException">The cause.</param>
  public UndeclaredCapabilityException(string message, Exception innerException) : base(message, innerException) { }

  /// <summary>The capability that was checked; null when the exception was not made by <see cref="For"/>.</summary>
  public string? Capability { get; private init; }

  /// <summary>The exception for checking <paramref name="capability"/>, naming it.</summary>
  /// <param name="capability">The capability that was checked.</param>
  /// <returns>The exception.</returns>
  public static UndeclaredCapabilityException For(string capability) =>
    new(OperatingModeDiagnostics.UndeclaredCapability + ": '" + capability + "'. Declare it with AddOperatingCapability, or fix the name.") {
      Capability = capability,
    };
}

/// <summary>
/// The mode-to-capability matrix (#2712): the code defaults, the application's declared defaults, custom modes and
/// configuration over all of them. Immutable once built.
/// </summary>
/// <remarks>
/// <para>Code defaults: Normal allows everything. Isolated allows relay, consume and provisioning (the broker rule then
/// holds them on any broker the fence has not bound to this copy), denies recreate, holds schedules, allows commands
/// and suppresses external effects. ReadOnly holds relay and schedules, denies provisioning and commands, allows
/// consume. Disconnected holds messaging, provisioning and schedules and denies commands; only the instance itself enters
/// it. Standby is reserved and refused.</para>
/// <para>A custom mode starts from its <c>BasedOn</c> built-in mode (Isolated when it names none) and overrides cells.</para>
/// <para>Checking a capability that is neither built in nor declared throws <see cref="UndeclaredCapabilityException"/>:
/// a typo would otherwise be a capability nobody governs.</para>
/// </remarks>
/// <docs>operations/operating-mode/modes-and-capabilities#default-matrix</docs>
/// <tests>tests/Whizbang.Core.Tests/OperatingMode/OperatingModeMatrixTests.cs</tests>
public sealed class OperatingModeMatrix {
  private static readonly Dictionary<string, Dictionary<string, CapabilityOutcome>> _codeDefaults =
    new(StringComparer.OrdinalIgnoreCase) {
      [OperatingModes.ISOLATED] = new(StringComparer.OrdinalIgnoreCase) {
        [OperatingCapabilities.PROVISIONING_RECREATE] = CapabilityOutcome.Deny,
        [OperatingCapabilities.SCHEDULES] = CapabilityOutcome.Hold,
        [OperatingCapabilities.EXTERNAL] = CapabilityOutcome.Suppress,
      },
      [OperatingModes.READ_ONLY] = new(StringComparer.OrdinalIgnoreCase) {
        [OperatingCapabilities.MESSAGING_RELAY] = CapabilityOutcome.Hold,
        [OperatingCapabilities.PROVISIONING] = CapabilityOutcome.Deny,
        [OperatingCapabilities.PROVISIONING_RECREATE] = CapabilityOutcome.Deny,
        [OperatingCapabilities.SCHEDULES] = CapabilityOutcome.Hold,
        [OperatingCapabilities.COMMANDS_ACCEPT] = CapabilityOutcome.Deny,
      },
      // External effects stay allowed: what runs is work already taken, and a Hold or a Suppress would have to be recorded
      // in the datastore that cannot be reached.
      [OperatingModes.DISCONNECTED] = new(StringComparer.OrdinalIgnoreCase) {
        [OperatingCapabilities.MESSAGING_RELAY] = CapabilityOutcome.Hold,
        [OperatingCapabilities.MESSAGING_CONSUME] = CapabilityOutcome.Hold,
        [OperatingCapabilities.PROVISIONING] = CapabilityOutcome.Hold,
        [OperatingCapabilities.PROVISIONING_RECREATE] = CapabilityOutcome.Deny,
        [OperatingCapabilities.SCHEDULES] = CapabilityOutcome.Hold,
        [OperatingCapabilities.COMMANDS_ACCEPT] = CapabilityOutcome.Deny,
      },
      [OperatingModes.STANDBY] = new(StringComparer.OrdinalIgnoreCase) {
        [OperatingCapabilities.MESSAGING_RELAY] = CapabilityOutcome.Hold,
        [OperatingCapabilities.MESSAGING_CONSUME] = CapabilityOutcome.Hold,
        [OperatingCapabilities.PROVISIONING] = CapabilityOutcome.Hold,
        [OperatingCapabilities.PROVISIONING_RECREATE] = CapabilityOutcome.Deny,
        [OperatingCapabilities.SCHEDULES] = CapabilityOutcome.Hold,
        [OperatingCapabilities.COMMANDS_ACCEPT] = CapabilityOutcome.Deny,
        [OperatingCapabilities.EXTERNAL] = CapabilityOutcome.Suppress,
      },
    };

  private readonly IReadOnlyDictionary<string, OperatingCapabilityDeclaration> _declared;
  private readonly IDictionary<string, OperatingModeDefinition> _modes;

  /// <summary>Builds the matrix.</summary>
  /// <param name="declarations">The application's declared capabilities; a later declaration of a name wins.</param>
  /// <param name="modes">Configured modes: a built-in mode's overrides, or a custom mode.</param>
  public OperatingModeMatrix(IEnumerable<OperatingCapabilityDeclaration> declarations, IDictionary<string, OperatingModeDefinition> modes) {
    ArgumentNullException.ThrowIfNull(declarations);
    ArgumentNullException.ThrowIfNull(modes);
    var declared = new Dictionary<string, OperatingCapabilityDeclaration>(StringComparer.OrdinalIgnoreCase);
    foreach (var declaration in declarations) {
      declared[declaration.Name] = declaration;
    }
    _declared = declared;
    _modes = modes;
  }

  /// <summary>The code defaults alone: no declarations, no configuration.</summary>
  public static OperatingModeMatrix Default { get; } =
    new([], new Dictionary<string, OperatingModeDefinition>(StringComparer.OrdinalIgnoreCase));

  /// <summary>Every capability the matrix knows: the built-in ones and the declared ones.</summary>
  public IReadOnlyList<string> GetCapabilities() =>
    [.. OperatingCapabilities.BuiltIn, .. _declared.Keys.Where(k => !OperatingCapabilities.BuiltIn.Contains(k, StringComparer.OrdinalIgnoreCase))];

  /// <summary>The modes an operator may select: Normal, Isolated, ReadOnly and every configured custom mode.</summary>
  public IReadOnlyList<string> GetSelectableModes() =>
    [OperatingModes.NORMAL, OperatingModes.ISOLATED, OperatingModes.READ_ONLY,
      .. _modes.Keys.Where(m => !OperatingModes.BuiltIn.Contains(m, StringComparer.OrdinalIgnoreCase)).Order(StringComparer.Ordinal)];

  /// <summary>
  /// Why <paramref name="mode"/> cannot be selected, or null when it can: an unknown name, the reserved Standby, the
  /// instance's own Disconnected, a custom mode based on neither, or a mode whose relay outcome would drop outbox rows (Suppress or Deny).
  /// </summary>
  /// <param name="mode">A mode name.</param>
  /// <returns>The refusal, or null.</returns>
  public string? RefusalOf(string? mode) {
    var canonical = OperatingModes.Canonicalize(mode);
    if (string.Equals(canonical, OperatingModes.STANDBY, StringComparison.Ordinal)) {
      return _unknown(canonical, "is reserved for a warm-standby region and cannot be selected yet");
    }
    if (string.Equals(canonical, OperatingModes.DISCONNECTED, StringComparison.Ordinal)) {
      return _unknown(canonical, "is entered by an instance that cannot reach its datastore and cannot be selected");
    }
    var builtIn = OperatingModes.BuiltIn.Contains(canonical, StringComparer.Ordinal);
    if (!builtIn && !_modes.ContainsKey(canonical)) {
      return _unknown(canonical, "names no mode");
    }
    if (!builtIn && _declaredBaseOf(canonical) is var basedOn
        && (basedOn is OperatingModes.STANDBY or OperatingModes.DISCONNECTED || !OperatingModes.BuiltIn.Contains(basedOn, StringComparer.Ordinal))) {
      return _unknown(canonical, "is based on '" + basedOn + "', which is not a mode it can start from");
    }
    var relay = Outcome(canonical, OperatingCapabilities.MESSAGING_RELAY);
    if (relay is CapabilityOutcome.Suppress or CapabilityOutcome.Deny) {
      return OperatingModeDiagnostics.UnknownMode + ": mode '" + canonical + "' sets " + OperatingCapabilities.MESSAGING_RELAY
        + " to " + relay + ", which would drop outbox rows; use Hold.";
    }
    return null;
  }

  /// <summary>The rank used to name the effective mode: a custom mode ranks as the mode it is based on.</summary>
  /// <param name="mode">A mode name.</param>
  /// <returns>The rank.</returns>
  public int RankOf(string mode) {
    var canonical = OperatingModes.Canonicalize(mode);
    return OperatingModes.BuiltIn.Contains(canonical, StringComparer.Ordinal)
      ? OperatingModes.RankOf(canonical)
      : OperatingModes.RankOf(_baseOf(canonical));
  }

  /// <summary>What <paramref name="mode"/> does with <paramref name="capability"/>.</summary>
  /// <param name="mode">A mode name; null or blank is Normal.</param>
  /// <param name="capability">A capability name.</param>
  /// <returns>The outcome.</returns>
  /// <exception cref="UndeclaredCapabilityException">The capability is neither built in nor declared.</exception>
  public CapabilityOutcome Outcome(string? mode, string capability) {
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    var isBuiltIn = OperatingCapabilities.BuiltIn.Contains(capability, StringComparer.OrdinalIgnoreCase);
    if (!isBuiltIn && !_declared.ContainsKey(capability)) {
      throw UndeclaredCapabilityException.For(capability);
    }
    return _outcome(OperatingModes.Canonicalize(mode), capability, isBuiltIn);
  }

  /// <summary>
  /// Whether <paramref name="mode"/>'s allowlist for <paramref name="capability"/> accepts <paramref name="target"/>:
  /// the target itself is listed, or it is in a listed domain. A custom mode without a list of its own uses its base
  /// mode's. No list accepts nothing.
  /// </summary>
  /// <param name="mode">A mode name.</param>
  /// <param name="capability">A capability name.</param>
  /// <param name="target">What the effect reaches.</param>
  /// <returns>Whether it is accepted.</returns>
  public bool AllowlistAccepts(string? mode, string capability, string target) {
    ArgumentException.ThrowIfNullOrWhiteSpace(capability);
    ArgumentNullException.ThrowIfNull(target);
    var canonical = OperatingModes.Canonicalize(mode);
    while (true) {
      if (_modes.TryGetValue(canonical, out var definition) && definition.Allowlists.TryGetValue(capability, out var list)) {
        return list.Any(entry => _accepts(entry, target.Trim()));
      }
      if (OperatingModes.BuiltIn.Contains(canonical, StringComparer.Ordinal)) {
        return false;
      }
      canonical = _baseOf(canonical);
    }
  }

  private static bool _accepts(string entry, string target) =>
    string.Equals(entry, target, StringComparison.OrdinalIgnoreCase)
    || target.EndsWith("@" + entry, StringComparison.OrdinalIgnoreCase)
    || target.EndsWith("." + entry, StringComparison.OrdinalIgnoreCase);

  private CapabilityOutcome _outcome(string mode, string capability, bool isBuiltIn) {
    if (_modes.TryGetValue(mode, out var definition) && definition.Capabilities.TryGetValue(capability, out var configured)) {
      return configured;
    }
    var builtIn = OperatingModes.BuiltIn.Contains(mode, StringComparer.Ordinal);
    if (!builtIn) {
      // A custom mode inherits every cell it does not override from the mode it is based on.
      return _outcome(_baseOf(mode), capability, isBuiltIn);
    }
    if (!isBuiltIn) {
      var declaration = _declared[capability];
      var declaredDefault = declaration.Defaults.FirstOrDefault(d => string.Equals(d.Key, mode, StringComparison.OrdinalIgnoreCase));
      return declaredDefault.Key is not null ? declaredDefault.Value : _outcome(mode, OperatingCapabilities.EXTERNAL, isBuiltIn: true);
    }
    return _codeDefaults.TryGetValue(mode, out var defaults) && defaults.TryGetValue(capability, out var outcome)
      ? outcome
      : CapabilityOutcome.Allow;
  }

  private string _declaredBaseOf(string customMode) =>
    _modes.TryGetValue(customMode, out var definition) && definition.BasedOn is { } basedOn
      ? OperatingModes.Canonicalize(basedOn)
      : OperatingModes.ISOLATED;

  /// <summary>The built-in mode a custom mode starts from; Isolated when it names none, or names something else.</summary>
  private string _baseOf(string customMode) {
    var basedOn = _declaredBaseOf(customMode);
    return OperatingModes.BuiltIn.Contains(basedOn, StringComparer.Ordinal) ? basedOn : OperatingModes.ISOLATED;
  }

  private string _unknown(string mode, string why) =>
    OperatingModeDiagnostics.UnknownMode + ": mode '" + mode + "' " + why + ". The modes that exist: "
    + string.Join(", ", GetSelectableModes()) + ".";
}
