// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using TUnit.Core;
using Whizbang.Core.Archival;
using Whizbang.Core.Attributes;
using Whizbang.Core.Messaging;
using Whizbang.Core.SystemEvents;
using Whizbang.Rules;

namespace Whizbang.Core.Tests.Messaging;

/// <summary>
/// #2362: the catalog-backed rule source reads each event type's declared rules from the generated catalog (and the end
/// of life its streams are given), keys them by the type's name without the assembly, and covers only the types asked
/// for that it knows.
/// </summary>
[Category("Messaging")]
public class CatalogRuleFingerprintSourceTests {
  public sealed record Placed([property: StreamId] Guid Id) : IEvent;
  public sealed record Pinged([property: StreamId] Guid Id) : IEvent;
  public sealed record Ship : ICommand;

  private static readonly string _placed = TypeNameFormatter.FormatClrTypeName(typeof(Placed));
  private static readonly string _pinged = TypeNameFormatter.FormatClrTypeName(typeof(Pinged));

  private sealed class Catalog(params MessageTypeCatalogEntry[] entries) : IMessageTypeCatalog {
    public IReadOnlyList<MessageTypeCatalogEntry> GetAll() => entries;
  }

  private static readonly IOptions<RetiredEventTypesOptions> _noneRetired = Options.Create(new RetiredEventTypesOptions());

  private static MessageTypeCatalogEntry _event(Type type) =>
    new(type, TypeNameFormatter.FormatClrTypeName(type), "event", null);

  [Test]
  public async Task For_CoversTheNamedTypesItKnows_InAnyForm_AndLeavesOutTheRestAsync() {
    var source = new CatalogRuleFingerprintSource(new Catalog(_event(typeof(Placed)), _event(typeof(Pinged)),
      new MessageTypeCatalogEntry(typeof(Ship), TypeNameFormatter.FormatClrTypeName(typeof(Ship)), "command", null)),
      Options.Create(new StreamLifecycleOptions()), _noneRetired);

    var rules = source.RulesFor([TypeNameFormatter.Format(typeof(Placed)), "Contracts.Unknown, Contracts"]);

    await Assert.That(rules.SemanticsVersion).IsEqualTo(RuleSemantics.VERSION);
    await Assert.That(rules.EligibilitySqlVersion).IsEqualTo(RuleSemantics.ELIGIBILITY_SQL_VERSION);
    await Assert.That(rules.TypeHashes.Keys).IsEquivalentTo([_placed])
      .Because("the stored form names the type with its assembly; an unknown type is not shared");
    await Assert.That(rules.TypeHashes[_placed]).IsEqualTo(new TypeRules(_placed).Hash());
    await Assert.That(source.RulesFor(null).TypeHashes.Keys).IsEquivalentTo([_placed, _pinged])
      .Because("null covers every event type it knows; a command has no eligibility rules");
  }

  [Test]
  public async Task RulesOf_ReadsEveryDeclaredRule_AndTheConfiguredEndOfLifeActionAsync() {
    var catalog = new Catalog(
      _event(typeof(Placed)) with { Ephemeral = new EphemeralInfo(Destruction.WhenConsumed, TransientStorage.PersistedRow), IsTerminal = true, IsSuperseding = true },
      _event(typeof(Pinged)),
      new MessageTypeCatalogEntry(typeof(EventAudited), TypeNameFormatter.FormatClrTypeName(typeof(EventAudited)), "event", null));
    var lifecycle = new StreamLifecycleOptions();
    lifecycle.Types[_placed] = new StreamTypeLifecycleOptions { Action = StreamLifecycleAction.Purge };

    var rules = CatalogRuleFingerprintSource.RulesOf(catalog, lifecycle, new RetiredEventTypesOptions());

    await Assert.That(rules[_placed]).IsEqualTo(new TypeRules(_placed) {
      Ephemeral = $"{Destruction.WhenConsumed};{TransientStorage.PersistedRow}",
      Superseding = true,
      Terminal = true,
      EndOfLife = nameof(StreamLifecycleAction.Purge),
    });
    await Assert.That(rules[_pinged]).IsEqualTo(new TypeRules(_pinged));
    await Assert.That(rules[TypeNameFormatter.FormatClrTypeName(typeof(EventAudited))].DigestExempt).IsTrue();
    await Assert.That(CatalogRuleFingerprintSource.RulesOf(catalog, null, new RetiredEventTypesOptions())[_placed].EndOfLife).IsNull()
      .Because("with no lifecycle settings a type has no end-of-life action");
  }

