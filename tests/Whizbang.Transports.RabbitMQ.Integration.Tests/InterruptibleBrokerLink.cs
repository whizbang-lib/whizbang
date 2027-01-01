// Copyright (c) whizbang-lib contributors.
// SPDX-License-Identifier: MIT

using System.Net;
using System.Net.Sockets;

namespace Whizbang.Transports.RabbitMQ.Integration.Tests;

/// <summary>
/// A TCP link between a client and the broker that a test can cut at an exact point. After <see cref="LoseAnswers"/> the
/// broker still receives what the client sends, but nothing the broker answers reaches the client; <see cref="Cut"/> then
/// ends the connection. A publish made in between is in flight for certain, with no timing involved.
/// </summary>
internal sealed class InterruptibleBrokerLink : IAsyncDisposable {
  private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
  private readonly CancellationTokenSource _stop = new();
  private readonly TaskCompletionSource _sentWhileAnswersAreLost = new(TaskCreationOptions.RunContinuationsAsynchronously);
  private readonly List<TcpClient> _sockets = [];
  private readonly Uri _broker;
  private readonly Task _accepting;
  private volatile bool _answersLost;

  internal InterruptibleBrokerLink(Uri broker) {
    _broker = broker;
    _listener.Start();
    ConnectionString = new UriBuilder(broker) { Host = "localhost", Port = ((IPEndPoint)_listener.LocalEndpoint).Port }.Uri;
    _accepting = _acceptAsync();
  }

  /// <summary>The broker's connection string through this link.</summary>
  internal Uri ConnectionString { get; }

  /// <summary>Completes once the client has sent the broker something after <see cref="LoseAnswers"/>.</summary>
  internal Task SentWhileAnswersAreLost => _sentWhileAnswersAreLost.Task;

  /// <summary>From here on, what the broker answers is dropped.</summary>
  internal void LoseAnswers() => _answersLost = true;

  /// <summary>Ends every connection made through the link.</summary>
  internal void Cut() {
    lock (_sockets) {
      _sockets.ForEach(socket => socket.Close());
    }
  }

  public async ValueTask DisposeAsync() {
    await _stop.CancelAsync();
    _listener.Stop();
    Cut();
    await _accepting;
    _stop.Dispose();
  }

  private async Task _acceptAsync() {
    var pumps = new List<Task>();
    try {
      while (true) {
        var client = await _listener.AcceptTcpClientAsync(_stop.Token);
        var broker = new TcpClient();
        lock (_sockets) {
          _sockets.AddRange([client, broker]);
        }
        await broker.ConnectAsync(_broker.Host, _broker.Port, _stop.Token);
        pumps.Add(_pumpAsync(client.GetStream(), broker.GetStream(), answers: false));
        pumps.Add(_pumpAsync(broker.GetStream(), client.GetStream(), answers: true));
      }
    } catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException) {
      // The link was disposed.
    }
    await Task.WhenAll(pumps);
  }

  private async Task _pumpAsync(NetworkStream from, NetworkStream to, bool answers) {
    var buffer = new byte[16 * 1024];
    try {
      int read;
      while ((read = await from.ReadAsync(buffer, _stop.Token)) > 0) {
        var lost = _answersLost;
        if (answers && lost) {
          continue;
        }
        await to.WriteAsync(buffer.AsMemory(0, read), _stop.Token);
        if (lost) {
          _sentWhileAnswersAreLost.TrySetResult();
        }
      }
    } catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException) {
      // One side of the link closed, or the link was cut.
    }
  }
}
