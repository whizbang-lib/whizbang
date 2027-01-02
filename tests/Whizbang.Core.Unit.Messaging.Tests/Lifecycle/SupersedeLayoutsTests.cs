// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.Extensions.Options;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Configuration;
using Whizbang.Core.Lifecycle;

namespace Whizbang.Core.Tests.Lifecycle;

/// <summary>
/// The layout of each superseding event type, resolved at startup (#2435): configuration over the type's attribute over
/// the default, which keeps every copy whole in this release. A layout this release does not build stops the host,
/// naming the setting.
/// </summary>
/// <code-under-test>src/Whizbang.Core/Lifecycle/SupersedeLayouts.cs</code-under-test>
/// <docs>fundamentals/events/superseding-events#layouts</docs>
public class SupersedeLayoutsTests {
  public sealed record Plain;
  public sealed record Declared;
  public sealed record Overridden;

  public static class Outer {
    public sealed record Nested;
  }

  private const string PLAIN = "Whizbang.Core.Tests.Lifecycle.SupersedeLayoutsTests+Plain";
  private const string DECLARED = "Whizbang.Core.Tests.Lifecycle.SupersedeLayoutsTests+Declared";
  private const string OVERRIDDEN = "Whizbang.Core.Tests.Lifecycle.SupersedeLayoutsTests+Overridden";
  private const string TYPES = "Whizbang:EventStore:Superseding:Types";

  private static readonly Type[] _types = [typeof(Plain), typeof(Declared), typeof(Overridden)];

  private static SupersedeLayout _declared(Type type) =>
    type == typeof(Plain) ? SupersedeLayout.Default : SupersedeLayout.EnvelopeOnly;

  [Test]
  public async Task Resolve_ConfigurationWinsOverTheAttribute_WhichWinsOverTheDefaultAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[OVERRIDDEN] = new SupersedingTypeOptions { Layout = SupersedeLayout.RemoveOlder };

    var layouts = SupersedeLayouts.Resolve(options, _types, _declared);