  [Test]
  public async Task For_ReflectsTheLifecycleSettings_AndTheEmptySourceKnowsNoTypeAsync() {
    var lifecycle = new StreamLifecycleOptions();
    lifecycle.Types[_placed] = new StreamTypeLifecycleOptions { Action = StreamLifecycleAction.Purge };
    var withPolicy = new CatalogRuleFingerprintSource(new Catalog(_event(typeof(Placed))), Options.Create(lifecycle), _noneRetired);
    var without = new CatalogRuleFingerprintSource(new Catalog(_event(typeof(Placed))), Options.Create(new StreamLifecycleOptions()), _noneRetired);

    await Assert.That(withPolicy.RulesFor([_placed]).TypeHashes[_placed]).IsNotEqualTo(without.RulesFor([_placed]).TypeHashes[_placed]);
    await Assert.That(CatalogRuleFingerprintSource.Empty.RulesFor([_placed]).TypeHashes).IsEmpty();
    await Assert.That(() => new CatalogRuleFingerprintSource(null!, Options.Create(lifecycle), _noneRetired)).Throws<ArgumentNullException>();
    await Assert.That(() => new CatalogRuleFingerprintSource(new Catalog(_event(typeof(Placed))), null!, _noneRetired)).Throws<ArgumentNullException>()
      .Because("the lifecycle settings are a required dependency: a construction site that drops them fails loudly");
    await Assert.That(() => CatalogRuleFingerprintSource.RulesOf(null!, null, new RetiredEventTypesOptions())).Throws<ArgumentNullException>();
    // #2329: the retired setting is required too, so a construction site that drops it fails loudly.
    await Assert.That(() => new CatalogRuleFingerprintSource(new Catalog(_event(typeof(Placed))), Options.Create(lifecycle), null!))
      .Throws<ArgumentNullException>();
    await Assert.That(() => CatalogRuleFingerprintSource.RulesOf(new Catalog(), null, null!)).Throws<ArgumentNullException>();
    await Assert.That(RuleTypeName.Of("global::Contracts.Placed, Contracts ")).IsEqualTo("Contracts.Placed");
  }

  /// <summary>
  /// #2329: a retired type is no longer in the catalog (the application deleted it), so its rule comes from configuration:
  /// the source covers it, as retired, and a peer that has not retired it holds a different hash for it.
  /// </summary>
  [Test]
  public async Task For_CoversEachRetiredName_AsRetired_ThoughTheCatalogNoLongerDeclaresItAsync() {
    var retired = new RetiredEventTypesOptions { Names = { "Contracts.CouponIssued, Contracts" } };
    var source = new CatalogRuleFingerprintSource(new Catalog(_event(typeof(Placed))), Options.Create(new StreamLifecycleOptions()),
      Options.Create(retired));

    var rules = source.RulesFor(["Contracts.CouponIssued, Contracts", TypeNameFormatter.Format(typeof(Placed))]);

    await Assert.That(rules.TypeHashes.Keys).IsEquivalentTo(["Contracts.CouponIssued", _placed]);
    await Assert.That(rules.TypeHashes["Contracts.CouponIssued"]).IsEqualTo(new TypeRules("Contracts.CouponIssued") { Retired = true }.Hash());
    await Assert.That(source.RulesFor(null).TypeHashes.Keys).Contains("Contracts.CouponIssued")
      .Because("every type this service has a rule for is in its service fingerprint");
    await Assert.That(CatalogRuleFingerprintSource.RulesOf(new Catalog(), null, retired)["Contracts.CouponIssued"].Retired).IsTrue();
    await Assert.That(new CatalogRuleFingerprintSource(new Catalog(), Options.Create(new StreamLifecycleOptions()), _noneRetired)
      .RulesFor(["Contracts.CouponIssued"]).TypeHashes).IsEmpty()
      .Because("without the retired setting the type is unknown here, so it is not shared");
  }

  /// <summary>
  /// Owner decision (2026-11-20): a retired name this service still declares keeps its declared rules here, since the
  /// service does not retire it; a peer that retired the type then halts the pair for it, which is the visible outcome.
  /// </summary>
  [Test]
  public async Task RulesOf_ARetiredNameTheCatalogStillDeclares_KeepsItsDeclaredRulesAsync() {
    var retired = new RetiredEventTypesOptions { Names = { _placed } };

    var rules = CatalogRuleFingerprintSource.RulesOf(new Catalog(_event(typeof(Placed))), null, retired);

    await Assert.That(rules[_placed]).IsEqualTo(new TypeRules(_placed));
  }

  /// <summary>
  /// #2615: the source supports this release's versions and hashes each in that version's form. #2865: with the floor at
  /// rule semantics 4 the only form is the newest; a dropped version is rejected.
  /// </summary>
  [Test]
  public async Task For_ASupportedSemanticsVersion_HashesInItsForm_AndRejectsAnUnsupportedOneAsync() {
    var source = new CatalogRuleFingerprintSource(new Catalog(_event(typeof(Placed))),
      Options.Create(new StreamLifecycleOptions()), _noneRetired);

    var floor = source.RulesFor(null, RuleSemantics.MIN_VERSION);
    var again = source.RulesFor([_placed], RuleSemantics.MIN_VERSION);

    await Assert.That(source.Supported).IsEqualTo(RuleVersionSupport.Current);
    await Assert.That(floor.SemanticsVersion).IsEqualTo(RuleSemantics.MIN_VERSION);
    await Assert.That(floor.EligibilitySqlVersion).IsEqualTo(RuleSemantics.ELIGIBILITY_SQL_VERSION);
    await Assert.That(floor.TypeHashes[_placed]).IsEqualTo(new TypeRules(_placed).Hash(RuleSemantics.MIN_VERSION));
    await Assert.That(again.TypeHashes[_placed]).IsEqualTo(floor.TypeHashes[_placed]).Because("a form is computed once and reused");
    await Assert.That(source.RulesFor(null).TypeHashes[_placed]).IsEqualTo(new TypeRules(_placed).Hash())
      .Because("without a version the source reads its newest");
    await Assert.That(() => source.RulesFor(null, 3)).Throws<ArgumentOutOfRangeException>().Because("version 3 was dropped (#2865)");
    await Assert.That(() => source.RulesFor(null, RuleSemantics.MIN_VERSION - 1)).Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => source.RulesFor(null, RuleSemantics.VERSION + 1)).Throws<ArgumentOutOfRangeException>();
    await Assert.That(() => RuleFingerprintSourceExtensions.RulesFor(null!, null)).Throws<ArgumentNullException>();
  }
}
