// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System;
using System.Threading.Tasks;
using TUnit.Core;
using TUnit.Core.Enums;
using TUnit.Core.Interfaces;

[assembly: Whizbang.Tests.Shared.ReportStalledTests]

namespace Whizbang.Tests.Shared;

/// <summary>Not yet implemented (#2733).</summary>
[AttributeUsage(AttributeTargets.Assembly)]
internal sealed class ReportStalledTestsAttribute : Attribute, ITestStartEventReceiver, ITestEndEventReceiver {
  internal const string AFTER_VARIABLE = "WHIZBANG_STALLED_TEST_REPORT_AFTER";
  internal const string DIRECTORY_VARIABLE = "WHIZBANG_STALLED_TEST_REPORT_DIRECTORY";

  public ReportStalledTestsAttribute() {
    // Not yet implemented (#2733): reports nothing.
  }

  internal ReportStalledTestsAttribute(Func<StalledTestMonitor?> monitor) => throw new NotImplementedException();

  public int Order => int.MinValue;

  internal static StalledTestMonitor? FromSettings(string? after, string? directory, string moduleName, int processId, TimeProvider clock) => throw new NotImplementedException();

  EventReceiverStage ITestStartEventReceiver.Stage => EventReceiverStage.Early;

  EventReceiverStage ITestEndEventReceiver.Stage => EventReceiverStage.Late;

  public ValueTask OnTestStart(TestContext context) => default;

  public ValueTask OnTestEnd(TestContext context) => default;
}

/// <summary>Not yet implemented (#2733).</summary>
#pragma warning disable S2325, CA1822 // A stub until #2733 is implemented.
internal sealed class StalledTestMonitor : IDisposable {
  public StalledTestMonitor(TimeSpan quietPeriod, TimeProvider clock, Action<string> report) => throw new NotImplementedException();

  public void Started(object test, string name) => throw new NotImplementedException();

  public void Ended(object test) => throw new NotImplementedException();

  public static TimeSpan? ParseQuietPeriod(string? value) => throw new NotImplementedException();

  public static Action<string> FileSink(string? directory, string moduleName, int processId) => throw new NotImplementedException();

  public void Dispose() => throw new NotImplementedException();
}
#pragma warning restore S2325, CA1822