    var byType = layouts.Types.ToDictionary(t => t.EventType);
    await Assert.That(layouts.Types.Select(t => t.EventType)).IsEquivalentTo([typeof(Declared), typeof(Overridden), typeof(Plain)],
      TUnit.Assertions.Enums.CollectionOrdering.Matching).Because("in name order, so the report and the stored rows are stable");
    await Assert.That((byType[typeof(Plain)].Layout, byType[typeof(Plain)].Source))
      .IsEqualTo((SupersedeLayout.Default, SupersedeLayoutSource.Default));
    await Assert.That((byType[typeof(Declared)].Layout, byType[typeof(Declared)].Source))
      .IsEqualTo((SupersedeLayout.EnvelopeOnly, SupersedeLayoutSource.Attribute));
    await Assert.That((byType[typeof(Overridden)].Layout, byType[typeof(Overridden)].Source))
      .IsEqualTo((SupersedeLayout.RemoveOlder, SupersedeLayoutSource.Configuration))
      .Because("configuration wins, so an operator changes a layout without a build");
    await Assert.That(layouts.UnmatchedKeys).IsEmpty();
  }

  /// <summary>
  /// The design decision of this release: nothing names a layout, so nothing is given up. Fails if the default starts
  /// converting or removing older copies before the layouts it stands for are built.
  /// </summary>
  [Test]
  public async Task Resolve_ATypeThatNamesNoLayout_KeepsEveryCopyWhole_AndSaysSoAsync() {
    var layouts = SupersedeLayouts.Resolve(new SupersedingLayoutOptions(), [typeof(Plain)], _declared);

    var plain = layouts.Types.Single();
    await Assert.That(plain.Layout).IsEqualTo(SupersedeLayout.Default);
    await Assert.That(plain.Reason).Contains("kept whole").And.Contains("Layered").And.Contains("Archive")
      .And.Contains("EnvelopeOnly").And.Contains("RemoveOlder");
    await Assert.That(new Whizbang.Core.Attributes.SupersedingAttribute().Layout).IsEqualTo(SupersedeLayout.Default)
      .Because("an attribute that names no layout is on the default");
  }

  [Test]
  public async Task Resolve_AnExplicitDefaultInConfiguration_ReturnsTheTypeToTheDefault_WhateverItsAttributeSaysAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[DECLARED] = new SupersedingTypeOptions { Layout = SupersedeLayout.Default };

    var declared = SupersedeLayouts.Resolve(options, [typeof(Declared)], _declared).Types.Single();

    await Assert.That((declared.Layout, declared.Source)).IsEqualTo((SupersedeLayout.Default, SupersedeLayoutSource.Configuration));
  }

  /// <summary>
  /// Resolving is not validating: a configured layout this release does not build is resolved as written, with where it
  /// came from, and it is the validator that stops the host on it. An entry with no settings object at all is ignored.
  /// </summary>
  [Test]
  public async Task Resolve_ALayoutThatIsNotBuilt_IsResolvedAsWritten_AndAnEntryWithNoSettingsIsIgnoredAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[PLAIN] = new SupersedingTypeOptions { Layout = SupersedeLayout.Layered };
    options.Types[DECLARED] = null!;

    var layouts = SupersedeLayouts.Resolve(options, [typeof(Plain), typeof(Declared)], _declared);
    var plain = layouts.Types.Single(t => t.EventType == typeof(Plain));
    var declared = layouts.Types.Single(t => t.EventType == typeof(Declared));

    await Assert.That((plain.Layout, plain.Source)).IsEqualTo((SupersedeLayout.Layered, SupersedeLayoutSource.Configuration));
    await Assert.That(plain.Reason).IsEqualTo($"set by {TYPES}:{PLAIN}:Layout");
    await Assert.That((declared.Layout, declared.Source)).IsEqualTo((SupersedeLayout.EnvelopeOnly, SupersedeLayoutSource.Attribute))
      .Because("an entry that binds to nothing overrides nothing");
    await Assert.That(SupersedeLayouts.Validate(options, [typeof(Plain), typeof(Declared)], _declared).Count).IsEqualTo(1);
  }

  [Test]
  public async Task Resolve_EachReason_SaysWhereTheLayoutCameFrom_AndWhatItDoesAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[OVERRIDDEN] = new SupersedingTypeOptions { Layout = SupersedeLayout.RemoveOlder };

    var byType = SupersedeLayouts.Resolve(options, _types, _declared).Types.ToDictionary(t => t.EventType, t => t.Reason);

    await Assert.That(byType[typeof(Plain)]).StartsWith("no layout is declared or configured");
    await Assert.That(byType[typeof(Declared)]).IsEqualTo("declared on the type: an older copy keeps its envelope and gives up its body");
    await Assert.That(byType[typeof(Overridden)])
      .IsEqualTo($"set by {TYPES}:{OVERRIDDEN}:Layout: an older copy is removed, which leaves a hole in its stream");
  }

  [Test]
  public async Task Resolve_ATypeIsNamedWithOrWithoutItsAssembly_AndANestedTypeByItsPlusNameAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[PLAIN + ", Whizbang.Core.Unit.Messaging.Tests"] = new SupersedingTypeOptions { Layout = SupersedeLayout.EnvelopeOnly };
    options.Types["Whizbang.Core.Tests.Lifecycle.SupersedeLayoutsTests+Outer+Nested"] =
      new SupersedingTypeOptions { Layout = SupersedeLayout.RemoveOlder };

    var byType = SupersedeLayouts.Resolve(options, [typeof(Plain), typeof(Outer.Nested)], _ => SupersedeLayout.Default)
      .Types.ToDictionary(t => t.EventType, t => t.Layout);

    await Assert.That(byType[typeof(Plain)]).IsEqualTo(SupersedeLayout.EnvelopeOnly);
    await Assert.That(byType[typeof(Outer.Nested)]).IsEqualTo(SupersedeLayout.RemoveOlder);
  }

  [Test]
  public async Task Resolve_AnEntryThatNamesNoSupersedingType_IsListed_NotAppliedAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types["MyApp.Zeta"] = new SupersedingTypeOptions { Layout = SupersedeLayout.RemoveOlder };
    options.Types["MyApp.Alpha"] = new SupersedingTypeOptions { Layout = SupersedeLayout.EnvelopeOnly };

    var layouts = SupersedeLayouts.Resolve(options, [typeof(Plain)], _declared);

    await Assert.That(layouts.UnmatchedKeys).IsEquivalentTo(["MyApp.Alpha", "MyApp.Zeta"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("one configuration may serve several services, so an entry for a type this one does not declare only warns");
    await Assert.That(layouts.Types.Single().Layout).IsEqualTo(SupersedeLayout.Default);
  }

  [Test]
  public async Task MarkerReplay_IsDeliverUnlessTheTypeIsSetToSkip_AndIsReadByTheStoredNameAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[DECLARED] = new SupersedingTypeOptions { MarkerReplay = MarkerReplay.Skip };

    var layouts = SupersedeLayouts.Resolve(options, _types, _declared);

    await Assert.That(layouts.Types.Single(t => t.EventType == typeof(Declared)).MarkerReplay).IsEqualTo(MarkerReplay.Skip);
    await Assert.That(layouts.Types.Single(t => t.EventType == typeof(Declared)).Layout).IsEqualTo(SupersedeLayout.EnvelopeOnly)
      .Because("an entry that sets only the marker replay leaves the attribute's layout");
    await Assert.That(layouts.MarkerReplayOf(DECLARED + ", Whizbang.Core.Unit.Messaging.Tests")).IsEqualTo(MarkerReplay.Skip)
      .Because("a read asks by the name the marker is stored under");
    await Assert.That(layouts.MarkerReplayOf(PLAIN)).IsEqualTo(MarkerReplay.Deliver);
    await Assert.That(layouts.MarkerReplayOf("MyApp.NotDeclaredHere, MyApp")).IsEqualTo(MarkerReplay.Deliver);
    await Assert.That(Enum.GetValues<MarkerReplay>().Select(r => $"{r}={(int)r}"))
      .IsEquivalentTo(["Deliver=0", "Skip=1"], TUnit.Assertions.Enums.CollectionOrdering.Matching)
      .Because("an entry that sets nothing delivers");
  }

  [Test]
  [Arguments(SupersedeLayout.Default, true)]
  [Arguments(SupersedeLayout.EnvelopeOnly, true)]
  [Arguments(SupersedeLayout.RemoveOlder, true)]
  [Arguments(SupersedeLayout.Archive, false)]
  [Arguments(SupersedeLayout.Layered, false)]
  [Arguments(SupersedeLayout.ReplaceInPlace, false)]
  [Arguments((SupersedeLayout)42, false)]
  public async Task IsBuilt_IsTrueOnlyForTheLayoutsThisReleaseBuildsAsync(SupersedeLayout layout, bool built) {
    await Assert.That(SupersedeLayouts.IsBuilt(layout)).IsEqualTo(built);
  }

  /// <summary>The stored numbers never change: the reaper reads them from <c>wh_supersede_layouts</c>.</summary>
  [Test]
  public async Task TheLayouts_KeepTheirStoredNumbersAsync() {
    await Assert.That(Enum.GetValues<SupersedeLayout>().Select(l => $"{l}={(int)l}"))
      .IsEquivalentTo(["Default=0", "Archive=1", "Layered=2", "EnvelopeOnly=3", "ReplaceInPlace=4", "RemoveOlder=5"],
        TUnit.Assertions.Enums.CollectionOrdering.Matching);
  }

  [Test]
  [Arguments(SupersedeLayout.Archive)]
  [Arguments(SupersedeLayout.Layered)]
  [Arguments(SupersedeLayout.ReplaceInPlace)]
  public async Task Validate_AConfiguredLayoutThatIsNotBuilt_FailsNamingTheSettingAsync(SupersedeLayout layout) {
    var options = new SupersedingLayoutOptions();
    options.Types[PLAIN] = new SupersedingTypeOptions { Layout = layout };

    var failure = SupersedeLayouts.Validate(options, _types, _declared).Single();

    await Assert.That(failure).StartsWith($"{TYPES}:{PLAIN}:Layout is {layout}, which this release of Whizbang does not build yet.")
      .And.Contains("EnvelopeOnly").And.Contains("RemoveOlder").And.Contains("Default");
  }

  [Test]
  public async Task Validate_AnAttributeLayoutThatIsNotBuilt_FailsNamingTheTypeAndTheSettingThatOverridesItAsync() {
    var failure = SupersedeLayouts.Validate(new SupersedingLayoutOptions(), [typeof(Plain)], _ => SupersedeLayout.Layered).Single();

    await Assert.That(failure).StartsWith($"{PLAIN} declares [Superseding(Layout = SupersedeLayout.Layered)], which this release of Whizbang does not build yet.")
      .And.Contains($"{TYPES}:{PLAIN}:Layout");
    await Assert.That(SupersedeLayouts.LayoutSetting(typeof(Plain))).IsEqualTo($"{TYPES}:{PLAIN}:Layout");
  }

  [Test]
  public async Task Validate_AnAttributeLayoutThatIsNotBuilt_ButOverriddenByABuiltOne_PassesAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[PLAIN] = new SupersedingTypeOptions { Layout = SupersedeLayout.EnvelopeOnly };

    await Assert.That(SupersedeLayouts.Validate(options, [typeof(Plain)], _ => SupersedeLayout.Archive)).IsEmpty()
      .Because("configuration wins, so the layout the attribute names is never used");
  }

  [Test]
  public async Task Validate_AnEntryThatSetsOnlyTheMarkerReplay_DoesNotOverrideAnUnbuiltAttributeLayoutAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[PLAIN] = new SupersedingTypeOptions { MarkerReplay = MarkerReplay.Skip };

    await Assert.That(SupersedeLayouts.Validate(options, [typeof(Plain)], _ => SupersedeLayout.Archive).Count).IsEqualTo(1);
  }

  [Test]
  public async Task Validate_AValueThatIsNoLayoutOrNoMarkerReplay_FailsAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[PLAIN] = new SupersedingTypeOptions { Layout = (SupersedeLayout)42, MarkerReplay = (MarkerReplay)9 };

    var failures = SupersedeLayouts.Validate(options, [typeof(Plain)], _declared);

    await Assert.That(failures.Count).IsEqualTo(2);
    await Assert.That(failures[0]).StartsWith($"{TYPES}:{PLAIN}:Layout is 42, which is not a superseding layout.");
    await Assert.That(failures[1]).IsEqualTo($"{TYPES}:{PLAIN}:MarkerReplay is 9; it is Deliver or Skip.");
  }

  [Test]
  public async Task Validate_TwoEntriesForOneType_FailNamingBoth_AndResolveReadsTheFirstAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[PLAIN] = new SupersedingTypeOptions { Layout = SupersedeLayout.EnvelopeOnly };
    options.Types[PLAIN + ", Whizbang.Core.Unit.Messaging.Tests"] = new SupersedingTypeOptions { Layout = SupersedeLayout.RemoveOlder };

    var failure = SupersedeLayouts.Validate(options, [typeof(Plain)], _declared).Single();

    await Assert.That(failure).StartsWith($"{TYPES} holds 2 entries for {PLAIN}: '{PLAIN}', '{PLAIN}, Whizbang.Core.Unit.Messaging.Tests'.");
    await Assert.That(SupersedeLayouts.Resolve(options, [typeof(Plain)], _declared).Types.Single().Layout).IsEqualTo(SupersedeLayout.EnvelopeOnly);
  }

  [Test]
  public async Task Validate_TheDefaults_AndEveryBuiltLayout_PassAsync() {
    var options = new SupersedingLayoutOptions();
    options.Types[PLAIN] = new SupersedingTypeOptions { Layout = SupersedeLayout.RemoveOlder, MarkerReplay = MarkerReplay.Skip };
    options.Types["MyApp.NotDeclaredHere"] = new SupersedingTypeOptions { Layout = SupersedeLayout.EnvelopeOnly };

    await Assert.That(SupersedeLayouts.Validate(new SupersedingLayoutOptions(), _types, _declared)).IsEmpty();
    await Assert.That(SupersedeLayouts.Validate(options, _types, _declared)).IsEmpty();
  }

  [Test]
  public async Task TheValidator_StopsTheHostOnlyOnALayoutItCannotApply_OverTheRegisteredTypesAsync() {
    var validator = new SupersedingLayoutOptionsValidator();
    var bad = new SupersedingLayoutOptions();
    bad.Types["MyApp.Anything"] = new SupersedingTypeOptions { Layout = SupersedeLayout.Layered };

    await Assert.That(validator.Validate(null, new SupersedingLayoutOptions()).Succeeded).IsTrue();
    var result = validator.Validate(Options.DefaultName, bad);
    await Assert.That(result.Failed).IsTrue();
    await Assert.That(result.FailureMessage).Contains($"{TYPES}:MyApp.Anything:Layout is Layered");
    await Assert.That(() => validator.Validate(null, null!)).Throws<ArgumentNullException>();
  }

  [Test]
  public async Task TheArguments_AreCheckedAsync() {
    var options = new SupersedingLayoutOptions();

    await Assert.That(() => SupersedeLayouts.Resolve(null!, _types, _declared)).Throws<ArgumentNullException>();
    await Assert.That(() => SupersedeLayouts.Resolve(options, null!, _declared)).Throws<ArgumentNullException>();
    await Assert.That(() => SupersedeLayouts.Resolve(options, _types, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => SupersedeLayouts.Validate(null!, _types, _declared)).Throws<ArgumentNullException>();
    await Assert.That(() => SupersedeLayouts.Validate(options, null!, _declared)).Throws<ArgumentNullException>();
    await Assert.That(() => SupersedeLayouts.Validate(options, _types, null!)).Throws<ArgumentNullException>();
    await Assert.That(() => SupersedeLayouts.LayoutSetting(null!)).Throws<ArgumentNullException>();
    await Assert.That(() => SupersedeLayouts.Resolve(options, _types, _declared).MarkerReplayOf(null!)).Throws<ArgumentNullException>();
  }
}
