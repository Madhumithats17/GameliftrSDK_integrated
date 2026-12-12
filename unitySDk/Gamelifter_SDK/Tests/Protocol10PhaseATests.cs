using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;

namespace GameLifter.SDK.Tests
{
    /// <summary>
    /// Phase A unit and local WebSocket tests for Protocol 1.0 endpoint, envelopes,
    /// authentication, session ID generation/retention, ping, and error handling.
    /// Designed for Unity Test Runner (EditMode).
    /// </summary>
    public class Protocol10PhaseATests
    {
        private static SDKSettings CreateSettings(int port = 8342, string token = "test-secret-token")
        {
            return new SDKSettings
            {
                Host = "127.0.0.1",
                Port = port,
                Path = "/gamelifter",
                AuthToken = token,
                EnableDebugLogs = false
            };
        }

        [Test]
        public void DefaultSettings_MatchProtocol10Endpoint()
        {
            var settings = new SDKSettings();
            Assert.AreEqual("127.0.0.1", settings.Host);
            Assert.AreEqual(8342, settings.Port);
            Assert.AreEqual("/gamelifter", settings.Path);
            Assert.AreEqual("ws://127.0.0.1:8342/gamelifter", settings.GetWebSocketUrl());
        }

        [Test]
        public void Protocol10Json_RoundTripsNestedObjectsArraysPrimitivesAndNull()
        {
            string input = "{\"nested\":{\"arr\":[1,2.5,true,false,null,\"hi\"]},\"flag\":true,\"empty\":null}";
            Dictionary<string, object> parsed = Protocol10Json.ParseObject(input);
            var nested = parsed["nested"] as Dictionary<string, object>;
            Assert.IsNotNull(nested);
            var arr = nested["arr"] as List<object>;
            Assert.IsNotNull(arr);
            Assert.AreEqual(6, arr.Count);
            Assert.AreEqual(1L, arr[0]);
            Assert.AreEqual(2.5d, (double)arr[1], 1e-6);
            Assert.AreEqual(true, arr[2]);
            Assert.AreEqual(false, arr[3]);
            Assert.IsNull(arr[4]);
            Assert.AreEqual("hi", arr[5]);
            Assert.IsNull(parsed["empty"]);

            string reserialized = Protocol10Json.Serialize(parsed);
            Dictionary<string, object> reparsed = Protocol10Json.ParseObject(reserialized);
            Assert.AreEqual(true, reparsed["flag"]);
            Assert.IsNull(reparsed["empty"]);
        }

        [Test]
        public void Authenticate_ValidToken_GeneratesSessionIdAndReturnsSessionInfo()
        {
            var handler = new MessageHandler(CreateSettings());
            var session = new ClientSession();

            string rawResp = handler.ProcessRawMessage(
                "{\"id\":\"req-auth-1\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}",
                session);

            Dictionary<string, object> resp = Protocol10Json.ParseObject(rawResp);
            Assert.AreEqual("req-auth-1", resp["id"]);
            Assert.AreEqual(true, resp["ok"]);
            Assert.IsNull(resp["error"]);

            var result = resp["result"] as Dictionary<string, object>;
            Assert.IsNotNull(result);
            Assert.AreEqual("1.0", result["protocolVersion"]);
            Assert.IsFalse(string.IsNullOrEmpty(result["sessionId"] as string));
            Assert.AreEqual(session.SessionId, result["sessionId"]);
            Assert.IsTrue(session.IsAuthenticated);
            Assert.IsFalse(session.ShouldCloseConnection);
        }

        [Test]
        public void Authenticate_InvalidToken_ReturnsErrorAndFlagsConnectionClose()
        {
            var handler = new MessageHandler(CreateSettings());
            var session = new ClientSession();

            string rawResp = handler.ProcessRawMessage(
                "{\"id\":\"req-auth-bad\",\"method\":\"authenticate\",\"token\":\"wrong-token\"}",
                session);

            Dictionary<string, object> resp = Protocol10Json.ParseObject(rawResp);
            Assert.AreEqual("req-auth-bad", resp["id"]);
            Assert.AreEqual(false, resp["ok"]);
            Assert.IsFalse(string.IsNullOrEmpty(resp["error"] as string));
            Assert.IsNull(resp["result"]);
            Assert.IsFalse(session.IsAuthenticated);
            Assert.IsNull(session.SessionId);
            Assert.IsTrue(session.ShouldCloseConnection);
        }

