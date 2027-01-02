// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

namespace Whizbang.Central.Integration.Tests;

/// <summary>The central-service client settings every fixture of these tests gives an enrolled service.</summary>
/// <remarks>
/// <para>
/// The client's limit on one call (<c>Whizbang:Central:Client:Timeout</c>) is a hang guard here, never the judge of an
/// outcome (#3402). These tests read the central service's answers, and on a loaded machine one read of the key database
/// can take longer than a service's limit would allow; a test whose read was slow still has an answer to judge. Every
/// call the tests make is answered by a central service in the same process, and two minutes is far past the slowest
/// read a loaded machine has shown (a little over five seconds, the limit these fixtures once set), so only a call that
/// never returns reaches it.
/// </para>
/// <para>
/// A service gives up on a slow call by design: the call reports the central service unavailable, and what made it (the
/// erasure follower's next poll, the message's next attempt) tries again (#2852). That is the behavior these tests
/// leave to the client's own tests.
/// </para>
/// </remarks>
internal static class CentralTestClient {
  /// <summary>The limit on one call to the central service, as configuration reads it: a hang guard.</summary>
  internal const string TIMEOUT = "00:02:00";
}
