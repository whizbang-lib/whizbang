// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Whizbang.Testing.Tests.Containers;

/// <summary>
/// A stand-in Docker daemon on a loopback port that never answers: every request it receives is held open until the
/// client gives up on it and hangs up. A start against it fails only by its Docker client's own request timeout, so
/// which timeout that client has is what the start's outcome shows, with no load and no clock to race.
/// </summary>
internal sealed class HoldingDockerDaemon : IAsyncDisposable {
  private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
  private readonly CancellationTokenSource _stopping = new();
  private readonly TaskCompletionSource<string> _hungUpOn = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly Task _accepting;

  internal HoldingDockerDaemon() {
    _listener.Start();
    Endpoint = new Uri($"tcp://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}");
    _accepting = _acceptAsync();
  }

  /// <summary>Where the daemon listens, as a Docker endpoint.</summary>
  internal Uri Endpoint { get; }

  /// <summary>Completes with the request line of the first request whose client hung up on it.</summary>
  internal Task<string> HungUpOn => _hungUpOn.Task;

  private async Task _acceptAsync() {
    while (!_stopping.IsCancellationRequested) {
      TcpClient client;
      try {
        client = await _listener.AcceptTcpClientAsync(_stopping.Token);
      } catch (OperationCanceledException) {
        return;
      }
      _ = _holdAsync(client);
    }
  }

  /// <summary>Reads the request and then waits, answering nothing, until the client closes the connection.</summary>
  private async Task _holdAsync(TcpClient client) {
    using (client) {
      var stream = client.GetStream();
      var received = new StringBuilder();
      var buffer = new byte[4096];
      try {
        while (true) {
          var read = await stream.ReadAsync(buffer, _stopping.Token);
          if (read == 0) {
            break;
          }
          received.Append(Encoding.ASCII.GetString(buffer, 0, read));
        }
      } catch (Exception e) when (e is IOException or OperationCanceledException or SocketException) {
        // The client reset the connection, or the daemon is stopping: either way the request was not answered.
      }
      var text = received.ToString();
      if (!_stopping.IsCancellationRequested && text.Length > 0) {
        _ = _hungUpOn.TrySetResult(text.Split("\r\n")[0]);
      }
    }
  }

  public async ValueTask DisposeAsync() {
    await _stopping.CancelAsync();
    _listener.Stop();
    await _accepting;
    _stopping.Dispose();
  }
}