        [Test]
        public void Ping_BeforeAuthentication_IsRejected()
        {
            var handler = new MessageHandler(CreateSettings());
            var session = new ClientSession();

            string rawResp = handler.ProcessRawMessage(
                "{\"id\":\"req-ping-unauth\",\"method\":\"ping\"}",
                session);

            Dictionary<string, object> resp = Protocol10Json.ParseObject(rawResp);
            Assert.AreEqual("req-ping-unauth", resp["id"]);
            Assert.AreEqual(false, resp["ok"]);
            Assert.IsTrue((resp["error"] as string).StartsWith("UNAUTHORIZED", StringComparison.Ordinal));
            Assert.IsNull(resp["result"]);
        }

        [Test]
        public void Ping_AfterAuthentication_RetainsAndReturnsSameSessionId()
        {
            var handler = new MessageHandler(CreateSettings());
            var session = new ClientSession();

            string authRaw = handler.ProcessRawMessage(
                "{\"id\":\"req-1\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}",
                session);
            var authResult = Protocol10Json.ParseObject(authRaw)["result"] as Dictionary<string, object>;
            string issuedSessionId = authResult["sessionId"] as string;

            string pingRaw = handler.ProcessRawMessage(
                "{\"id\":\"req-2\",\"method\":\"ping\"}",
                session);
            Dictionary<string, object> pingResp = Protocol10Json.ParseObject(pingRaw);
            Assert.AreEqual("req-2", pingResp["id"]);
            Assert.AreEqual(true, pingResp["ok"]);
            Assert.IsNull(pingResp["error"]);

            var pingResult = pingResp["result"] as Dictionary<string, object>;
            Assert.AreEqual("1.0", pingResult["protocolVersion"]);
            Assert.AreEqual(issuedSessionId, pingResult["sessionId"]);
        }

        [Test]
        public void InvalidRequests_ReturnProtocol10ErrorEnvelopes()
        {
            var handler = new MessageHandler(CreateSettings());
            var session = new ClientSession { IsAuthenticated = true, SessionId = "sess-1" };

            // Malformed JSON
            Dictionary<string, object> badJson = Protocol10Json.ParseObject(handler.ProcessRawMessage("{bad", session));
            Assert.AreEqual(false, badJson["ok"]);
            Assert.IsFalse(string.IsNullOrEmpty(badJson["error"] as string));
            Assert.IsNull(badJson["result"]);

            // Missing method
            Dictionary<string, object> noMethod = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"req-nomethod\"}", session));
            Assert.AreEqual("req-nomethod", noMethod["id"]);
            Assert.AreEqual(false, noMethod["ok"]);
            Assert.IsFalse(string.IsNullOrEmpty(noMethod["error"] as string));

