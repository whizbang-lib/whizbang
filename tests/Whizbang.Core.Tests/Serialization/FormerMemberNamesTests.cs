// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Text.Json;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;
using Whizbang.Core.Serialization;

namespace Whizbang.Core.Tests.Serialization;

/// <summary>#3375: a member found in a payload by its name, or by one it had.</summary>
/// <code-under-test>src/Whizbang.Core/Serialization/FormerMemberNames.cs</code-under-test>
public class FormerMemberNamesTests {
  private sealed class Renamed;
  private sealed class Other;

  [Before(Class)]
  public static void Register() {
    FormerMemberNames.Register(typeof(Renamed), "now", "wrong");
    FormerMemberNames.Register(typeof(Renamed), "now", "first", "second");
  }

  [Test]
  [Arguments("""{ "now": 1, "first": 2 }""", 1)]
  [Arguments("""{ "second": 3, "first": 2 }""", 2)]
  [Arguments("""{ "second": 3 }""", 3)]
  [Arguments("""{ "wrong": 4 }""", null)]
  [Arguments("{ }", null)]
  [Arguments("[1]", null)]
  public async Task AMember_IsFoundUnderItsOwnNameFirst_ThenTheOnesItHadAsync(string payload, int? expected) {
    var found = FormerMemberNames.TryGetProperty(typeof(Renamed), JsonElement.Parse(payload), "now", out var value);

    await Assert.That(found ? value.GetInt32() : (int?)null).IsEqualTo(expected);
  }

  [Test]
  public async Task AnotherTypesMemberOfThatName_HasNoneOfThemAsync() {
    await Assert.That(FormerMemberNames.TryGetProperty(typeof(Other), JsonElement.Parse("""{ "first": 2 }"""), "now", out _)).IsFalse();
  }

  [Test]
  public async Task WhatSaysNothing_IsRefusedAsync() {
    await Assert.That(() => FormerMemberNames.Register(null!, "now", "first")).Throws<ArgumentNullException>();
    await Assert.That(() => FormerMemberNames.Register(typeof(Renamed), " ", "first")).Throws<ArgumentException>();
    await Assert.That(() => FormerMemberNames.Register(typeof(Renamed), "now", null!)).Throws<ArgumentNullException>();
  }
}
