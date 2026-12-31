// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Whizbang.CLI.Contracts;

namespace Whizbang.CLI.Tests.Contracts;

/// <summary>Runs <c>whizbang contracts</c> with a build, a terminal and a released-locks check that answer what a test says.</summary>
internal static class ContractsCommandRunner {
  /// <summary>What a build says about a message that changed under its lock.</summary>
  public const string CHANGED = "/app/Cart.cs(4,15): error WHIZ210: 'Cart' changed since version 2 of message 'Shop.Cart' was locked: added 'Coupon' (string). [/app/App.csproj]";

  /// <summary>Runs the command, and returns what it did and said.</summary>
  public static async Task<(int Exit, string Output, string Error, List<string> Builds, List<string> Asked, string Checked)> RunAsync(
      string[] args, BuildResult[] results, string[]? answers = null, string folder = "/work", string[]? released = null) {
    await using var output = new StringWriter();
    await using var error = new StringWriter();
    var builds = new List<string>();
    var asked = new List<string>();
    var checkedWith = "";
    Func<string, Task<string?>>? ask = answers is null ? null : question => {
      asked.Add(question);
      return Task.FromResult<string?>(answers[asked.Count - 1]);
    };
    var exit = await ContractsCommand.RunAsync(args, output, error, new ContractsEnvironment((arguments, _) => {
      builds.Add(string.Join(" ", arguments));
      return Task.FromResult(results[builds.Count - 1]);
    }, ask, folder, (around, branch, since, _) => {
      checkedWith = $"{around} {branch} {since}";
      return Task.FromResult<IReadOnlyList<string>>(released ?? []);
    }), CancellationToken.None);
    return (exit, output.ToString(), error.ToString(), builds, asked, checkedWith);
  }
}