            // Unknown method
            Dictionary<string, object> unknown = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"req-unk\",\"method\":\"nonexistent.cmd\"}", session));
            Assert.AreEqual("req-unk", unknown["id"]);
            Assert.AreEqual(false, unknown["ok"]);
            Assert.IsTrue((unknown["error"] as string).StartsWith("UNKNOWN_METHOD", StringComparison.Ordinal));
        }

        [Test]
        public void SanitizeMessageForLogging_RedactsTokenInTopLevelAndNestedLists()
        {
            string topLevel = MessageHandler.SanitizeMessageForLogging(
                "{\"id\":\"1\",\"method\":\"authenticate\",\"token\":\"super-secret\"}");
            Assert.IsFalse(topLevel.Contains("super-secret"));
            Assert.IsTrue(topLevel.Contains("[REDACTED]"));

            string nestedList = MessageHandler.SanitizeMessageForLogging(
                "{\"items\":[{\"token\":\"nested-secret\"}]}");
            Assert.IsFalse(nestedList.Contains("nested-secret"));
            Assert.IsTrue(nestedList.Contains("[REDACTED]"));
        }

        [Test]
        public void InvalidRequestIdAndMethod_AndMissingAuthConfig_ReturnExpectedErrors()
        {
            var handler = new MessageHandler(CreateSettings());
            var session = new ClientSession { IsAuthenticated = true, SessionId = "sess-1" };

            // Non-string id
            Dictionary<string, object> intId = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":123,\"method\":\"ping\"}", session));
            Assert.AreEqual(false, intId["ok"]);
            Assert.IsTrue((intId["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // Whitespace-only id
            Dictionary<string, object> emptyId = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"   \",\"method\":\"ping\"}", session));
            Assert.AreEqual(false, emptyId["ok"]);
            Assert.IsTrue((emptyId["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // Oversized id (>64 chars)
            string longId = new string('a', 65);
            Dictionary<string, object> overId = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"" + longId + "\",\"method\":\"ping\"}", session));
            Assert.AreEqual(false, overId["ok"]);
            Assert.IsTrue((overId["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // Non-string method
            Dictionary<string, object> intMethod = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"req-m1\",\"method\":42}", session));
            Assert.AreEqual("req-m1", intMethod["id"]);
            Assert.AreEqual(false, intMethod["ok"]);
            Assert.IsTrue((intMethod["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // Oversized method (>64 chars)
            string longMethod = new string('m', 65);
            Dictionary<string, object> overMethod = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"req-m2\",\"method\":\"" + longMethod + "\"}", session));
            Assert.AreEqual("req-m2", overMethod["id"]);
            Assert.AreEqual(false, overMethod["ok"]);
            Assert.IsTrue((overMethod["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // Server AuthToken not configured
            var unconfiguredHandler = new MessageHandler(CreateSettings(token: ""));
            var unauthSession = new ClientSession();
            Dictionary<string, object> authNotConfigured = Protocol10Json.ParseObject(
                unconfiguredHandler.ProcessRawMessage("{\"id\":\"req-a0\",\"method\":\"authenticate\",\"token\":\"any\"}", unauthSession));
            Assert.AreEqual(false, authNotConfigured["ok"]);
            Assert.IsTrue((authNotConfigured["error"] as string).StartsWith("AUTH_NOT_CONFIGURED", StringComparison.Ordinal));
            Assert.IsTrue(unauthSession.ShouldCloseConnection);
        }

        [Test]
        public void Protocol10Json_RejectsMalformedInputsAndNonFiniteNumbers()
        {
            Assert.Throws<FormatException>(() => Protocol10Json.Parse("{\"a\":\"unterminated}"));
            Assert.Throws<FormatException>(() => Protocol10Json.Parse("{\"a\":1} trailing"));
            Assert.Throws<FormatException>(() => Protocol10Json.Parse("{\"a\":\"\\u12GZ\"}"));
            Assert.Throws<FormatException>(() => Protocol10Json.ParseObject("[1,2,3]"));
            Assert.Throws<ArgumentException>(() => Protocol10Json.Serialize(double.NaN));
            Assert.Throws<ArgumentException>(() => Protocol10Json.Serialize(double.PositiveInfinity));
        }

        [Test]
        public void WebSocketServer_ConnectAuthAndPing_RoundTripsOnGamelifterPath()
        {
            RunWithServer(18342, "live-ws-token", async (url, ct) =>
            {
                using (var client = new ClientWebSocket())
                {
                    await client.ConnectAsync(new Uri(url), ct);

                    string authReply = await SendAndReceiveTextAsync(
                        client,
                        "{\"id\":\"ws-1\",\"method\":\"authenticate\",\"token\":\"live-ws-token\"}",
                        ct);
                    Dictionary<string, object> authObj = Protocol10Json.ParseObject(authReply);
                    Assert.AreEqual(true, authObj["ok"]);
                    string sessionId = (authObj["result"] as Dictionary<string, object>)["sessionId"] as string;
                    Assert.IsFalse(string.IsNullOrEmpty(sessionId));

                    string pingReply = await SendAndReceiveTextAsync(
                        client,
                        "{\"id\":\"ws-2\",\"method\":\"ping\"}",
                        ct);
                    Dictionary<string, object> pingObj = Protocol10Json.ParseObject(pingReply);
                    Assert.AreEqual(true, pingObj["ok"]);
                    Assert.AreEqual(sessionId, (pingObj["result"] as Dictionary<string, object>)["sessionId"]);
                }
            });
        }

        [Test]
        public void WebSocketServer_RejectsWrongPathWithHandshakeFailure()
        {
            RunWithServer(18343, "live-ws-token", async (url, ct) =>
            {
                using (var client = new ClientWebSocket())
                {
                    Uri wrongUri = new Uri("ws://127.0.0.1:18343/wrong");
                    bool threw = false;
                    try
                    {
                        await client.ConnectAsync(wrongUri, ct);
                    }
                    catch (WebSocketException)
                    {
                        threw = true;
                    }
                    Assert.IsTrue(threw, "Expected WebSocketException when connecting to wrong path.");
                }
            });
        }

        [Test]
        public void WebSocketServer_InvalidToken_ReturnsErrorAndClosesWithPolicyViolation()
        {
            RunWithServer(18344, "live-ws-token", async (url, ct) =>
            {
                using (var client = new ClientWebSocket())
                {
                    await client.ConnectAsync(new Uri(url), ct);

                    string authReply = await SendAndReceiveTextAsync(
                        client,
                        "{\"id\":\"ws-bad-auth\",\"method\":\"authenticate\",\"token\":\"wrong-token\"}",
                        ct);
                    Dictionary<string, object> authObj = Protocol10Json.ParseObject(authReply);
                    Assert.AreEqual(false, authObj["ok"]);
                    Assert.IsTrue((authObj["error"] as string).StartsWith("INVALID_TOKEN", StringComparison.Ordinal));

                    var closeBuffer = new byte[256];
                    WebSocketReceiveResult closeResult = await client.ReceiveAsync(new ArraySegment<byte>(closeBuffer), ct);
                    Assert.AreEqual(WebSocketMessageType.Close, closeResult.MessageType);
                    Assert.AreEqual(WebSocketCloseStatus.PolicyViolation, closeResult.CloseStatus);
                }
            });
        }

        private static void RunWithServer(int port, string token, Func<string, CancellationToken, Task> testBody)
        {
            SDKSettings settings = CreateSettings(port: port, token: token);
            var handler = new MessageHandler(settings);
            using (var manager = new ConnectionManager(settings, handler))
            {
                manager.StartServer();

                using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var pumpCts = new CancellationTokenSource())
                {
                    Task pumpTask = Task.Run(async () =>
                    {
                        while (!pumpCts.IsCancellationRequested)
                        {
                            manager.ProcessMainThreadQueue();
                            await Task.Delay(5);
                        }
                    });

                    try
                    {
                        Task.Run(() => testBody("ws://127.0.0.1:" + port + "/gamelifter", timeoutCts.Token)).GetAwaiter().GetResult();
                    }
                    finally
                    {
                        pumpCts.Cancel();
                        pumpTask.GetAwaiter().GetResult();
                        manager.StopServer();
                    }
                }
            }
        }

        private static async Task<string> SendAndReceiveTextAsync(ClientWebSocket client, string text, CancellationToken ct)
        {
            byte[] outBytes = Encoding.UTF8.GetBytes(text);
            await client.SendAsync(new ArraySegment<byte>(outBytes), WebSocketMessageType.Text, true, ct);

            var buffer = new byte[8192];
            WebSocketReceiveResult result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
            return Encoding.UTF8.GetString(buffer, 0, result.Count);
        }
    }
}
