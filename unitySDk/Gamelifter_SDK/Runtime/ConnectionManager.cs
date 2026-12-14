using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace GameLifter.SDK
{
    /// <summary>
    /// Manages the WebSocket server endpoint and client connections.
    /// Uses a lightweight RFC 6455 WebSocket implementation over TcpListener for broad compatibility
    /// across Unity platforms and Mono/.NET runtimes without requiring external dependencies or Windows Http.sys ACLs.
    /// Maintains isolated per-client authentication state (ClientSession), enforces an authentication deadline,
    /// and dispatches incoming requests and Unity logs onto the Unity main thread for safe Unity API access.
    /// </summary>
    public class ConnectionManager : IDisposable
    {
        private const string WebSocketGuid = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";
        private const int MaxPayloadBytes = 1024 * 1024; // 1 MB sanity guard

        private readonly SDKSettings _settings;
        private readonly MessageHandler _messageHandler;
        private readonly ConcurrentQueue<QueuedRequest> _mainThreadQueue = new ConcurrentQueue<QueuedRequest>();
        private readonly ConcurrentQueue<QueuedLog> _logQueue = new ConcurrentQueue<QueuedLog>();
        private readonly List<ActiveClientConnection> _connectedClients = new List<ActiveClientConnection>();
        private readonly object _clientsLock = new object();
        private readonly int _mainThreadId;

        private TcpListener _listener;
        private CancellationTokenSource _cts;
        private volatile bool _isRunning;

        public bool IsRunning
        {
            get { return _isRunning; }
        }

        private class ActiveClientConnection
        {
            public TcpClient Client;
            public NetworkStream Stream;
            public ClientSession Session;
            public DateTime ConnectedAtUtc;
            public volatile bool HandshakeCompleted;
            public volatile bool TimeoutClosed;
            public volatile bool IsClosing;
            public readonly SemaphoreSlim WriteLock = new SemaphoreSlim(1, 1);
        }

        private class QueuedRequest
        {
            public string RawMessage;
            public ClientSession Session;
            public TaskCompletionSource<string> ResponseSource;
        }

        private struct QueuedLog
        {
            public bool IsError;
            public string Message;
        }

        public ConnectionManager(SDKSettings settings, MessageHandler messageHandler)
        {
            if (settings == null) throw new ArgumentNullException("settings");
            if (messageHandler == null) throw new ArgumentNullException("messageHandler");

            _settings = settings;
            _messageHandler = messageHandler;
            _mainThreadId = Thread.CurrentThread.ManagedThreadId;
        }

        /// <summary>
        /// Starts the WebSocket server listener on the configured host and port.
        /// Validates settings (including ensuring AuthToken is configured) before opening the socket.
        /// </summary>
        public void StartServer()
        {
            if (_isRunning)
            {
                LogDebug("Server is already running on " + _settings.GetWebSocketUrl());
                return;
            }

            _settings.Validate();

            IPAddress bindAddress;
            if (string.IsNullOrWhiteSpace(_settings.Host) ||
                _settings.Host.Trim().Equals("localhost", StringComparison.OrdinalIgnoreCase))
            {
                bindAddress = IPAddress.Loopback;
            }
            else if (!IPAddress.TryParse(_settings.Host.Trim(), out bindAddress))
            {
                throw new ArgumentException("Invalid Host IP address: " + _settings.Host);
            }

            _cts = new CancellationTokenSource();
            _listener = new TcpListener(bindAddress, _settings.Port);
            _listener.Start();
            _isRunning = true;

            LogDebug("WebSocket server started on " + _settings.GetWebSocketUrl());

            CancellationToken token = _cts.Token;
            Task.Run(() => AcceptClientsLoopAsync(token));
        }

        /// <summary>
        /// Stops the WebSocket server and closes all active client connections.
        /// </summary>
        public void StopServer()
        {
            if (!_isRunning)
            {
                FlushLogsOnMainThread();
                return;
            }

            _isRunning = false;

            try
            {
                if (_cts != null)
                {
                    _cts.Cancel();
                    _cts.Dispose();
                    _cts = null;
                }
            }
            catch (Exception) { }

            try
            {
                if (_listener != null)
                {
                    _listener.Stop();
                    _listener = null;
                }
            }
            catch (Exception) { }

            lock (_clientsLock)
            {
                foreach (ActiveClientConnection conn in _connectedClients)
                {
                    conn.IsClosing = true;
                    lock (conn.Session.LogSubscriptionLock)
                    {
                        conn.Session.IsLogSubscribed = false;
                        conn.Session.IsLogSendInFlight = false;
                        conn.Session.LogSubscriptionGeneration++;
                    }
                    try { conn.Client.Close(); } catch (Exception) { }
                }
                _connectedClients.Clear();
            }

            // Cancel any pending queued requests so waiting tasks exit cleanly
            QueuedRequest pending;
            while (_mainThreadQueue.TryDequeue(out pending))
            {
                pending.ResponseSource.TrySetCanceled();
            }

            LogDebug("WebSocket server stopped.");
            FlushLogsOnMainThread();
        }

        /// <summary>
        /// Processes queued logs, enforces per-client authentication timeouts, and executes client messages on the Unity main thread.
        /// Should be called once per frame from a MonoBehaviour.Update() loop.
        /// </summary>
        public void ProcessMainThreadQueue()
        {
            FlushLogsOnMainThread();
            EnforceAuthenticationTimeouts();

            QueuedRequest item;
            while (_mainThreadQueue.TryDequeue(out item))
            {
                if (item.ResponseSource.Task.IsCompleted)
                {
                    continue;
                }

                try
                {
                    string jsonResponse = _messageHandler.ProcessRawMessage(item.RawMessage, item.Session);
                    item.ResponseSource.TrySetResult(jsonResponse);
                }
                catch (Exception ex)
                {
                    string fallbackError = MessageHandler.CreateErrorResponseJson(
                        "", "Unhandled main-thread error: " + ex.Message);
                    item.ResponseSource.TrySetResult(fallbackError);
                }
            }

            FlushLogsOnMainThread();
            PumpSubscribedLogsOnMainThread();
        }

        private void PumpSubscribedLogsOnMainThread()
        {
            if (!_isRunning)
            {
                return;
            }

            List<ActiveClientConnection> candidates = null;
            lock (_clientsLock)
            {
                for (int i = 0; i < _connectedClients.Count; i++)
                {
                    ActiveClientConnection conn = _connectedClients[i];
                    if (conn != null &&
                        !conn.IsClosing &&
                        conn.HandshakeCompleted &&
                        conn.Session.IsAuthenticated &&
                        conn.Session.IsLogSubscribed &&
                        !conn.Session.IsLogSendInFlight)
                    {
                        if (candidates == null)
                        {
                            candidates = new List<ActiveClientConnection>();
                        }
                        candidates.Add(conn);
                    }
                }
            }

            if (candidates == null)
            {
                return;
            }

            CancellationToken token = _cts != null ? _cts.Token : CancellationToken.None;
            for (int i = 0; i < candidates.Count; i++)
            {
                ActiveClientConnection conn = candidates[i];
                string eventJson = null;
                long batchLastSequence = 0;
                long expectedGeneration = 0;

                lock (conn.Session.LogSubscriptionLock)
                {
                    if (conn.IsClosing || !conn.Session.IsLogSubscribed || conn.Session.IsLogSendInFlight)
                    {
                        continue;
                    }

                    eventJson = _messageHandler.TryBuildLogPushEventJson(conn.Session, out batchLastSequence);
                    if (string.IsNullOrEmpty(eventJson))
                    {
                        continue;
                    }

                    // Capture the current subscription generation and mark in-flight before dispatching.
                    // Delivery is best-effort while connected: a successful stream write confirms writing
                    // to the OS TCP send buffer (not application-level receipt). Clients recover missed
                    // entries after reconnect via logs.get(afterSequence), within the 500-entry buffer limit.
                    expectedGeneration = conn.Session.LogSubscriptionGeneration;
                    conn.Session.IsLogSendInFlight = true;
                }

                ActiveClientConnection target = conn;
                string payloadJson = eventJson;
                long targetSeq = batchLastSequence;
                long targetGen = expectedGeneration;
                Task.Run(() => SendLogBatchAsync(target, payloadJson, targetSeq, targetGen, token));
            }
        }

        /// <summary>
        /// Asynchronously writes a serialized <c>logs</c> push batch under the per-connection write lock.
        /// Best-effort while connected: advancing <see cref="ClientSession.LastSentLogSequence"/> occurs
        /// only after writing to the OS TCP send buffer succeeds AND only if the subscription generation
        /// matches <paramref name="expectedGeneration"/> (preventing stale sends from overwriting a rewound cursor).
        /// Reconnects recover missed logs via <c>logs.get</c> subject to the 500-entry ring buffer capacity.
        /// </summary>
        private async Task SendLogBatchAsync(
            ActiveClientConnection connection,
            string eventJson,
            long batchLastSequence,
            long expectedGeneration,
            CancellationToken token)
        {
            try
            {
                if (connection.IsClosing || !_isRunning || token.IsCancellationRequested)
                {
                    return;
                }

                byte[] payloadBytes = Encoding.UTF8.GetBytes(eventJson);
                bool sent = await SendWebSocketFrameLockedAsync(connection, 0x1, payloadBytes, token).ConfigureAwait(false);
                if (sent)
                {
                    lock (connection.Session.LogSubscriptionLock)
                    {
                        if (connection.Session.IsLogSubscribed &&
                            connection.Session.LogSubscriptionGeneration == expectedGeneration &&
                            batchLastSequence > connection.Session.LastSentLogSequence)
                        {
                            connection.Session.LastSentLogSequence = batchLastSequence;
                        }
                    }
                }
            }
            catch (Exception)
            {
                // Delivery failed or client disconnected: do not advance LastSentLogSequence
                // and do not log via Debug.Log to avoid recursive logging loops.
            }
            finally
            {
                lock (connection.Session.LogSubscriptionLock)
                {
                    connection.Session.IsLogSendInFlight = false;
                }
            }
        }

        private void EnforceAuthenticationTimeouts()
        {
            if (!_isRunning)
            {
                return;
            }

            DateTime now = DateTime.UtcNow;
            double timeoutSec = Math.Max(0.1, _settings.AuthTimeoutSeconds);
            List<ActiveClientConnection> expired = null;

            lock (_clientsLock)
            {
                for (int i = 0; i < _connectedClients.Count; i++)
                {
                    ActiveClientConnection conn = _connectedClients[i];
                    if (conn.HandshakeCompleted && !conn.Session.IsAuthenticated && !conn.TimeoutClosed)
                    {
                        if ((now - conn.ConnectedAtUtc).TotalSeconds >= timeoutSec)
                        {
                            conn.TimeoutClosed = true;
                            if (expired == null)
                            {
                                expired = new List<ActiveClientConnection>();
                            }
                            expired.Add(conn);
                        }
                    }
                }
            }

            if (expired != null)
            {
                foreach (ActiveClientConnection conn in expired)
                {
                    LogDebug("Client failed to authenticate within timeout (" + _settings.AuthTimeoutSeconds + "s). Closing connection.");
                    ActiveClientConnection target = conn;
                    ThreadPool.QueueUserWorkItem(_ =>
                    {
                        try
                        {
                            if (target.Stream != null)
                            {
                                SendCloseFrameWithCodeAsync(target, 1008, "Authentication timeout exceeded.", CancellationToken.None).GetAwaiter().GetResult();
                            }
                        }
                        catch (Exception) { }
                        try
                        {
                            target.Client.Close();
                        }
                        catch (Exception) { }
                    });
                }
            }
        }

        private void FlushLogsOnMainThread()
        {
            if (Thread.CurrentThread.ManagedThreadId != _mainThreadId)
            {
                return;
            }

            QueuedLog logItem;
            while (_logQueue.TryDequeue(out logItem))
            {
                if (logItem.IsError)
                {
                    Debug.LogError("[GameLifterSDK] " + logItem.Message);
                }
                else if (_settings.EnableDebugLogs)
                {
                    Debug.Log("[GameLifterSDK] " + logItem.Message);
                }
            }
        }

        private async Task AcceptClientsLoopAsync(CancellationToken token)
        {
            while (!token.IsCancellationRequested && _isRunning)
            {
                TcpClient client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync().ConfigureAwait(false);
                    ActiveClientConnection connection = new ActiveClientConnection
                    {
                        Client = client,
                        Session = new ClientSession { IsAuthenticated = false },
                        ConnectedAtUtc = DateTime.UtcNow,
                        HandshakeCompleted = false,
                        TimeoutClosed = false
                    };
                    lock (_clientsLock)
                    {
                        _connectedClients.Add(connection);
                    }
                    LogDebug("Client connected from " + client.Client.RemoteEndPoint);
                    Task ignoredTask = Task.Run(() => HandleClientAsync(connection, token));
                }
                catch (ObjectDisposedException)
                {
                    break;
                }
                catch (SocketException)
                {
                    if (!_isRunning || token.IsCancellationRequested)
                    {
                        break;
                    }
                }
                catch (Exception ex)
                {
                    if (_isRunning && !token.IsCancellationRequested)
                    {
                        LogError("Error accepting client connection: " + ex.Message);
                    }
                }
            }
        }

        private async Task HandleClientAsync(ActiveClientConnection connection, CancellationToken token)
        {
            TcpClient client = connection.Client;
            ClientSession session = connection.Session;

            try
            {
                using (client)
                using (NetworkStream stream = client.GetStream())
                {
                    connection.Stream = stream;
                    bool handshakeComplete = await PerformWebSocketHandshakeAsync(stream, token).ConfigureAwait(false);
                    if (!handshakeComplete)
                    {
                        return;
                    }

                    connection.ConnectedAtUtc = DateTime.UtcNow;
                    connection.HandshakeCompleted = true;

                    MemoryStream fragmentedBuffer = null;
                    int fragmentedOpcode = 0;

                    while (!token.IsCancellationRequested && _isRunning && client.Connected)
                    {
                        WebSocketFrame frame = await ReadWebSocketFrameAsync(stream, token).ConfigureAwait(false);
                        if (frame == null)
                        {
                            break;
                        }

                        // Control frames (Close=0x8, Ping=0x9, Pong=0xA) may arrive at any time, cannot be fragmented
                        if ((frame.Opcode & 0x8) != 0)
                        {
                            if (!frame.IsFin)
                            {
                                // RFC 6455 Section 5.5: Control frames MUST NOT be fragmented (Close 1002 Protocol Error)
                                await SendCloseFrameWithCodeAsync(connection, 1002, "Control frames must not be fragmented.", token).ConfigureAwait(false);
                                break;
                            }

                            if (frame.Opcode == 0x8) // Close frame
                            {
                                await SendWebSocketFrameLockedAsync(connection, 0x8, new byte[0], token).ConfigureAwait(false);
                                break;
                            }
                            else if (frame.Opcode == 0x9) // Ping control frame -> reply with Pong control frame (0xA)
                            {
                                await SendWebSocketFrameLockedAsync(connection, 0xA, frame.Payload, token).ConfigureAwait(false);
                            }
                            continue;
                        }

                        // Data frames & Fragmentation Reassembly (RFC 6455 Section 5.4)
                        if (frame.Opcode == 0x0) // Continuation frame
                        {
                            if (fragmentedBuffer == null)
                            {
                                // Unexpected continuation frame without an initial FIN=0 data frame (Close 1002 Protocol Error)
                                await SendCloseFrameWithCodeAsync(connection, 1002, "Unexpected continuation frame.", token).ConfigureAwait(false);
                                break;
                            }

                            if (fragmentedBuffer.Length + frame.Payload.Length > MaxPayloadBytes)
                            {
                                await SendCloseFrameWithCodeAsync(connection, 1009, "Fragmented message exceeds maximum size.", token).ConfigureAwait(false);
                                break;
                            }

                            fragmentedBuffer.Write(frame.Payload, 0, frame.Payload.Length);

                            if (frame.IsFin)
                            {
                                byte[] completePayload = fragmentedBuffer.ToArray();
                                int completedOpcode = fragmentedOpcode;
                                fragmentedBuffer.Dispose();
                                fragmentedBuffer = null;
                                fragmentedOpcode = 0;

                                if (completedOpcode == 0x1)
                                {
                                    bool keepAlive = await ProcessTextPayloadAsync(connection, completePayload, session, token).ConfigureAwait(false);
                                    if (!keepAlive)
                                    {
                                        break;
                                    }
                                }
                            }
                        }
                        else if (frame.Opcode == 0x1 || frame.Opcode == 0x2)
                        {
                            if (fragmentedBuffer != null)
                            {
                                // New data frame started before previous fragmented message finished (Close 1002 Protocol Error)
                                fragmentedBuffer.Dispose();
                                fragmentedBuffer = null;
                                await SendCloseFrameWithCodeAsync(connection, 1002, "Interleaved data frame during fragmentation.", token).ConfigureAwait(false);
                                break;
                            }

                            if (!frame.IsFin)
                            {
                                fragmentedOpcode = frame.Opcode;
                                fragmentedBuffer = new MemoryStream();
                                fragmentedBuffer.Write(frame.Payload, 0, frame.Payload.Length);
                            }
                            else if (frame.Opcode == 0x1) // Unfragmented text frame
                            {
                                bool keepAlive = await ProcessTextPayloadAsync(connection, frame.Payload, session, token).ConfigureAwait(false);
                                if (!keepAlive)
                                {
                                    break;
                                }
                            }
                        }
                        else
                        {
                            await SendCloseFrameWithCodeAsync(connection, 1003, "Unsupported WebSocket opcode.", token).ConfigureAwait(false);
                            break;
                        }
                    }

                    if (fragmentedBuffer != null)
                    {
                        fragmentedBuffer.Dispose();
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Normal shutdown
            }
            catch (IOException)
            {
                // Client disconnected abruptly or closed by authentication timeout
            }
            catch (ObjectDisposedException)
            {
                // Socket closed by authentication timeout or shutdown
            }
            catch (Exception ex)
            {
                if (_isRunning && !token.IsCancellationRequested)
                {
                    LogError("Client communication error: " + ex.Message);
                }
            }
            finally
            {
                connection.IsClosing = true;
                session.IsAuthenticated = false;
                session.SessionId = null;
                lock (session.LogSubscriptionLock)
                {
                    session.IsLogSubscribed = false;
                    session.IsLogSendInFlight = false;
                    session.LogSubscriptionGeneration++;
                }
                connection.Stream = null;
                connection.HandshakeCompleted = false;

                lock (_clientsLock)
                {
                    _connectedClients.Remove(connection);
                }

                try
                {
                    if (connection.WriteLock.Wait(500))
                    {
                        connection.WriteLock.Release();
                    }
                    connection.WriteLock.Dispose();
                }
                catch (Exception) { }

                LogDebug("Client disconnected.");
            }
        }

        private async Task<bool> ProcessTextPayloadAsync(
            ActiveClientConnection connection,
            byte[] payload,
            ClientSession session,
            CancellationToken token)
        {
            string messageText = Encoding.UTF8.GetString(payload);
            // Redact any token value before logging so secrets never appear in logs
            LogDebug("Received request: " + MessageHandler.SanitizeMessageForLogging(messageText));

            string responseJson = await DispatchToMainThreadAsync(messageText, session, token).ConfigureAwait(false);
            LogDebug("Sending response: " + responseJson);

            byte[] responseBytes = Encoding.UTF8.GetBytes(responseJson);
            await SendWebSocketFrameLockedAsync(connection, 0x1, responseBytes, token).ConfigureAwait(false);

            // If an explicit authentication attempt failed, send a WebSocket close frame (1008 Policy Violation) and terminate the connection
            if (session.ShouldCloseConnection)
            {
                LogDebug("Closing client connection due to authentication failure.");
                try
                {
                    await SendCloseFrameWithCodeAsync(connection, 1008, session.CloseReason ?? "Authentication failed", token).ConfigureAwait(false);
                }
                catch (Exception) { }
                return false;
            }

            return true;
        }

        private async Task<string> DispatchToMainThreadAsync(string rawMessage, ClientSession session, CancellationToken token)
        {
            if (!_isRunning || token.IsCancellationRequested)
            {
                throw new OperationCanceledException(token);
            }

            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            using (token.Register(() => tcs.TrySetCanceled()))
            {
                var queued = new QueuedRequest
                {
                    RawMessage = rawMessage,
                    Session = session,
                    ResponseSource = tcs
                };

                _mainThreadQueue.Enqueue(queued);

                // Check again in case StopServer ran right as we enqueued
                if (!_isRunning || token.IsCancellationRequested)
                {
                    tcs.TrySetCanceled();
                }

                return await tcs.Task.ConfigureAwait(false);
            }
        }

        private async Task<bool> PerformWebSocketHandshakeAsync(NetworkStream stream, CancellationToken token)
        {
            byte[] buffer = new byte[4096];
            int totalRead = 0;
            string headerText = string.Empty;

            while (totalRead < buffer.Length)
            {
                int bytesRead = await stream.ReadAsync(buffer, totalRead, buffer.Length - totalRead, token).ConfigureAwait(false);
                if (bytesRead <= 0)
                {
                    return false;
                }
                totalRead += bytesRead;
                headerText = Encoding.ASCII.GetString(buffer, 0, totalRead);
                if (headerText.Contains("\r\n\r\n"))
                {
                    break;
                }
            }

            string[] lines = headerText.Split(new[] { "\r\n" }, StringSplitOptions.None);
            if (lines.Length == 0 || string.IsNullOrWhiteSpace(lines[0]))
            {
                return false;
            }

            // Validate HTTP request line and WebSocket path against SDKSettings.Path
            string[] requestParts = lines[0].Trim().Split(' ');
            if (requestParts.Length < 2 || !string.Equals(requestParts[0], "GET", StringComparison.OrdinalIgnoreCase))
            {
                byte[] badMethod = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(badMethod, 0, badMethod.Length, token).ConfigureAwait(false);
                return false;
            }

            string rawRequestTarget = requestParts[1];
            int queryIndex = rawRequestTarget.IndexOf('?');
            string requestedPath = queryIndex >= 0 ? rawRequestTarget.Substring(0, queryIndex) : rawRequestTarget;
            if (string.IsNullOrWhiteSpace(requestedPath))
            {
                requestedPath = "/";
            }
            else if (requestedPath.Length > 1 && requestedPath.EndsWith("/"))
            {
                requestedPath = requestedPath.TrimEnd('/');
            }

            string expectedPath = _settings.GetNormalizedPath();
            if (!string.Equals(requestedPath, expectedPath, StringComparison.Ordinal))
            {
                LogDebug(string.Format("Rejected WebSocket connection to path '{0}' (expected '{1}').", requestedPath, expectedPath));
                byte[] notFound = Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(notFound, 0, notFound.Length, token).ConfigureAwait(false);
                return false;
            }

            string secWebSocketKey = null;
            foreach (string line in lines)
            {
                if (line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                {
                    secWebSocketKey = line.Substring("Sec-WebSocket-Key:".Length).Trim();
                    break;
                }
            }

            if (string.IsNullOrEmpty(secWebSocketKey))
            {
                byte[] badRequest = Encoding.ASCII.GetBytes("HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n");
                await stream.WriteAsync(badRequest, 0, badRequest.Length, token).ConfigureAwait(false);
                return false;
            }

            string acceptKey;
            using (SHA1 sha1 = SHA1.Create())
            {
                byte[] hash = sha1.ComputeHash(Encoding.ASCII.GetBytes(secWebSocketKey + WebSocketGuid));
                acceptKey = Convert.ToBase64String(hash);
            }

            string responseHeaders =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                "Sec-WebSocket-Accept: " + acceptKey + "\r\n\r\n";

            byte[] responseBytes = Encoding.ASCII.GetBytes(responseHeaders);
            await stream.WriteAsync(responseBytes, 0, responseBytes.Length, token).ConfigureAwait(false);
            return true;
        }

        private class WebSocketFrame
        {
            public bool IsFin;
            public int Opcode;
            public byte[] Payload;
        }

        private async Task<WebSocketFrame> ReadWebSocketFrameAsync(NetworkStream stream, CancellationToken token)
        {
            byte[] header = await ReadExactBytesAsync(stream, 2, token).ConfigureAwait(false);
            if (header == null)
            {
                return null;
            }

            bool isFin = (header[0] & 0x80) != 0;
            int opcode = header[0] & 0x0F;
            bool isMasked = (header[1] & 0x80) != 0;
            long payloadLength = header[1] & 0x7F;

            if (payloadLength == 126)
            {
                byte[] ext = await ReadExactBytesAsync(stream, 2, token).ConfigureAwait(false);
                if (ext == null) return null;
                payloadLength = (ext[0] << 8) | ext[1];
            }
            else if (payloadLength == 127)
            {
                byte[] ext = await ReadExactBytesAsync(stream, 8, token).ConfigureAwait(false);
                if (ext == null) return null;
                payloadLength = 0;
                for (int i = 0; i < 8; i++)
                {
                    payloadLength = (payloadLength << 8) | ext[i];
                }
            }

            if (payloadLength < 0 || payloadLength > MaxPayloadBytes)
            {
                throw new InvalidDataException("WebSocket frame payload exceeds maximum allowed size.");
            }

            byte[] maskKey = null;
            if (isMasked)
            {
                maskKey = await ReadExactBytesAsync(stream, 4, token).ConfigureAwait(false);
                if (maskKey == null) return null;
            }

            byte[] payload = await ReadExactBytesAsync(stream, (int)payloadLength, token).ConfigureAwait(false);
            if (payload == null) return null;

            if (isMasked && maskKey != null)
            {
                for (int i = 0; i < payload.Length; i++)
                {
                    payload[i] = (byte)(payload[i] ^ maskKey[i % 4]);
                }
            }

            return new WebSocketFrame
            {
                IsFin = isFin,
                Opcode = opcode,
                Payload = payload
            };
        }

        private async Task SendCloseFrameWithCodeAsync(ActiveClientConnection connection, ushort statusCode, string reason, CancellationToken token)
        {
            byte[] reasonBytes = string.IsNullOrEmpty(reason) ? new byte[0] : Encoding.UTF8.GetBytes(reason);
            byte[] payload = new byte[2 + reasonBytes.Length];
            payload[0] = (byte)((statusCode >> 8) & 0xFF);
            payload[1] = (byte)(statusCode & 0xFF);
            if (reasonBytes.Length > 0)
            {
                Buffer.BlockCopy(reasonBytes, 0, payload, 2, reasonBytes.Length);
            }
            await SendWebSocketFrameLockedAsync(connection, 0x8, payload, token).ConfigureAwait(false);
        }

        private async Task<bool> SendWebSocketFrameLockedAsync(ActiveClientConnection connection, int opcode, byte[] payload, CancellationToken token)
        {
            if (connection == null || connection.IsClosing)
            {
                return false;
            }

            bool lockAcquired = false;
            try
            {
                await connection.WriteLock.WaitAsync(token).ConfigureAwait(false);
                lockAcquired = true;

                NetworkStream stream = connection.Stream;
                if (stream == null || connection.IsClosing)
                {
                    return false;
                }

                await SendWebSocketFrameAsync(stream, opcode, payload, token).ConfigureAwait(false);
                return true;
            }
            catch (ObjectDisposedException)
            {
                return false;
            }
            finally
            {
                if (lockAcquired)
                {
                    try
                    {
                        connection.WriteLock.Release();
                    }
                    catch (ObjectDisposedException) { }
                }
            }
        }

        private async Task SendWebSocketFrameAsync(NetworkStream stream, int opcode, byte[] payload, CancellationToken token)
        {
            if (payload == null) payload = new byte[0];

            using (MemoryStream ms = new MemoryStream())
            {
                ms.WriteByte((byte)(0x80 | (opcode & 0x0F))); // FIN=1 + opcode

                if (payload.Length <= 125)
                {
                    ms.WriteByte((byte)payload.Length);
                }
                else if (payload.Length <= 65535)
                {
                    ms.WriteByte(126);
                    ms.WriteByte((byte)((payload.Length >> 8) & 0xFF));
                    ms.WriteByte((byte)(payload.Length & 0xFF));
                }
                else
                {
                    ms.WriteByte(127);
                    long len = payload.Length;
                    for (int i = 7; i >= 0; i--)
                    {
                        ms.WriteByte((byte)((len >> (8 * i)) & 0xFF));
                    }
                }

                if (payload.Length > 0)
                {
                    ms.Write(payload, 0, payload.Length);
                }

                byte[] frameBytes = ms.ToArray();
                await stream.WriteAsync(frameBytes, 0, frameBytes.Length, token).ConfigureAwait(false);
            }
        }

        private async Task<byte[]> ReadExactBytesAsync(NetworkStream stream, int count, CancellationToken token)
        {
            byte[] buffer = new byte[count];
            int offset = 0;
            while (offset < count)
            {
                int read = await stream.ReadAsync(buffer, offset, count - offset, token).ConfigureAwait(false);
                if (read == 0)
                {
                    return null;
                }
                offset += read;
            }
            return buffer;
        }

        private void LogDebug(string message)
        {
            if (_messageHandler != null && _messageHandler.LogProvider != null)
            {
                _messageHandler.LogProvider.AddLog(GameLogService.LevelDebug, message, GameLogService.SourceSDK);
            }

            if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
            {
                if (_settings.EnableDebugLogs)
                {
                    Debug.Log("[GameLifterSDK] " + message);
                }
            }
            else
            {
                _logQueue.Enqueue(new QueuedLog { IsError = false, Message = message });
            }
        }

        private void LogError(string message)
        {
            if (_messageHandler != null && _messageHandler.LogProvider != null)
            {
                _messageHandler.LogProvider.AddLog(GameLogService.LevelError, message, GameLogService.SourceSDK);
            }

            if (Thread.CurrentThread.ManagedThreadId == _mainThreadId)
            {
                Debug.LogError("[GameLifterSDK] " + message);
            }
            else
            {
                _logQueue.Enqueue(new QueuedLog { IsError = true, Message = message });
            }
        }

        public void Dispose()
        {
            StopServer();
        }
    }
}
