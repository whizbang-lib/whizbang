// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.IO;
using TUnit.Assertions;
using TUnit.Assertions.Extensions;
using TUnit.Core;

namespace Whizbang.Core.Tests.SourceGuards;

/// <summary>
/// The shared reader every source guard scans through (#3384): it lists what a scan covers, never enters build output,
/// and reads each file from disk once.
/// </summary>
[Category("Core")]
public class SourceTreeTests {
  /// <summary>This file names the calls it looks for.</summary>
  private const string SELF = "tests/Whizbang.Core.Component.Tests/SourceGuards/SourceTreeTests.cs";

  private static async Task _withTreeAsync(Func<string, SourceTree, Task> test, params string[] files) {
    var root = Directory.CreateTempSubdirectory("source-tree-").FullName;
    try {
      foreach (var file in files) {
        var path = Path.Combine(root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        await File.WriteAllTextAsync(path, "text of " + file);
      }
      await test(root, new SourceTree(root));
    } finally {
      Directory.Delete(root, recursive: true);
    }
  }

  [Test]
  public async Task Read_ListsTheMatchingFilesInPathOrder_AndNeverEntersBuildOutputAsync() =>
    await _withTreeAsync(async (_, tree) => {
      var files = tree.Read("src", "*.cs");

      await Assert.That(files.Select(f => f.Path)).IsEquivalentTo(
        ["src/A/.whizbang/cache/G.cs", "src/A/One.cs", "src/A/binary/Two.cs", "src/B/Three.cs"],
        TUnit.Assertions.Enums.CollectionOrdering.Matching);
      await Assert.That(files[1].Name).IsEqualTo("One.cs");
      await Assert.That(files[1].Text).IsEqualTo("text of src/A/One.cs");
    }, "src/B/Three.cs", "src/A/One.cs", "src/A/One.csproj", "src/A/binary/Two.cs", "src/A/bin/Out.cs", "src/A/obj/Debug/Out.cs",
      "src/A/.whizbang/cache/G.cs", "tests/T.cs");

  [Test]
  public async Task Read_OfANestedDirectory_CoversThatDirectoryAloneAsync() =>
    await _withTreeAsync(
      async (_, tree) => await Assert.That(tree.Read("src/A", "*.cs").Select(f => f.Path)).IsEquivalentTo(["src/A/One.cs"]),
      "src/A/One.cs", "src/AB/Two.cs");

  [Test]
  public async Task Read_LeavesOutWhatTheScanDoesNotCoverAsync() =>
    await _withTreeAsync(async (_, tree) => {
      var files = tree.Read("src", "*.cs", path => !path.Contains("/Templates/", StringComparison.Ordinal));

      await Assert.That(files.Select(f => f.Path)).IsEquivalentTo(["src/A/One.cs"]);
    }, "src/A/One.cs", "src/A/Templates/Two.cs");

  /// <summary>A second scan gets the text the first one read, even after the file changed on disk: it was not read again.</summary>
  [Test]
  public async Task Read_ASecondTime_DoesNotReadTheFileAgainAsync() =>
    await _withTreeAsync(async (root, tree) => {
      var first = tree.Read("src", "*.cs");
      await File.WriteAllTextAsync(Path.Combine(root, "src/A/One.cs"), "changed");
      var second = tree.Read("src/A", "*.cs");

      await Assert.That(second[0]).IsSameReferenceAs(first[0]);
      await Assert.That(second[0].Text).IsEqualTo("text of src/A/One.cs");
    }, "src/A/One.cs");

  [Test]
  public async Task Read_OfADirectoryThatDoesNotExist_ThrowsAsync() =>
    await _withTreeAsync(async (_, tree) => {
      await Assert.That(() => tree.Read("src/Gone", "*.cs")).Throws<DirectoryNotFoundException>();
      await Assert.That(() => tree.Read("gone", "*.cs")).Throws<DirectoryNotFoundException>();
    }, "src/A/One.cs");

  [Test]
  [Arguments("")]
  [Arguments("one")]
  [Arguments("one\ntwo\n")]
  [Arguments("one\r\n\r\ntwo\rthree")]
  public async Task Lines_AreTheLinesFileReadAllLinesGivesAsync(string text) =>
    await _withTreeAsync(async (root, tree) => {
      var path = Path.Combine(root, "src/A/One.cs");
      await File.WriteAllTextAsync(path, text);

      await Assert.That(tree.Read("src", "*.cs")[0].Lines()).IsEquivalentTo(await File.ReadAllLinesAsync(path),
        TUnit.Assertions.Enums.CollectionOrdering.Matching);
    }, "src/A/One.cs");

  [Test]
  public async Task FindRepositoryRoot_OutsideARepository_ThrowsAsync() =>
    await Assert.That(() => SourceTree.FindRepositoryRoot(Path.GetPathRoot(AppContext.BaseDirectory)!))
      .Throws<InvalidOperationException>();

  /// <summary>A scan that walks the tree itself brings back the load the shared reader took away.</summary>
  [Test]
  public async Task NoTestInThisProject_WalksADirectoryTreeItselfAsync() {
    var files = SourceTree.Repository.Read("tests/Whizbang.Core.Component.Tests", "*.cs",
      path => !path.Contains("/.whizbang/", StringComparison.Ordinal) && path != SELF);
    string[] walks = ["SearchOption.AllDirectories", "RecurseSubdirectories"];

    await Assert.That(files.Count(f => f.Text.Contains("SourceTree.Repository.Read(", StringComparison.Ordinal))).IsGreaterThanOrEqualTo(20)
      .Because("a positive control: the scan reads this project's source guards");
    await Assert.That(files.Where(f => walks.Any(w => f.Text.Contains(w, StringComparison.Ordinal))).Select(f => f.Path)).IsEmpty()
      .Because("read the repository's files through SourceTree.Repository.Read, which reads each from disk once");
  }
}
