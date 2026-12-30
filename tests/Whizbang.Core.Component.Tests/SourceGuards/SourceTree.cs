// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Collections.Concurrent;
using System.IO;
using System.IO.Enumeration;

namespace Whizbang.Core.Tests.SourceGuards;

/// <summary>
/// The repository's files, read from disk once per test run and shared by every test that scans them (#3384). The scans
/// run in parallel, and each used to walk and read the whole tree itself: on a cold disk cache the same few thousand
/// files were read more than twenty times at once, and the tests ran into their timeout.
/// </summary>
/// <remarks>
/// A top-level directory is walked on its first use, and a file is read when the first scan that covers it asks for it.
/// Build output (<c>bin</c> and <c>obj</c>) is never entered. The generator cache (<c>.whizbang</c>) is listed, because
/// some scans cover it: a scan leaves out what it does not cover through the filter it passes.
/// </remarks>
internal sealed class SourceTree(string root) {
  private const int PARALLEL_READS = 8;

  private readonly ConcurrentDictionary<string, Lazy<SourceFile[]>> _directories = new(StringComparer.Ordinal);

  /// <summary>The tree of the repository the test binary was built in.</summary>
  public static SourceTree Repository { get; } = new(FindRepositoryRoot(AppContext.BaseDirectory));

  /// <summary>
  /// The files under <paramref name="directory"/> whose name matches <paramref name="pattern"/>, in path order, with
  /// their text read.
  /// </summary>
  /// <param name="directory">A directory relative to the root, with '/' separators ("src", "src/Whizbang.Core/Workers").</param>
  /// <param name="pattern">A file name pattern ("*.cs").</param>
  /// <param name="covers">Whether the scan covers a file, by its relative path; every matching file when left out.</param>
  /// <returns>The files; a directory that does not exist or holds no file throws, so a scan never passes on nothing.</returns>
  public IReadOnlyList<SourceFile> Read(string directory, string pattern, Func<string, bool>? covers = null) {
    var top = directory.Split('/')[0];
    var under = _directories.GetOrAdd(top, t => new Lazy<SourceFile[]>(() => _walk(t))).Value
      .Where(f => f.Path.StartsWith(directory + "/", StringComparison.Ordinal))
      .ToList();
    if (under.Count == 0) {
      throw new DirectoryNotFoundException($"No file was found under {directory} in {root}.");
    }
    var files = under
      .Where(f => FileSystemName.MatchesSimpleExpression(pattern, f.Name, ignoreCase: false) && covers?.Invoke(f.Path) != false)
      .ToList();
    Parallel.ForEach(files, new ParallelOptions { MaxDegreeOfParallelism = PARALLEL_READS }, f => _ = f.Text);
    return files;
  }

  /// <summary>The closest directory at or above <paramref name="start"/> that holds the solution file.</summary>
  public static string FindRepositoryRoot(string start) {
    for (var directory = new DirectoryInfo(start); directory is not null; directory = directory.Parent) {
      if (File.Exists(Path.Combine(directory.FullName, "Whizbang.slnx"))) {
        return directory.FullName;
      }
    }
    throw new InvalidOperationException($"Whizbang.slnx was not found above {start}.");
  }

  private SourceFile[] _walk(string top) {
    var files = new List<SourceFile>();
    var pending = new Stack<DirectoryInfo>([new DirectoryInfo(Path.Combine(root, top))]);
    while (pending.TryPop(out var directory)) {
      foreach (var entry in directory.EnumerateFileSystemInfos()) {
        if (entry is not DirectoryInfo child) {
          files.Add(new SourceFile(Path.GetRelativePath(root, entry.FullName).Replace('\\', '/'), entry.FullName));
        } else if (child.Name is not ("bin" or "obj")) {
          pending.Push(child);
        }
      }
    }
    return [.. files.OrderBy(f => f.Path, StringComparer.Ordinal)];
  }
}

/// <summary>One file of a <see cref="SourceTree"/>.</summary>
/// <param name="path">The path relative to the tree's root, with '/' separators.</param>
/// <param name="fullPath">Where the file is on disk.</param>
internal sealed class SourceFile(string path, string fullPath) {
  private readonly Lazy<string> _text = new(() => File.ReadAllText(fullPath));

  /// <summary>The path relative to the repository root, with '/' separators.</summary>
  public string Path { get; } = path;

  /// <summary>The file's name.</summary>
  public string Name => Path[(Path.LastIndexOf('/') + 1)..];

  /// <summary>The file's text, read from disk the first time it is asked for.</summary>
  public string Text => _text.Value;

  /// <summary>The file's lines, split as <see cref="File.ReadAllLines(string)"/> splits them.</summary>
  public List<string> Lines() {
    var lines = new List<string>();
    using var reader = new StringReader(Text);
    while (reader.ReadLine() is { } line) {
      lines.Add(line);
    }
    return lines;
  }
}
