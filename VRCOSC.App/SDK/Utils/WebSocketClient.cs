// Copyright (c) VolcanicArts. Licensed under the GPL-3.0 License.
// See the LICENSE file in the repository root for full license text.

using System;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using VRCOSC.App.Utils;

namespace VRCOSC.App.SDK.Utils;

public class WebSocketClient
{
    private readonly Lock sync = new();
    private readonly Uri uri;
    private readonly int baseReconnectionDelayMilli;
    private readonly int maxReconnectAttempts;
    private CancellationTokenSource? tokenSource;
    private ClientWebSocket? webSocket;
    private Task? connectionTask;
    private Task? disconnectTask;
    private TaskCompletionSource? firstAttempt;
    private bool isConnected;
    private bool isDisposed;

    public Action? OnWsConnected;
    public Action? OnWsDisconnected;
    public Action<string>? OnWsMessage;

    public bool IsConnected
    {
        get
        {
            lock (sync) return isConnected && webSocket?.State == WebSocketState.Open;
        }
    }

    public WebSocketClient(string uri, int baseReconnectionDelayMilli, int maxReconnectAttempts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(uri);
        ArgumentOutOfRangeException.ThrowIfLessThan(baseReconnectionDelayMilli, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(maxReconnectAttempts);

        this.uri = new Uri(uri);
        this.baseReconnectionDelayMilli = baseReconnectionDelayMilli;
        this.maxReconnectAttempts = maxReconnectAttempts;
    }

    public Task ConnectAsync()
    {
        lock (sync)
        {
            ObjectDisposedException.ThrowIf(isDisposed, this);
            if (disconnectTask is not null) return connectAfterDisconnectAsync(disconnectTask);
            if (connectionTask is { IsCompleted: false }) return firstAttempt!.Task;

            var source = new CancellationTokenSource();
            var initialAttempt = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            tokenSource = source;
            firstAttempt = initialAttempt;
            connectionTask = Task.Run(() => runConnectionAsync(source, initialAttempt));
            return initialAttempt.Task;
        }
    }

    private async Task connectAfterDisconnectAsync(Task pendingDisconnect)
    {
        await pendingDisconnect;
        await ConnectAsync();
    }

    public Task DisconnectAsync()
    {
        TaskCompletionSource completion;
        Task runningConnection;

        lock (sync)
        {
            if (disconnectTask is not null) return disconnectTask;
            if (connectionTask is null) return Task.CompletedTask;

            completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            disconnectTask = completion.Task;
            runningConnection = connectionTask;
            var source = tokenSource;
            var socket = webSocket;
            source?.Cancel();
            socket?.Abort();
        }

        _ = finishDisconnectAsync(runningConnection, completion);
        return completion.Task;
    }

    private async Task finishDisconnectAsync(Task runningConnection, TaskCompletionSource completion)
    {
        try
        {
            await runningConnection;

            lock (sync)
            {
                tokenSource = null;
                webSocket = null;
                connectionTask = null;
                firstAttempt = null;
                isConnected = false;
                disconnectTask = null;
            }

            completion.TrySetResult();
        }
        catch (Exception e)
        {
            lock (sync)
            {
                tokenSource = null;
                webSocket = null;
                connectionTask = null;
                firstAttempt = null;
                isConnected = false;
                disconnectTask = null;
            }

            completion.TrySetException(e);
        }
    }

    public async Task SendAsync(string data)
    {
        ClientWebSocket socket;
        CancellationToken token;

        lock (sync)
        {
            if (!isConnected || webSocket?.State != WebSocketState.Open || tokenSource is null)
                throw new InvalidOperationException("WebSocket is not connected");

            socket = webSocket;
            token = tokenSource.Token;
        }

        var buffer = Encoding.UTF8.GetBytes(data);
        await socket.SendAsync(new ArraySegment<byte>(buffer), WebSocketMessageType.Text, true, token);
    }

    private async Task runConnectionAsync(CancellationTokenSource source, TaskCompletionSource initialAttempt)
    {
        var attempts = 0;

        try
        {
            while (!source.IsCancellationRequested)
            {
                using var socket = new ClientWebSocket();

                lock (sync)
                {
                    if (tokenSource != source) break;

                    webSocket = socket;
                }

                var connected = false;

                try
                {
                    await socket.ConnectAsync(uri, source.Token);

                    lock (sync)
                    {
                        if (tokenSource == source && !source.IsCancellationRequested)
                        {
                            isConnected = true;
                            connected = true;
                        }
                    }

                    initialAttempt.TrySetResult();
                    if (!connected) break;

                    attempts = 0;
                    OnWsConnected?.Invoke();
                    await receiveAsync(socket, source.Token);
                }
                catch (OperationCanceledException) when (source.IsCancellationRequested)
                {
                }
                catch (Exception e)
                {
                    if (!source.IsCancellationRequested)
                        Logger.Error(e, $"{nameof(WebSocketClient)} has experienced an error");
                }
                finally
                {
                    initialAttempt.TrySetResult();
                    bool notify;

                    lock (sync)
                    {
                        notify = tokenSource == source && ReferenceEquals(webSocket, socket) && isConnected;

                        if (tokenSource == source && ReferenceEquals(webSocket, socket))
                        {
                            isConnected = false;
                            webSocket = null;
                        }
                    }

                    if (notify) OnWsDisconnected?.Invoke();
                }

                if (source.IsCancellationRequested || attempts >= maxReconnectAttempts) break;

                var backoff = Math.Min((long)baseReconnectionDelayMilli << int.Min(attempts, 30), int.MaxValue);
                // Randomly jitter the backoff so all users don't try to reconnect at the same time
                var delay = (int)Math.Clamp(backoff * (0.8 + Random.Shared.NextDouble() * 0.4), 1, int.MaxValue);
                attempts++;
                await Task.Delay(delay, source.Token);
            }
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested)
        {
        }
        finally
        {
            initialAttempt.TrySetResult();

            lock (sync)
            {
                if (tokenSource == source)
                {
                    tokenSource = null;
                }
            }

            source.Dispose();
        }
    }

    private async Task receiveAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[1024 * 4];

        while (socket.State == WebSocketState.Open && !token.IsCancellationRequested)
        {
            using var message = new MemoryStream();
            WebSocketReceiveResult result;

            do
            {
                result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
                if (result.MessageType == WebSocketMessageType.Close) return;

                message.Write(buffer, 0, result.Count);
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Text)
                OnWsMessage?.Invoke(Encoding.UTF8.GetString(message.ToArray()));
        }
    }
}
