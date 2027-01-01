// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Whizbang.Core;

namespace Whizbang.Data.EFCore.Postgres;

/// <summary>
/// The context a lens reads through and owns: released once, and a release that fails is a warning rather than an
/// exception out of the owner's disposal (#3271).
/// </summary>
/// <remarks>
/// A request abandoned by its client is over, scope and all, while a read it started may still be going on. Releasing the
/// connection then fails, since its reader is still reading, and thrown out of the request scope's disposal it is logged as
/// an unhandled exception although nothing was lost: the read is only a read and its caller has left. An owner built
/// without a logger factory cannot report the failure, so it lets it out.
/// </remarks>
/// <param name="context">The context, disposed with its owner.</param>
/// <param name="owner">The lens type named in the warning.</param>
/// <docs>fundamentals/lenses/lens-query-factory#efcorelensqueryfactory</docs>
/// <tests>tests/Whizbang.Data.EFCore.Postgres.Tests/AbandonedLensReadTests.cs</tests>
internal sealed partial class OwnedLensContext(DbContext context, Type owner) : IDisposable, IAsyncDisposable {
  /// <summary>Where a failed release is reported; <see langword="null"/> when the owner has none.</summary>
  public ILoggerFactory? LoggerFactory { get; set; }

  /// <summary>Whether the owner was disposed, whether or not the release succeeded.</summary>
  public bool IsDisposed { get; private set; }

  /// <summary>Releases the context, the first time only.</summary>
  public void Dispose() {
    if (IsDisposed) {
      return;
    }
    IsDisposed = true;
    try {
      context.Dispose();
    } catch (Exception ex) when (LoggerFactory is not null) {
      _report(LoggerFactory, ex);
    }
  }

  /// <summary>Releases the context, the first time only.</summary>
  /// <returns>A task that completes when the context is released.</returns>
  public async ValueTask DisposeAsync() {
    if (IsDisposed) {
      return;
    }
    IsDisposed = true;
    try {
      await context.DisposeAsync().ConfigureAwait(false);
    } catch (Exception ex) when (LoggerFactory is not null) {
      _report(LoggerFactory, ex);
    }
  }

  private void _report(ILoggerFactory loggers, Exception exception) =>
    LogReleaseFailed(loggers.CreateLogger<OwnedLensContext>(), TypeNameFormatter.ForLog(owner), TypeNameFormatter.ForLog(context.GetType()), exception);

  [LoggerMessage(Level = LogLevel.Warning,
    Message = "{Owner} could not release its {DbContext} cleanly, most likely because a read on it was still going on when its "
      + "request ended. No data is affected")]
  private static partial void LogReleaseFailed(ILogger logger, string owner, string dbContext, Exception exception);
}
