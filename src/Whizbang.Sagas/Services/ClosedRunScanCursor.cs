// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Sagas.Services;

/// <summary>
/// Where the stranded-saga sweep's closed-run scan resumes (#2762): the last closed claim the previous pass read, or
/// <see langword="null"/> to start from the first. One per host, so each pass reads the next window.
/// </summary>
/// <docs>fundamentals/sagas/closing-the-books#reclaim-trigger-armed-once</docs>
/// <tests>tests/Whizbang.Sagas.Tests/Services/ClosedRunReclaimSweepTests.cs:Sweep_ReadsOneWindowPerPass_AndResumesWhereTheLastEndedAsync</tests>
internal sealed class ClosedRunScanCursor {
  private readonly Lock _lock = new();
  private string? _resumeAfter;

  /// <summary>The claim key the next window starts after.</summary>
  public string? ResumeAfter {
    get {
      lock (_lock) {
        return _resumeAfter;
      }
    }
    set {
      lock (_lock) {
        _resumeAfter = value;
      }
    }
  }
}
