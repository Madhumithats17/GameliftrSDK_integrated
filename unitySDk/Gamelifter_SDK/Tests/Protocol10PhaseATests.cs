using System;
using System.Collections.Generic;
using System.Net.WebSockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using UnityEngine;
using UnityEngine.UI;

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

        private sealed class FakeDiscoveryProvider : IGameObjectDiscoveryProvider
        {
            public GameObjectInfo[] FindByName(string name)
            {
                return new GameObjectInfo[0];
            }

            public HierarchyPage GetChildren(int parentId, int offset)
            {
                if (offset < 0)
                {
                    throw new ArgumentOutOfRangeException("offset", "offset must be non-negative.");
                }

                if (parentId == 0)
                {
                    var allRoots = new[]
                    {
                        new HierarchyNode
                        {
                            instanceId = 10,
                            parentId = 0,
                            name = "Canvas",
                            scene = "Home",
                            active = true,
                            childCount = 1,
                            components = new[] { "UnityEngine.RectTransform", "UnityEngine.Canvas" },
                            position = new HierarchyVector3 { x = 1.5f, y = 2.0f, z = 0.0f }
                        },
                        new HierarchyNode
                        {
                            instanceId = 20,
                            parentId = 0,
                            name = "EventSystem",
                            scene = "Home",
                            active = true,
                            childCount = 0,
                            components = new[] { "UnityEngine.EventSystems.EventSystem" },
                            position = new HierarchyVector3 { x = 0f, y = 0f, z = 0f }
                        }
                    };

                    if (offset >= allRoots.Length)
                    {
                        return new HierarchyPage { nodes = new HierarchyNode[0], nextOffset = offset, hasMore = false };
                    }

                    // Page size of 1 to exercise nextOffset and hasMore.
                    return new HierarchyPage
                    {
                        nodes = new[] { allRoots[offset] },
                        nextOffset = offset + 1,
                        hasMore = (offset + 1) < allRoots.Length
                    };
                }

                if (parentId == 10)
                {
                    if (offset > 0)
                    {
                        return new HierarchyPage { nodes = new HierarchyNode[0], nextOffset = offset, hasMore = false };
                    }

                    return new HierarchyPage
                    {
                        nodes = new[]
                        {
                            new HierarchyNode
                            {
                                instanceId = 11,
                                parentId = 10,
                                name = "PlayButton",
                                scene = "Home",
                                active = true,
                                childCount = 0,
                                components = new[] { "UnityEngine.RectTransform", "UnityEngine.UI.Button" },
                                position = new HierarchyVector3 { x = 0f, y = -10f, z = 0f }
                            }
                        },
                        nextOffset = 1,
                        hasMore = false
                    };
                }

                throw new KeyNotFoundException("GameObject with instanceId " + parentId + " was not found.");
            }
        }

        [Test]
        public void HierarchyChildren_ReturnsPaginatedNodesAndHandlesErrors()
        {
            var handler = new MessageHandler(CreateSettings(), new FakeDiscoveryProvider());
            var session = new ClientSession();

            // Rejected before authentication
            Dictionary<string, object> unauth = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"h-0\",\"method\":\"hierarchy.children\",\"parentId\":0,\"offset\":0}", session));
            Assert.AreEqual(false, unauth["ok"]);
            Assert.IsTrue((unauth["error"] as string).StartsWith("UNAUTHORIZED", StringComparison.Ordinal));

            // Authenticate
            handler.ProcessRawMessage("{\"id\":\"h-auth\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}", session);

            // Page 1 of roots
            Dictionary<string, object> page1Resp = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"h-1\",\"method\":\"hierarchy.children\",\"parentId\":0,\"offset\":0}", session));
            Assert.AreEqual(true, page1Resp["ok"]);
            var page1 = page1Resp["result"] as Dictionary<string, object>;
            Assert.AreEqual(1L, page1["nextOffset"]);
            Assert.AreEqual(true, page1["hasMore"]);
            var nodes1 = page1["nodes"] as List<object>;
            Assert.AreEqual(1, nodes1.Count);
            var canvas = nodes1[0] as Dictionary<string, object>;
            Assert.AreEqual(10L, canvas["instanceId"]);
            Assert.AreEqual("Canvas", canvas["name"]);
            Assert.AreEqual("Home", canvas["scene"]);
            Assert.AreEqual(true, canvas["active"]);
            Assert.AreEqual(1L, canvas["childCount"]);

            // Page 2 of roots
            Dictionary<string, object> page2Resp = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"h-2\",\"method\":\"hierarchy.children\",\"parentId\":0,\"offset\":1}", session));
            Assert.AreEqual(true, page2Resp["ok"]);
            var page2 = page2Resp["result"] as Dictionary<string, object>;
            Assert.AreEqual(2L, page2["nextOffset"]);
            Assert.AreEqual(false, page2["hasMore"]);

            // Direct children of Canvas (parentId = 10)
            Dictionary<string, object> childResp = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"h-3\",\"method\":\"hierarchy.children\",\"parentId\":10,\"offset\":0}", session));
            Assert.AreEqual(true, childResp["ok"]);
            var childNodes = (childResp["result"] as Dictionary<string, object>)["nodes"] as List<object>;
            Assert.AreEqual(1, childNodes.Count);
            Assert.AreEqual("PlayButton", (childNodes[0] as Dictionary<string, object>)["name"]);

            // Missing parentId -> NOT_FOUND
            Dictionary<string, object> notFound = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"h-4\",\"method\":\"hierarchy.children\",\"parentId\":999,\"offset\":0}", session));
            Assert.AreEqual(false, notFound["ok"]);
            Assert.IsTrue((notFound["error"] as string).StartsWith("NOT_FOUND", StringComparison.Ordinal));

            // Negative offset -> INVALID_REQUEST
            Dictionary<string, object> badOffset = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"h-5\",\"method\":\"hierarchy.children\",\"parentId\":0,\"offset\":-1}", session));
            Assert.AreEqual(false, badOffset["ok"]);
            Assert.IsTrue((badOffset["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));
        }

        [Test]
        public void WebSocketServer_HierarchyChildren_RoundTripsAfterAuthentication()
        {
            SDKSettings settings = CreateSettings(port: 18345, token: "live-ws-token");
            var handler = new MessageHandler(settings, new FakeDiscoveryProvider());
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
                        Task.Run(async () =>
                        {
                            using (var client = new ClientWebSocket())
                            {
                                await client.ConnectAsync(new Uri("ws://127.0.0.1:18345/gamelifter"), timeoutCts.Token);
                                await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-auth\",\"method\":\"authenticate\",\"token\":\"live-ws-token\"}",
                                    timeoutCts.Token);
                                string hierarchyReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-hier\",\"method\":\"hierarchy.children\",\"parentId\":0,\"offset\":0}",
                                    timeoutCts.Token);
                                Dictionary<string, object> hierObj = Protocol10Json.ParseObject(hierarchyReply);
                                Assert.AreEqual(true, hierObj["ok"]);
                                var result = hierObj["result"] as Dictionary<string, object>;
                                Assert.AreEqual(1L, result["nextOffset"]);
                                Assert.AreEqual(true, result["hasMore"]);
                            }
                        }).GetAwaiter().GetResult();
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

        private sealed class FakeUIDiscoveryProvider : IUIDiscoveryProvider
        {
            private readonly ProtocolUIElement[] _elements = new[]
            {
                new ProtocolUIElement
                {
                    instanceId = 101,
                    framework = "ugui",
                    automationId = "",
                    path = "/Canvas/PlayButton",
                    name = "PlayButton",
                    type = "Button",
                    text = "PLAY",
                    value = "",
                    active = true,
                    interactable = true,
                    visible = true,
                    actions = new[] { "ui.click" }
                },
                new ProtocolUIElement
                {
                    instanceId = 102,
                    framework = "ugui",
                    automationId = "",
                    path = "/Canvas/TitleText",
                    name = "TitleText",
                    type = "Text",
                    text = "Hammer Smash",
                    value = "",
                    active = true,
                    interactable = true,
                    visible = true,
                    actions = new string[0]
                },
                new ProtocolUIElement
                {
                    instanceId = 103,
                    framework = "ugui",
                    automationId = "",
                    path = "/Canvas/PlayerNameInput",
                    name = "PlayerNameInput",
                    type = "InputField",
                    text = "PlayerOne",
                    value = "PlayerOne",
                    active = true,
                    interactable = true,
                    visible = true,
                    actions = new[] { "ui.setText" }
                },
                new ProtocolUIElement
                {
                    instanceId = 104,
                    framework = "ugui",
                    automationId = "",
                    path = "/Canvas/HomePlayerNamePanel/HomePlayerNameInput",
                    name = "HomePlayerNameInput",
                    type = "TMP_InputField",
                    text = "PlayerOne",
                    value = "PlayerOne",
                    active = true,
                    interactable = true,
                    visible = true,
                    actions = new[] { "ui.setText" }
                }
            };

            public bool IsSupportedElementType(string elementType)
            {
                return true;
            }

            public UIElementInfo[] FindUIElements(string name, string elementTypeFilter = null)
            {
                return new UIElementInfo[0];
            }

            public ProtocolUIPage FindProtocolUIElements(UILocator locator, int offset, string sessionId, string snapshotId)
            {
                if (offset < 0)
                {
                    throw new ArgumentOutOfRangeException("offset");
                }
                if (!string.IsNullOrEmpty(snapshotId) && !string.Equals(snapshotId, "snap-1", StringComparison.Ordinal))
                {
                    throw new KeyNotFoundException("UI snapshot '" + snapshotId + "' was not found.");
                }

                var filtered = new List<ProtocolUIElement>();
                for (int i = 0; i < _elements.Length; i++)
                {
                    ProtocolUIElement el = _elements[i];
                    if (locator == null || locator.IsEmpty() ||
                        ((string.IsNullOrEmpty(locator.name) || string.Equals(el.name, locator.name, StringComparison.Ordinal)) &&
                         (string.IsNullOrEmpty(locator.type) || string.Equals(el.type, locator.type, StringComparison.OrdinalIgnoreCase))))
                    {
                        filtered.Add(el);
                    }
                }

                if (offset >= filtered.Count)
                {
                    return new ProtocolUIPage
                    {
                        elements = new ProtocolUIElement[0],
                        nextOffset = offset,
                        hasMore = false,
                        sessionId = sessionId ?? "",
                        snapshotId = "snap-1",
                        capturedAt = "2026-12-13T00:00:00Z",
                        applicationId = "com.example.game",
                        buildId = "1.0",
                        coverage = "loaded-scenes",
                        complete = true,
                        truncated = false
                    };
                }

                // Page size of 1 to exercise nextOffset, hasMore, and snapshotId.
                bool hasMore = (offset + 1) < filtered.Count;
                return new ProtocolUIPage
                {
                    elements = new[] { filtered[offset] },
                    nextOffset = offset + 1,
                    hasMore = hasMore,
                    sessionId = sessionId ?? "",
                    snapshotId = "snap-1",
                    capturedAt = "2026-12-13T00:00:00Z",
                    applicationId = "com.example.game",
                    buildId = "1.0",
                    coverage = "loaded-scenes",
                    complete = !hasMore,
                    truncated = false
                };
            }

            public ProtocolUIElement GetProtocolUIElement(UILocator locator)
            {
                if (locator == null || locator.IsEmpty())
                {
                    throw new ArgumentException("Locator must not be empty.");
                }

                var matches = new List<ProtocolUIElement>();
                for (int i = 0; i < _elements.Length; i++)
                {
                    ProtocolUIElement el = _elements[i];
                    if ((locator.instanceId == 0 || el.instanceId == locator.instanceId) &&
                        (string.IsNullOrEmpty(locator.name) || string.Equals(el.name, locator.name, StringComparison.Ordinal)) &&
                        (string.IsNullOrEmpty(locator.framework) || string.Equals(el.framework, locator.framework, StringComparison.OrdinalIgnoreCase)))
                    {
                        matches.Add(el);
                    }
                }

                if (matches.Count == 0)
                {
                    throw new KeyNotFoundException("No UI element matched.");
                }
                if (matches.Count > 1)
                {
                    throw new InvalidOperationException("Multiple UI elements matched.");
                }
                return matches[0];
            }
        }

        [Test]
        public void UiFindAndGet_ReturnProtocol10PayloadsAndStructuredErrors()
        {
            var handler = new MessageHandler(CreateSettings(), null, new FakeUIDiscoveryProvider());
            var session = new ClientSession();

            // Rejected before auth
            Dictionary<string, object> unauth = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ui-0\",\"method\":\"ui.find\",\"offset\":0}", session));
            Assert.AreEqual(false, unauth["ok"]);
            Assert.IsTrue((unauth["error"] as string).StartsWith("UNAUTHORIZED", StringComparison.Ordinal));

            // Authenticate
            Dictionary<string, object> auth = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ui-auth\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}", session));
            var authCaps = (auth["result"] as Dictionary<string, object>)["capabilities"] as List<object>;
            Assert.IsTrue(authCaps.Contains("ui.find"));
            Assert.IsTrue(authCaps.Contains("ui.get"));

            // ui.find page 1
            Dictionary<string, object> find1 = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ui-1\",\"method\":\"ui.find\",\"sessionId\":\"" + session.SessionId + "\",\"offset\":0}", session));
            Assert.AreEqual(true, find1["ok"]);
            var page1 = find1["result"] as Dictionary<string, object>;
            Assert.AreEqual(1L, page1["nextOffset"]);
            Assert.AreEqual(true, page1["hasMore"]);
            Assert.AreEqual("snap-1", page1["snapshotId"]);
            Assert.AreEqual(false, page1["complete"]);
            var el1 = ((page1["elements"] as List<object>)[0]) as Dictionary<string, object>;
            Assert.AreEqual(101L, el1["instanceId"]);
            Assert.AreEqual("ugui", el1["framework"]);
            Assert.AreEqual("PlayButton", el1["name"]);

            // ui.find page 2 with snapshotId
            Dictionary<string, object> find2 = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ui-2\",\"method\":\"ui.find\",\"sessionId\":\"" + session.SessionId + "\",\"offset\":1,\"snapshotId\":\"snap-1\"}", session));
            Assert.AreEqual(true, find2["ok"]);
            var page2 = find2["result"] as Dictionary<string, object>;
            Assert.AreEqual(2L, page2["nextOffset"]);
            Assert.AreEqual(true, page2["hasMore"]);
            Assert.AreEqual(false, page2["complete"]);

            // ui.find page 3 with snapshotId
            Dictionary<string, object> find3 = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ui-2b\",\"method\":\"ui.find\",\"sessionId\":\"" + session.SessionId + "\",\"offset\":2,\"snapshotId\":\"snap-1\"}", session));
            Assert.AreEqual(true, find3["ok"]);
            var page3 = find3["result"] as Dictionary<string, object>;
            Assert.AreEqual(3L, page3["nextOffset"]);
            Assert.AreEqual(true, page3["hasMore"]);
            Assert.AreEqual(false, page3["complete"]);

            // ui.find page 4 (final page) with snapshotId
            Dictionary<string, object> find4 = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ui-2c\",\"method\":\"ui.find\",\"sessionId\":\"" + session.SessionId + "\",\"offset\":3,\"snapshotId\":\"snap-1\"}", session));
            Assert.AreEqual(true, find4["ok"]);
            var page4 = find4["result"] as Dictionary<string, object>;
            Assert.AreEqual(4L, page4["nextOffset"]);
            Assert.AreEqual(false, page4["hasMore"]);
            Assert.AreEqual(true, page4["complete"]);

            // ui.get unique match
            Dictionary<string, object> getOk = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ui-3\",\"method\":\"ui.get\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayButton\"}}", session));
            Assert.AreEqual(true, getOk["ok"]);
            Assert.AreEqual("PLAY", (getOk["result"] as Dictionary<string, object>)["text"]);

            // ui.get not found
            Dictionary<string, object> getMissing = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ui-4\",\"method\":\"ui.get\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"Missing\"}}", session));
            Assert.AreEqual(false, getMissing["ok"]);
            Assert.IsTrue((getMissing["error"] as string).StartsWith("NOT_FOUND", StringComparison.Ordinal));

            // ui.get ambiguous match
            Dictionary<string, object> getAmbig = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ui-5\",\"method\":\"ui.get\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"framework\":\"ugui\"}}", session));
            Assert.AreEqual(false, getAmbig["ok"]);
            Assert.IsTrue((getAmbig["error"] as string).StartsWith("AMBIGUOUS_MATCH", StringComparison.Ordinal));

            // ui.get empty locator -> INVALID_REQUEST
            Dictionary<string, object> getEmpty = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ui-6\",\"method\":\"ui.get\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{}}", session));
            Assert.AreEqual(false, getEmpty["ok"]);
            Assert.IsTrue((getEmpty["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));
        }

        [Test]
        public void WebSocketServer_UiFindAndGet_RoundTripsAfterAuthentication()
        {
            SDKSettings settings = CreateSettings(port: 18346, token: "live-ws-token");
            var handler = new MessageHandler(settings, null, new FakeUIDiscoveryProvider());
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
                        Task.Run(async () =>
                        {
                            using (var client = new ClientWebSocket())
                            {
                                await client.ConnectAsync(new Uri("ws://127.0.0.1:18346/gamelifter"), timeoutCts.Token);
                                string authReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-auth\",\"method\":\"authenticate\",\"token\":\"live-ws-token\"}",
                                    timeoutCts.Token);
                                string sessionId = (Protocol10Json.ParseObject(authReply)["result"] as Dictionary<string, object>)["sessionId"] as string;

                                string findReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-uifind\",\"method\":\"ui.find\",\"sessionId\":\"" + sessionId + "\",\"offset\":0}",
                                    timeoutCts.Token);
                                Dictionary<string, object> findObj = Protocol10Json.ParseObject(findReply);
                                Assert.AreEqual(true, findObj["ok"]);
                                Assert.AreEqual(true, (findObj["result"] as Dictionary<string, object>)["hasMore"]);

                                string getReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-uiget\",\"method\":\"ui.get\",\"sessionId\":\"" + sessionId + "\",\"locator\":{\"instanceId\":101}}",
                                    timeoutCts.Token);
                                Dictionary<string, object> getObj = Protocol10Json.ParseObject(getReply);
                                Assert.AreEqual(true, getObj["ok"]);
                                Assert.AreEqual("PlayButton", (getObj["result"] as Dictionary<string, object>)["name"]);
                            }
                        }).GetAwaiter().GetResult();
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

        private sealed class FakeUIInteractionProvider : IUIInteractionProvider
        {
            public bool ForceFailure;
            public string LastOperation;
            public int LastInstanceId;
            public string LastPath;
            public string LastValue;
            public string LastAction;
            public string LastArgumentsJson;
            public string RegisteredAction = "resetPanel";

            public UIInteractionOutcome ExecuteInteraction(int instanceId, string path, string operation, string value)
            {
                LastInstanceId = instanceId;
                LastPath = path;
                LastOperation = operation;
                LastValue = value;

                if (ForceFailure)
                {
                    return UIInteractionOutcome.CreateFailure(operation, path, instanceId, path, "Element is not interactable.");
                }

                return UIInteractionOutcome.CreateSuccess(operation, path, instanceId, path, "OK");
            }

            public UIInteractionOutcome InvokeAction(int instanceId, string path, string action, string argumentsJson)
            {
                LastInstanceId = instanceId;
                LastPath = path;
                LastOperation = UnityUIInteractionProvider.OpInvoke;
                LastAction = action;
                LastArgumentsJson = argumentsJson;

                if (ForceFailure || !string.Equals(action, RegisteredAction, StringComparison.Ordinal))
                {
                    return UIInteractionOutcome.CreateFailure(
                        UnityUIInteractionProvider.OpInvoke,
                        path,
                        instanceId,
                        path,
                        "Action '" + action + "' is not registered.");
                }

                return UIInteractionOutcome.CreateSuccess(UnityUIInteractionProvider.OpInvoke, path, instanceId, path, "OK");
            }
        }

        [Test]
        public void UiClickAndSetText_ValidateInputsAndReturnAcknowledgements()
        {
            var discovery = new FakeUIDiscoveryProvider();
            var interaction = new FakeUIInteractionProvider();
            var handler = new MessageHandler(CreateSettings(), null, discovery, interaction);
            var session = new ClientSession();

            // 1. Auth rejection
            Dictionary<string, object> unauthClick = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-0\",\"method\":\"ui.click\",\"locator\":{\"name\":\"PlayButton\"}}", session));
            Assert.AreEqual(false, unauthClick["ok"]);
            Assert.IsTrue((unauthClick["error"] as string).StartsWith("UNAUTHORIZED", StringComparison.Ordinal));

            // 2. Authenticate and check capabilities
            Dictionary<string, object> auth = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-auth\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}", session));
            var authCaps = (auth["result"] as Dictionary<string, object>)["capabilities"] as List<object>;
            Assert.IsTrue(authCaps.Contains("ui.click"));
            Assert.IsTrue(authCaps.Contains("ui.setText"));

            // 3. Successful ui.click
            Dictionary<string, object> clickOk = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-1\",\"method\":\"ui.click\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayButton\"}}", session));
            Assert.AreEqual(true, clickOk["ok"]);
            Assert.AreEqual(true, (clickOk["result"] as Dictionary<string, object>)["accepted"]);
            Assert.AreEqual(UnityUIInteractionProvider.OpClick, interaction.LastOperation);
            Assert.AreEqual(101, interaction.LastInstanceId);

            // 4. Successful ui.setText
            Dictionary<string, object> setOk = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-2\",\"method\":\"ui.setText\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayerNameInput\"},\"value\":\"Hero\"}", session));
            Assert.AreEqual(true, setOk["ok"]);
            Assert.AreEqual(true, (setOk["result"] as Dictionary<string, object>)["accepted"]);
            Assert.AreEqual(UnityUIInteractionProvider.OpSetText, interaction.LastOperation);
            Assert.AreEqual(103, interaction.LastInstanceId);
            Assert.AreEqual("Hero", interaction.LastValue);

            // 5. Missing and empty locators -> INVALID_REQUEST
            Dictionary<string, object> missingLoc = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-3\",\"method\":\"ui.click\",\"sessionId\":\"" + session.SessionId + "\"}", session));
            Assert.IsTrue((missingLoc["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            Dictionary<string, object> emptyLoc = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-4\",\"method\":\"ui.click\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{}}", session));
            Assert.IsTrue((emptyLoc["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // 6. NOT_FOUND and AMBIGUOUS_MATCH
            Dictionary<string, object> notFound = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-5\",\"method\":\"ui.click\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"Missing\"}}", session));
            Assert.IsTrue((notFound["error"] as string).StartsWith("NOT_FOUND", StringComparison.Ordinal));

            Dictionary<string, object> ambiguous = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-6\",\"method\":\"ui.click\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"framework\":\"ugui\"}}", session));
            Assert.IsTrue((ambiguous["error"] as string).StartsWith("AMBIGUOUS_MATCH", StringComparison.Ordinal));

            // 7. Missing, non-string, and oversized ui.setText values -> INVALID_REQUEST
            Dictionary<string, object> missingVal = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-7\",\"method\":\"ui.setText\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayerNameInput\"}}", session));
            Assert.IsTrue((missingVal["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            Dictionary<string, object> intVal = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-8\",\"method\":\"ui.setText\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayerNameInput\"},\"value\":123}", session));
            Assert.IsTrue((intVal["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            string overVal = new string('x', 4097);
            Dictionary<string, object> tooLong = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-9\",\"method\":\"ui.setText\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayerNameInput\"},\"value\":\"" + overVal + "\"}", session));
            Assert.IsTrue((tooLong["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // 8. REQUEST_FAILED when ExecuteInteraction fails
            interaction.ForceFailure = true;
            Dictionary<string, object> reqFailed = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-10\",\"method\":\"ui.click\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayButton\"}}", session));
            Assert.AreEqual(false, reqFailed["ok"]);
            Assert.IsTrue((reqFailed["error"] as string).StartsWith("REQUEST_FAILED", StringComparison.Ordinal));

            // 9. ui.find & ui.setText for TMP_InputField
            interaction.ForceFailure = false;
            Dictionary<string, object> findTmp = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-11\",\"method\":\"ui.find\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"type\":\"TMP_InputField\"}}", session));
            Assert.AreEqual(true, findTmp["ok"]);
            var tmpElements = (findTmp["result"] as Dictionary<string, object>)["elements"] as List<object>;
            Assert.AreEqual(1, tmpElements.Count);
            Assert.AreEqual("HomePlayerNameInput", (tmpElements[0] as Dictionary<string, object>)["name"]);

            Dictionary<string, object> setTmp = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-12\",\"method\":\"ui.setText\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"HomePlayerNameInput\",\"type\":\"TMP_InputField\"},\"value\":\"NewHero\"}", session));
            Assert.AreEqual(true, setTmp["ok"]);
            Assert.AreEqual(104, interaction.LastInstanceId);
            Assert.AreEqual("NewHero", interaction.LastValue);
        }

        [Test]
        public void UnityUIInteractionProvider_SupportsLegacyInputFieldAndRejectsInactiveOrNonInteractable()
        {
            var go = new GameObject("LegacyInputTest_" + Guid.NewGuid().ToString("N"));
            try
            {
                var input = go.AddComponent<InputField>();
                var provider = new UnityUIInteractionProvider();

                UIInteractionOutcome ok = provider.ExecuteInteraction(input.GetInstanceID(), null, "set_text", "Alpha");
                Assert.IsTrue(ok.success);
                Assert.AreEqual("Alpha", input.text);

                input.interactable = false;
                UIInteractionOutcome notInteractable = provider.ExecuteInteraction(input.GetInstanceID(), null, "set_text", "Beta");
                Assert.IsFalse(notInteractable.success);

                input.interactable = true;
                go.SetActive(false);
                UIInteractionOutcome inactive = provider.ExecuteInteraction(input.GetInstanceID(), null, "set_text", "Gamma");
                Assert.IsFalse(inactive.success);

                UIInteractionOutcome missing = provider.ExecuteInteraction(-999999, null, "set_text", "Delta");
                Assert.IsFalse(missing.success);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void UnityUIDiscoveryAndInteraction_SupportsTmpInputFieldWhenAvailable()
        {
            Type tmpType = Type.GetType("TMPro.TMP_InputField, Unity.TextMeshPro");
            if (tmpType == null)
            {
                Assert.Ignore("TMPro.TMP_InputField is not present in this project.");
            }

            string uniqueName = "TmpInputTest_" + Guid.NewGuid().ToString("N");
            var go = new GameObject(uniqueName);
            try
            {
                Component tmpInput = go.AddComponent(tmpType);
                var discovery = new UnityUIDiscoveryProvider();
                var interaction = new UnityUIInteractionProvider();

                Assert.IsTrue(discovery.IsSupportedElementType("TMP_InputField"));
                ProtocolUIElement found = discovery.GetProtocolUIElement(new UILocator { name = uniqueName, type = "TMP_InputField" });
                Assert.AreEqual("TMP_InputField", found.type);
                Assert.AreEqual(tmpInput.GetInstanceID(), found.instanceId);

                UIInteractionOutcome ok = interaction.ExecuteInteraction(found.instanceId, found.path, "set_text", "HeroTMP");
                Assert.IsTrue(ok.success, ok.error);
                PropertyInfo textProp = tmpType.GetProperty("text", BindingFlags.Public | BindingFlags.Instance);
                Assert.IsNotNull(textProp);
                Assert.AreEqual("HeroTMP", textProp.GetValue(tmpInput, null) as string);

                PropertyInfo interactableProp = tmpType.GetProperty("interactable", BindingFlags.Public | BindingFlags.Instance);
                if (interactableProp != null && interactableProp.CanWrite)
                {
                    interactableProp.SetValue(tmpInput, false, null);
                    UIInteractionOutcome nonInteractable = interaction.ExecuteInteraction(found.instanceId, found.path, "set_text", "Blocked");
                    Assert.IsFalse(nonInteractable.success);
                    interactableProp.SetValue(tmpInput, true, null);
                }

                go.SetActive(false);
                UIInteractionOutcome inactive = interaction.ExecuteInteraction(found.instanceId, found.path, "set_text", "Inactive");
                Assert.IsFalse(inactive.success);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(go);
            }
        }

        [Test]
        public void WebSocketServer_UiClickAndSetText_RoundTripsAfterAuthentication()
        {
            SDKSettings settings = CreateSettings(port: 18347, token: "live-ws-token");
            var handler = new MessageHandler(settings, null, new FakeUIDiscoveryProvider(), new FakeUIInteractionProvider());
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
                        Task.Run(async () =>
                        {
                            using (var client = new ClientWebSocket())
                            {
                                await client.ConnectAsync(new Uri("ws://127.0.0.1:18347/gamelifter"), timeoutCts.Token);
                                string authReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-auth\",\"method\":\"authenticate\",\"token\":\"live-ws-token\"}",
                                    timeoutCts.Token);
                                string sessionId = (Protocol10Json.ParseObject(authReply)["result"] as Dictionary<string, object>)["sessionId"] as string;

                                string clickReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-click\",\"method\":\"ui.click\",\"sessionId\":\"" + sessionId + "\",\"locator\":{\"instanceId\":101}}",
                                    timeoutCts.Token);
                                Dictionary<string, object> clickObj = Protocol10Json.ParseObject(clickReply);
                                Assert.AreEqual(true, clickObj["ok"]);
                                Assert.AreEqual(true, (clickObj["result"] as Dictionary<string, object>)["accepted"]);

                                string setReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-settext\",\"method\":\"ui.setText\",\"sessionId\":\"" + sessionId + "\",\"locator\":{\"instanceId\":103},\"value\":\"QA\"}",
                                    timeoutCts.Token);
                                Dictionary<string, object> setObj = Protocol10Json.ParseObject(setReply);
                                Assert.AreEqual(true, setObj["ok"]);
                                Assert.AreEqual(true, (setObj["result"] as Dictionary<string, object>)["accepted"]);
                            }
                        }).GetAwaiter().GetResult();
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

        [Test]
        public void UiSetValueAndInvoke_ValidateInputsAndRouteCorrectly()
        {
            var discovery = new FakeUIDiscoveryProvider();
            var interaction = new FakeUIInteractionProvider();
            var handler = new MessageHandler(CreateSettings(), null, discovery, interaction);
            var session = new ClientSession();

            Dictionary<string, object> auth = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"sv-auth\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}", session));
            var caps = (auth["result"] as Dictionary<string, object>)["capabilities"] as List<object>;
            Assert.IsTrue(caps.Contains("ui.setValue"));
            Assert.IsTrue(caps.Contains("ui.invoke"));

            // Valid ui.setValue
            Dictionary<string, object> setValOk = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"sv-1\",\"method\":\"ui.setValue\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayButton\"},\"value\":\"true\"}", session));
            Assert.AreEqual(true, setValOk["ok"]);
            Assert.AreEqual(true, (setValOk["result"] as Dictionary<string, object>)["accepted"]);
            Assert.AreEqual(UnityUIInteractionProvider.OpSetValue, interaction.LastOperation);
            Assert.AreEqual("true", interaction.LastValue);

            // Empty/whitespace value -> INVALID_REQUEST
            Dictionary<string, object> emptyVal = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"sv-2\",\"method\":\"ui.setValue\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayButton\"},\"value\":\"   \"}", session));
            Assert.IsTrue((emptyVal["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // Valid ui.invoke (registered action)
            Dictionary<string, object> invOk = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"inv-1\",\"method\":\"ui.invoke\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayButton\"},\"action\":\"resetPanel\",\"argumentsJson\":\"{\\\"duration\\\":5}\"}", session));
            Assert.AreEqual(true, invOk["ok"]);
            Assert.AreEqual(true, (invOk["result"] as Dictionary<string, object>)["accepted"]);
            Assert.AreEqual("resetPanel", interaction.LastAction);

            // Unregistered action -> REQUEST_FAILED
            Dictionary<string, object> invUnreg = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"inv-2\",\"method\":\"ui.invoke\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayButton\"},\"action\":\"unregisteredAction\"}", session));
            Assert.IsTrue((invUnreg["error"] as string).StartsWith("REQUEST_FAILED", StringComparison.Ordinal));

            // Invalid action name -> INVALID_REQUEST
            Dictionary<string, object> invBadAction = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"inv-3\",\"method\":\"ui.invoke\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayButton\"},\"action\":\"bad action!\"}", session));
            Assert.IsTrue((invBadAction["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // Malformed argumentsJson -> INVALID_REQUEST
            Dictionary<string, object> invBadJson = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"inv-4\",\"method\":\"ui.invoke\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"PlayButton\"},\"action\":\"resetPanel\",\"argumentsJson\":\"{bad\"}", session));
            Assert.IsTrue((invBadJson["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // Missing and ambiguous targets -> NOT_FOUND / AMBIGUOUS_MATCH
            Dictionary<string, object> invMissing = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"inv-5\",\"method\":\"ui.invoke\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"name\":\"NoSuchElement\"},\"action\":\"resetPanel\"}", session));
            Assert.IsTrue((invMissing["error"] as string).StartsWith("NOT_FOUND", StringComparison.Ordinal));

            Dictionary<string, object> invAmbig = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"inv-6\",\"method\":\"ui.invoke\",\"sessionId\":\"" + session.SessionId + "\",\"locator\":{\"framework\":\"ugui\"},\"action\":\"resetPanel\"}", session));
            Assert.IsTrue((invAmbig["error"] as string).StartsWith("AMBIGUOUS_MATCH", StringComparison.Ordinal));
        }

        [Test]
        public void UnityUIInteractionProvider_SetValue_SupportsToggleSliderDropdownAndValidatesBounds()
        {
            var provider = new UnityUIInteractionProvider();
            var toggleGo = new GameObject("TestToggle_" + Guid.NewGuid().ToString("N"));
            var sliderGo = new GameObject("TestSlider_" + Guid.NewGuid().ToString("N"));
            var dropdownGo = new GameObject("TestDropdown_" + Guid.NewGuid().ToString("N"));

            try
            {
                // Toggle
                var toggle = toggleGo.AddComponent<Toggle>();
                toggle.isOn = false;
                Assert.IsTrue(provider.ExecuteInteraction(toggle.GetInstanceID(), null, "set_value", "true").success);
                Assert.IsTrue(toggle.isOn);
                Assert.IsFalse(provider.ExecuteInteraction(toggle.GetInstanceID(), null, "set_value", "not-a-bool").success);

                toggle.interactable = false;
                Assert.IsFalse(provider.ExecuteInteraction(toggle.GetInstanceID(), null, "set_value", "false").success);
                toggle.interactable = true;

                // Slider
                var slider = sliderGo.AddComponent<Slider>();
                slider.minValue = 0f;
                slider.maxValue = 10f;
                slider.wholeNumbers = true;
                Assert.IsTrue(provider.ExecuteInteraction(slider.GetInstanceID(), null, "set_value", "5").success);
                Assert.AreEqual(5f, slider.value, 0.001f);
                Assert.IsFalse(provider.ExecuteInteraction(slider.GetInstanceID(), null, "set_value", "11").success);
                Assert.IsFalse(provider.ExecuteInteraction(slider.GetInstanceID(), null, "set_value", "3.5").success);

                // Dropdown
                var dropdown = dropdownGo.AddComponent<Dropdown>();
                dropdown.options = new List<Dropdown.OptionData>
                {
                    new Dropdown.OptionData("Low"),
                    new Dropdown.OptionData("High")
                };
                Assert.IsTrue(provider.ExecuteInteraction(dropdown.GetInstanceID(), null, "set_value", "1").success);
                Assert.AreEqual(1, dropdown.value);
                Assert.IsFalse(provider.ExecuteInteraction(dropdown.GetInstanceID(), null, "set_value", "5").success);

                // Inactive control
                dropdownGo.SetActive(false);
                Assert.IsFalse(provider.ExecuteInteraction(dropdown.GetInstanceID(), null, "set_value", "0").success);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(toggleGo);
                UnityEngine.Object.DestroyImmediate(sliderGo);
                UnityEngine.Object.DestroyImmediate(dropdownGo);
            }
        }

        [Test]
        public void UnityUIInteractionProvider_InvokeAction_ExecutesOnlyRegisteredScopedActions()
        {
            var provider = new UnityUIInteractionProvider();
            var goA = new GameObject("InvokeTargetA_" + Guid.NewGuid().ToString("N"));
            var goB = new GameObject("InvokeTargetB_" + Guid.NewGuid().ToString("N"));

            try
            {
                var btnA = goA.AddComponent<Button>();
                var btnB = goB.AddComponent<Button>();
                string capturedArgs = null;

                provider.RegisterAction(btnA.GetInstanceID(), "customPing", (id, path, action, args) =>
                {
                    capturedArgs = args;
                    return UIInteractionOutcome.CreateSuccess(action, path, id, path, "Executed");
                });

                // Registered target succeeds
                UIInteractionOutcome ok = provider.InvokeAction(btnA.GetInstanceID(), null, "customPing", "{\"k\":1}");
                Assert.IsTrue(ok.success);
                Assert.AreEqual("{\"k\":1}", capturedArgs);

                // Unrelated target B fails even with same action name (scoped, not global)
                Assert.IsFalse(provider.InvokeAction(btnB.GetInstanceID(), null, "customPing", "{}").success);

                // Non-interactable / inactive target fails
                btnA.interactable = false;
                Assert.IsFalse(provider.InvokeAction(btnA.GetInstanceID(), null, "customPing", "{}").success);
                btnA.interactable = true;

                goA.SetActive(false);
                Assert.IsFalse(provider.InvokeAction(btnA.GetInstanceID(), null, "customPing", "{}").success);
                goA.SetActive(true);

                // Unregister removes action cleanly
                Assert.IsTrue(provider.UnregisterAction(btnA.GetInstanceID(), "customPing"));
                Assert.IsFalse(provider.InvokeAction(btnA.GetInstanceID(), null, "customPing", "{}").success);
            }
            finally
            {
                UnityEngine.Object.DestroyImmediate(goA);
                UnityEngine.Object.DestroyImmediate(goB);
            }
        }

        [Test]
        public void WebSocketServer_UiSetValueAndInvoke_RoundTripsAfterAuthentication()
        {
            SDKSettings settings = CreateSettings(port: 18348, token: "live-ws-token");
            var handler = new MessageHandler(settings, null, new FakeUIDiscoveryProvider(), new FakeUIInteractionProvider());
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
                        Task.Run(async () =>
                        {
                            using (var client = new ClientWebSocket())
                            {
                                await client.ConnectAsync(new Uri("ws://127.0.0.1:18348/gamelifter"), timeoutCts.Token);
                                string authReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-auth\",\"method\":\"authenticate\",\"token\":\"live-ws-token\"}",
                                    timeoutCts.Token);
                                string sessionId = (Protocol10Json.ParseObject(authReply)["result"] as Dictionary<string, object>)["sessionId"] as string;

                                string setValReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-setval\",\"method\":\"ui.setValue\",\"sessionId\":\"" + sessionId + "\",\"locator\":{\"instanceId\":101},\"value\":\"true\"}",
                                    timeoutCts.Token);
                                Dictionary<string, object> setValObj = Protocol10Json.ParseObject(setValReply);
                                Assert.AreEqual(true, setValObj["ok"]);
                                Assert.AreEqual(true, (setValObj["result"] as Dictionary<string, object>)["accepted"]);

                                string invokeReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-invoke\",\"method\":\"ui.invoke\",\"sessionId\":\"" + sessionId + "\",\"locator\":{\"instanceId\":101},\"action\":\"resetPanel\",\"argumentsJson\":\"{}\"}",
                                    timeoutCts.Token);
                                Dictionary<string, object> invokeObj = Protocol10Json.ParseObject(invokeReply);
                                Assert.AreEqual(true, invokeObj["ok"]);
                                Assert.AreEqual(true, (invokeObj["result"] as Dictionary<string, object>)["accepted"]);
                            }
                        }).GetAwaiter().GetResult();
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

        [Test]
        public void GameLogService_AssignsSequencesPaginatesDetectsGapsAndRedactsTokens()
        {
            using (var logService = new GameLogService(maxCapacity: 3))
            {
                logService.AddLog(GameLogService.LevelInfo, "first {\"token\":\"secret-1\"}", GameLogService.SourceSDK);
                logService.AddLog(GameLogService.LevelWarning, "second", GameLogService.SourceGame);
                logService.AddLog(GameLogService.LevelError, "third", GameLogService.SourceGame);

                // Page 1 (limit=2) -> seq 1, 2, hasMore=true
                SequencedLogPage p1 = logService.GetLogsAfter(0, 2);
                Assert.AreEqual(2, p1.entries.Length);
                Assert.AreEqual(1L, p1.entries[0].sequence);
                Assert.AreEqual(2L, p1.entries[1].sequence);
                Assert.IsFalse(p1.entries[0].message.Contains("secret-1"));
                Assert.IsTrue(p1.entries[0].message.Contains("[REDACTED]"));
                Assert.IsFalse(string.IsNullOrEmpty(p1.entries[0].utc));
                Assert.IsTrue(p1.hasMore);
                Assert.IsFalse(p1.gap);
                Assert.AreEqual(2L, p1.nextSequence);

                // Overflow buffer (capacity=3) -> evicts seq 1 and seq 2
                logService.AddLog(GameLogService.LevelInfo, "fourth", GameLogService.SourceGame);
                logService.AddLog(GameLogService.LevelInfo, "fifth", GameLogService.SourceGame);

                SequencedLogPage gapPage = logService.GetLogsAfter(0, 10);
                Assert.IsTrue(gapPage.gap);
                Assert.AreEqual(3L, gapPage.firstAvailableSequence);
                Assert.AreEqual(5L, gapPage.lastSequence);
                Assert.AreEqual(3, gapPage.entries.Length);
                Assert.AreEqual(3L, gapPage.entries[0].sequence);
                Assert.IsFalse(gapPage.hasMore);
            }
        }

        [Test]
        public void LogsGetAndSubscribe_ValidateAuthParamsCapabilitiesAndTokenRedaction()
        {
            using (var logService = new GameLogService())
            {
                logService.AddLog(GameLogService.LevelInfo, "boot {\"token\":\"boot-secret\"}", GameLogService.SourceSDK);
                var handler = new MessageHandler(CreateSettings(), null, null, null, logService);
                var session = new ClientSession();

                // Unauthenticated rejected
                Dictionary<string, object> unauthGet = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"lg-0\",\"method\":\"logs.get\",\"afterSequence\":0,\"limit\":10}", session));
                Assert.IsTrue((unauthGet["error"] as string).StartsWith("UNAUTHORIZED", StringComparison.Ordinal));

                Dictionary<string, object> unauthSub = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"ls-0\",\"method\":\"logs.subscribe\",\"afterSequence\":0}", session));
                Assert.IsTrue((unauthSub["error"] as string).StartsWith("UNAUTHORIZED", StringComparison.Ordinal));

                // Authenticate and verify capabilities
                Dictionary<string, object> auth = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"lg-auth\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}", session));
                var caps = (auth["result"] as Dictionary<string, object>)["capabilities"] as List<object>;
                Assert.IsTrue(caps.Contains("logs.get"));
                Assert.IsTrue(caps.Contains("logs.subscribe"));

                // Invalid afterSequence and limit
                Dictionary<string, object> negSeq = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"lg-1\",\"method\":\"logs.get\",\"afterSequence\":-1,\"limit\":10}", session));
                Assert.IsTrue((negSeq["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

                Dictionary<string, object> zeroLimit = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"lg-2\",\"method\":\"logs.get\",\"afterSequence\":0,\"limit\":0}", session));
                Assert.IsTrue((zeroLimit["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

                Dictionary<string, object> overLimit = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"lg-3\",\"method\":\"logs.get\",\"afterSequence\":0,\"limit\":65}", session));
                Assert.IsTrue((overLimit["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

                // Valid logs.get
                Dictionary<string, object> getOk = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"lg-4\",\"method\":\"logs.get\",\"afterSequence\":0,\"limit\":32}", session));
                Assert.AreEqual(true, getOk["ok"]);
                var page = getOk["result"] as Dictionary<string, object>;
                var entries = page["entries"] as List<object>;
                Assert.GreaterOrEqual(entries.Count, 1);
                Assert.IsFalse(((entries[0] as Dictionary<string, object>)["message"] as string).Contains("boot-secret"));

                // Valid logs.subscribe (idempotent re-subscribe)
                Dictionary<string, object> subOk = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"ls-1\",\"method\":\"logs.subscribe\",\"afterSequence\":1}", session));
                Assert.AreEqual(true, subOk["ok"]);
                Assert.AreEqual(true, (subOk["result"] as Dictionary<string, object>)["accepted"]);
                Assert.IsTrue(session.IsLogSubscribed);
                Assert.AreEqual(1L, session.LastSentLogSequence);

                Dictionary<string, object> subAgain = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"ls-2\",\"method\":\"logs.subscribe\",\"afterSequence\":2}", session));
                Assert.AreEqual(true, subAgain["ok"]);
                Assert.AreEqual(2L, session.LastSentLogSequence);
            }
        }

        [Test]
        public void WebSocketServer_LogsSubscribe_StreamsEventsSafelyWithConcurrentWritesAndDisconnectCleanup()
        {
            SDKSettings settings = CreateSettings(port: 18349, token: "live-ws-token");
            using (var logService = new GameLogService())
            {
                var handler = new MessageHandler(settings, null, null, null, logService);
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
                            Task.Run(async () =>
                            {
                                using (var client = new ClientWebSocket())
                                {
                                    await client.ConnectAsync(new Uri("ws://127.0.0.1:18349/gamelifter"), timeoutCts.Token);
                                    await SendAndReceiveResponseByIdAsync(
                                        client,
                                        "{\"id\":\"ws-auth\",\"method\":\"authenticate\",\"token\":\"live-ws-token\"}",
                                        "ws-auth",
                                        timeoutCts.Token);

                                    string subReply = await SendAndReceiveResponseByIdAsync(
                                        client,
                                        "{\"id\":\"ws-sub\",\"method\":\"logs.subscribe\",\"afterSequence\":0}",
                                        "ws-sub",
                                        timeoutCts.Token);
                                    Assert.AreEqual(true, Protocol10Json.ParseObject(subReply)["ok"]);

                                    logService.AddLog(GameLogService.LevelInfo, "streamed-entry-1", GameLogService.SourceGame);

                                    // Interleave a ping while log push is also active (exercises WriteLock)
                                    await SendAndReceiveTextAsync(client, "{\"id\":\"ws-ping\",\"method\":\"ping\"}", timeoutCts.Token);

                                    bool receivedLogEvent = false;
                                    var buf = new byte[8192];
                                    DateTime deadline = DateTime.UtcNow.AddSeconds(3);
                                    while (!receivedLogEvent && DateTime.UtcNow < deadline)
                                    {
                                        var receiveTask = client.ReceiveAsync(new ArraySegment<byte>(buf), timeoutCts.Token);
                                        if (await Task.WhenAny(receiveTask, Task.Delay(100)) == receiveTask)
                                        {
                                            WebSocketReceiveResult res = await receiveTask;
                                            if (res.MessageType == WebSocketMessageType.Text)
                                            {
                                                string msg = Encoding.UTF8.GetString(buf, 0, res.Count);
                                                Dictionary<string, object> obj = Protocol10Json.ParseObject(msg);
                                                if (obj.TryGetValue("eventName", out object evtName) && string.Equals(evtName as string, "logs", StringComparison.Ordinal))
                                                {
                                                    receivedLogEvent = true;
                                                }
                                            }
                                        }
                                    }
                                    // Note: if the log event arrived before ping's response, SendAndReceiveTextAsync already consumed 1 frame;
                                    // emit one more log after ping to deterministically observe the push frame.
                                    if (!receivedLogEvent)
                                    {
                                        logService.AddLog(GameLogService.LevelInfo, "streamed-entry-2", GameLogService.SourceGame);
                                        WebSocketReceiveResult res2 = await client.ReceiveAsync(new ArraySegment<byte>(buf), timeoutCts.Token);
                                        string msg2 = Encoding.UTF8.GetString(buf, 0, res2.Count);
                                        Dictionary<string, object> obj2 = Protocol10Json.ParseObject(msg2);
                                        Assert.AreEqual("logs", obj2["eventName"]);
                                        receivedLogEvent = true;
                                    }
                                    Assert.IsTrue(receivedLogEvent);
                                }

                                // After client disconnects, emitting more logs must not throw during ProcessMainThreadQueue
                                await Task.Delay(50);
                                logService.AddLog(GameLogService.LevelInfo, "after-disconnect", GameLogService.SourceGame);
                                await Task.Delay(50);
                            }).GetAwaiter().GetResult();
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
        }

        [Test]
        public void LogsSubscribe_CursorRewindDuringInFlightSend_DoesNotOverwriteNewCursor()
        {
            using (var logService = new GameLogService())
            {
                logService.AddLog(GameLogService.LevelInfo, "entry-1", GameLogService.SourceGame);
                logService.AddLog(GameLogService.LevelInfo, "entry-2", GameLogService.SourceGame);

                var handler = new MessageHandler(CreateSettings(), null, null, null, logService);
                var session = new ClientSession { IsAuthenticated = true, SessionId = "sess-rewind" };

                // Initial subscription at afterSequence=0 (generation 1)
                handler.ProcessRawMessage("{\"id\":\"sub-1\",\"method\":\"logs.subscribe\",\"afterSequence\":0}", session);
                long initialGen;
                lock (session.LogSubscriptionLock)
                {
                    initialGen = session.LogSubscriptionGeneration;
                    session.IsLogSendInFlight = true;
                }
                string firstBatch = handler.TryBuildLogPushEventJson(session, out long firstBatchSeq);
                Assert.IsNotNull(firstBatch);
                Assert.AreEqual(2L, firstBatchSeq);

                // Client re-subscribes with a rewound cursor (afterSequence=1) while generation 1 send is still in flight
                handler.ProcessRawMessage("{\"id\":\"sub-2\",\"method\":\"logs.subscribe\",\"afterSequence\":1}", session);
                Assert.AreEqual(1L, session.LastSentLogSequence);
                Assert.Greater(session.LogSubscriptionGeneration, initialGen);

                // Simulate completion of stale generation-1 send: cursor must NOT advance to 2
                lock (session.LogSubscriptionLock)
                {
                    if (session.IsLogSubscribed &&
                        session.LogSubscriptionGeneration == initialGen &&
                        firstBatchSeq > session.LastSentLogSequence)
                    {
                        session.LastSentLogSequence = firstBatchSeq;
                    }
                    session.IsLogSendInFlight = false;
                }
                Assert.AreEqual(1L, session.LastSentLogSequence);

                // Next push on new generation delivers from cursor 1 (entry-2)
                string resumedBatch = handler.TryBuildLogPushEventJson(session, out long resumedSeq);
                Assert.IsNotNull(resumedBatch);
                Assert.AreEqual(2L, resumedSeq);
            }
        }

        [Test]
        public void LogsUnsubscribe_HandlesPreSubscribeInFlightAndMultiClientIsolation()
        {
            using (var logService = new GameLogService())
            {
                logService.AddLog(GameLogService.LevelInfo, "entry-1", GameLogService.SourceGame);
                var handler = new MessageHandler(CreateSettings(), null, null, null, logService);

                var sessionA = new ClientSession();
                var sessionB = new ClientSession();

                // Unauthenticated rejected
                Dictionary<string, object> unauth = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"unsub-0\",\"method\":\"logs.unsubscribe\"}", sessionA));
                Assert.IsTrue((unauth["error"] as string).StartsWith("UNAUTHORIZED", StringComparison.Ordinal));

                // Authenticate both clients and check capability advertisement
                Dictionary<string, object> authA = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"auth-a\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}", sessionA));
                var capsA = (authA["result"] as Dictionary<string, object>)["capabilities"] as List<object>;
                Assert.IsTrue(capsA.Contains("logs.unsubscribe"));

                handler.ProcessRawMessage("{\"id\":\"auth-b\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}", sessionB);

                // Unsubscribe before subscribing -> succeeds, does not close connection
                Dictionary<string, object> preUnsub = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"unsub-1\",\"method\":\"logs.unsubscribe\"}", sessionA));
                Assert.AreEqual(true, preUnsub["ok"]);
                Assert.AreEqual(true, (preUnsub["result"] as Dictionary<string, object>)["accepted"]);
                Assert.IsFalse(sessionA.IsLogSubscribed);
                Assert.IsFalse(sessionA.ShouldCloseConnection);

                // Subscribe both A and B
                handler.ProcessRawMessage("{\"id\":\"sub-a\",\"method\":\"logs.subscribe\",\"afterSequence\":0}", sessionA);
                handler.ProcessRawMessage("{\"id\":\"sub-b\",\"method\":\"logs.subscribe\",\"afterSequence\":0}", sessionB);
                Assert.IsTrue(sessionA.IsLogSubscribed);
                Assert.IsTrue(sessionB.IsLogSubscribed);

                // Simulate in-flight send on A, then unsubscribe A
                long genBeforeUnsub;
                lock (sessionA.LogSubscriptionLock)
                {
                    genBeforeUnsub = sessionA.LogSubscriptionGeneration;
                    sessionA.IsLogSendInFlight = true;
                }
                Dictionary<string, object> unsubA = Protocol10Json.ParseObject(
                    handler.ProcessRawMessage("{\"id\":\"unsub-2\",\"method\":\"logs.unsubscribe\"}", sessionA));
                Assert.AreEqual(true, unsubA["ok"]);
                Assert.IsFalse(sessionA.IsLogSubscribed);
                Assert.IsFalse(sessionA.ShouldCloseConnection);

                // Stale in-flight send completion cannot advance cursor or re-enable subscription
                lock (sessionA.LogSubscriptionLock)
                {
                    if (sessionA.IsLogSubscribed && sessionA.LogSubscriptionGeneration == genBeforeUnsub)
                    {
                        sessionA.LastSentLogSequence = 1L;
                    }
                    sessionA.IsLogSendInFlight = false;
                }
                Assert.IsFalse(sessionA.IsLogSubscribed);
                Assert.AreEqual(0L, sessionA.LastSentLogSequence);
                Assert.IsNull(handler.TryBuildLogPushEventJson(sessionA, out _));

                // Client B remains subscribed and unaffected
                Assert.IsTrue(sessionB.IsLogSubscribed);
                Assert.IsNotNull(handler.TryBuildLogPushEventJson(sessionB, out long seqB));
                Assert.GreaterOrEqual(seqB, 1L);
                Assert.AreEqual(logService.GetLogsAfter(0, 64).lastSequence, seqB);
            }
        }

        [Test]
        public void CommandsList_HandlesAuthEmptyRegistryAndRegisteredCommands()
        {
            var registry = new CustomCommandRegistry();
            var handler = new MessageHandler(CreateSettings(), null, null, null, null, registry);
            var session = new ClientSession();

            // Unauthenticated rejected
            Dictionary<string, object> unauth = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"cmd-0\",\"method\":\"commands.list\"}", session));
            Assert.IsTrue((unauth["error"] as string).StartsWith("UNAUTHORIZED", StringComparison.Ordinal));

            // Authenticate and check capability
            Dictionary<string, object> auth = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"cmd-auth\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}", session));
            var caps = (auth["result"] as Dictionary<string, object>)["capabilities"] as List<object>;
            Assert.IsTrue(caps.Contains("commands.list"));

            // Empty registry
            Dictionary<string, object> emptyList = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"cmd-1\",\"method\":\"commands.list\"}", session));
            Assert.AreEqual(true, emptyList["ok"]);
            var emptyCommands = (emptyList["result"] as Dictionary<string, object>)["commands"] as List<object>;
            Assert.IsNotNull(emptyCommands);
            Assert.AreEqual(0, emptyCommands.Count);

            // Registered commands (returned sorted)
            registry.RegisterCommand("zeta.cmd", ctx => CustomCommandResult.Success());
            registry.RegisterCommand("alpha.cmd", ctx => CustomCommandResult.Success());

            Dictionary<string, object> populatedList = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"cmd-2\",\"method\":\"commands.list\"}", session));
            Assert.AreEqual(true, populatedList["ok"]);
            var commands = (populatedList["result"] as Dictionary<string, object>)["commands"] as List<object>;
            Assert.AreEqual(2, commands.Count);
            Assert.AreEqual("alpha.cmd", commands[0]);
            Assert.AreEqual("zeta.cmd", commands[1]);

            // Null registry -> PROVIDER_UNAVAILABLE
            var noRegistryHandler = new MessageHandler(CreateSettings());
            Dictionary<string, object> noReg = Protocol10Json.ParseObject(
                noRegistryHandler.ProcessRawMessage("{\"id\":\"cmd-3\",\"method\":\"commands.list\"}", session));
            Assert.IsTrue((noReg["error"] as string).StartsWith("PROVIDER_UNAVAILABLE", StringComparison.Ordinal));
        }

        [Test]
        public void WebSocketServer_LogsUnsubscribeAndCommandsList_RoundTripSafely()
        {
            SDKSettings settings = CreateSettings(port: 18350, token: "live-ws-token");
            using (var logService = new GameLogService())
            {
                var registry = new CustomCommandRegistry();
                registry.RegisterCommand("debug.ping", ctx => CustomCommandResult.Success("pong"));

                var handler = new MessageHandler(settings, null, null, null, logService, registry);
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
                            Task.Run(async () =>
                            {
                                using (var client = new ClientWebSocket())
                                {
                                    await client.ConnectAsync(new Uri("ws://127.0.0.1:18350/gamelifter"), timeoutCts.Token);
                                    await SendAndReceiveResponseByIdAsync(
                                        client,
                                        "{\"id\":\"ws-auth\",\"method\":\"authenticate\",\"token\":\"live-ws-token\"}",
                                        "ws-auth",
                                        timeoutCts.Token);

                                    string subReply = await SendAndReceiveResponseByIdAsync(
                                        client,
                                        "{\"id\":\"ws-sub\",\"method\":\"logs.subscribe\",\"afterSequence\":0}",
                                        "ws-sub",
                                        timeoutCts.Token);
                                    Assert.AreEqual(true, Protocol10Json.ParseObject(subReply)["ok"]);

                                    string unsubReply = await SendAndReceiveResponseByIdAsync(
                                        client,
                                        "{\"id\":\"ws-unsub\",\"method\":\"logs.unsubscribe\"}",
                                        "ws-unsub",
                                        timeoutCts.Token);
                                    Dictionary<string, object> unsubObj = Protocol10Json.ParseObject(unsubReply);
                                    Assert.AreEqual(true, unsubObj["ok"]);
                                    Assert.AreEqual(true, (unsubObj["result"] as Dictionary<string, object>)["accepted"]);

                                    // Connection remains open for subsequent commands.list
                                    string listReply = await SendAndReceiveResponseByIdAsync(
                                        client,
                                        "{\"id\":\"ws-list\",\"method\":\"commands.list\"}",
                                        "ws-list",
                                        timeoutCts.Token);
                                    Dictionary<string, object> listObj = Protocol10Json.ParseObject(listReply);
                                    Assert.AreEqual(true, listObj["ok"]);
                                    var cmds = (listObj["result"] as Dictionary<string, object>)["commands"] as List<object>;
                                    Assert.AreEqual(1, cmds.Count);
                                    Assert.AreEqual("debug.ping", cmds[0]);
                                }
                            }).GetAwaiter().GetResult();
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
        }

        [Test]
        public void CommandsDescribeAndExecute_ValidateAuthSchemasErrorsAndExecution()
        {
            var registry = new CustomCommandRegistry();
            registry.RegisterCommand(
                "qa.getScore",
                ctx => CustomCommandResult.Success("{\"score\":42,\"args\":" + ctx.parameters + "}"),
                description: "Returns current score",
                readOnly: true,
                argumentsSchemaJson: "{\"type\":\"object\"}",
                resultSchemaJson: "{\"type\":\"object\"}");
            registry.RegisterCommand(
                "qa.failCmd",
                ctx => CustomCommandResult.Failure("Simulated failure"));

            var handler = new MessageHandler(CreateSettings(), null, null, null, null, registry);
            var session = new ClientSession();

            // 1. Unauthenticated rejected
            Dictionary<string, object> unauthDesc = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"cd-0\",\"method\":\"commands.describe\"}", session));
            Assert.IsTrue((unauthDesc["error"] as string).StartsWith("UNAUTHORIZED", StringComparison.Ordinal));

            Dictionary<string, object> unauthExec = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ce-0\",\"method\":\"commands.execute\",\"command\":\"qa.getScore\"}", session));
            Assert.IsTrue((unauthExec["error"] as string).StartsWith("UNAUTHORIZED", StringComparison.Ordinal));

            // 2. Authenticate and check capabilities
            Dictionary<string, object> auth = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"c-auth\",\"method\":\"authenticate\",\"token\":\"test-secret-token\"}", session));
            var caps = (auth["result"] as Dictionary<string, object>)["capabilities"] as List<object>;
            Assert.IsTrue(caps.Contains("commands.describe"));
            Assert.IsTrue(caps.Contains("commands.execute"));

            // 3. Describe all commands
            Dictionary<string, object> descAll = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"cd-1\",\"method\":\"commands.describe\"}", session));
            Assert.AreEqual(true, descAll["ok"]);
            var descList = (descAll["result"] as Dictionary<string, object>)["commands"] as List<object>;
            Assert.AreEqual(2, descList.Count);
            var scoreDesc = descList[1] as Dictionary<string, object>;
            Assert.AreEqual("qa.getScore", scoreDesc["name"]);
            Assert.AreEqual("Returns current score", scoreDesc["description"]);
            Assert.AreEqual(true, scoreDesc["readOnly"]);
            Assert.AreEqual("{\"type\":\"object\"}", scoreDesc["argumentsSchemaJson"]);

            // 4. Describe unknown command (with filter) -> NOT_FOUND
            Dictionary<string, object> descUnknown = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"cd-2\",\"method\":\"commands.describe\",\"command\":\"qa.missing\"}", session));
            Assert.IsTrue((descUnknown["error"] as string).StartsWith("NOT_FOUND", StringComparison.Ordinal));

            // 5. Execute registered command successfully
            Dictionary<string, object> execOk = Protocol10Json.ParseObject(
                handler.ProcessRawMessage(
                    "{\"id\":\"ce-1\",\"method\":\"commands.execute\",\"sessionId\":\"" + session.SessionId + "\",\"command\":\"qa.getScore\",\"argumentsJson\":\"{\\\"mode\\\":\\\"fast\\\"}\"}",
                    session));
            Assert.AreEqual(true, execOk["ok"]);
            string val = (execOk["result"] as Dictionary<string, object>)["value"] as string;
            Assert.IsTrue(val.Contains("\"score\":42"));
            Assert.IsTrue(val.Contains("\"mode\":\"fast\""));

            // 6. Execute unknown command -> NOT_FOUND
            Dictionary<string, object> execUnknown = Protocol10Json.ParseObject(
                handler.ProcessRawMessage(
                    "{\"id\":\"ce-2\",\"method\":\"commands.execute\",\"sessionId\":\"" + session.SessionId + "\",\"command\":\"qa.missing\"}",
                    session));
            Assert.IsTrue((execUnknown["error"] as string).StartsWith("NOT_FOUND", StringComparison.Ordinal));

            // 7. Invalid command name, missing sessionId, and malformed argumentsJson -> INVALID_REQUEST
            Dictionary<string, object> execNoSess = Protocol10Json.ParseObject(
                handler.ProcessRawMessage("{\"id\":\"ce-3\",\"method\":\"commands.execute\",\"command\":\"qa.getScore\"}", session));
            Assert.IsTrue((execNoSess["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            Dictionary<string, object> execBadCmd = Protocol10Json.ParseObject(
                handler.ProcessRawMessage(
                    "{\"id\":\"ce-4\",\"method\":\"commands.execute\",\"sessionId\":\"" + session.SessionId + "\",\"command\":\"bad cmd!\"}",
                    session));
            Assert.IsTrue((execBadCmd["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            Dictionary<string, object> execBadArgs = Protocol10Json.ParseObject(
                handler.ProcessRawMessage(
                    "{\"id\":\"ce-5\",\"method\":\"commands.execute\",\"sessionId\":\"" + session.SessionId + "\",\"command\":\"qa.getScore\",\"argumentsJson\":\"{broken\"}",
                    session));
            Assert.IsTrue((execBadArgs["error"] as string).StartsWith("INVALID_REQUEST", StringComparison.Ordinal));

            // 8. Execution failure -> REQUEST_FAILED
            Dictionary<string, object> execFail = Protocol10Json.ParseObject(
                handler.ProcessRawMessage(
                    "{\"id\":\"ce-6\",\"method\":\"commands.execute\",\"sessionId\":\"" + session.SessionId + "\",\"command\":\"qa.failCmd\"}",
                    session));
            Assert.IsTrue((execFail["error"] as string).StartsWith("REQUEST_FAILED", StringComparison.Ordinal));

            // 9. Unavailable provider -> PROVIDER_UNAVAILABLE
            var noRegHandler = new MessageHandler(CreateSettings());
            Dictionary<string, object> noReg = Protocol10Json.ParseObject(
                noRegHandler.ProcessRawMessage("{\"id\":\"ce-7\",\"method\":\"commands.describe\"}", session));
            Assert.IsTrue((noReg["error"] as string).StartsWith("PROVIDER_UNAVAILABLE", StringComparison.Ordinal));
        }

        [Test]
        public void WebSocketServer_CommandsDescribeAndExecute_RoundTripOnMainThread()
        {
            SDKSettings settings = CreateSettings(port: 18351, token: "live-ws-token");
            var registry = new CustomCommandRegistry();
            int handlerThreadId = -1;
            int pumpThreadId = -1;

            registry.RegisterCommand(
                "qa.echoThread",
                ctx =>
                {
                    handlerThreadId = Thread.CurrentThread.ManagedThreadId;
                    return CustomCommandResult.Success("ok");
                },
                description: "Echoes thread",
                readOnly: true);

            var handler = new MessageHandler(settings, null, null, null, null, registry);
            using (var manager = new ConnectionManager(settings, handler))
            {
                manager.StartServer();
                using (var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10)))
                using (var pumpCts = new CancellationTokenSource())
                {
                    var pumpThread = new Thread(() =>
                    {
                        pumpThreadId = Thread.CurrentThread.ManagedThreadId;
                        while (!pumpCts.IsCancellationRequested)
                        {
                            manager.ProcessMainThreadQueue();
                            Thread.Sleep(5);
                        }
                    });
                    pumpThread.IsBackground = true;
                    pumpThread.Start();

                    try
                    {
                        Task.Run(async () =>
                        {
                            using (var client = new ClientWebSocket())
                            {
                                await client.ConnectAsync(new Uri("ws://127.0.0.1:18351/gamelifter"), timeoutCts.Token);
                                string authReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-auth\",\"method\":\"authenticate\",\"token\":\"live-ws-token\"}",
                                    timeoutCts.Token);
                                string sessionId = (Protocol10Json.ParseObject(authReply)["result"] as Dictionary<string, object>)["sessionId"] as string;

                                string descReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-desc\",\"method\":\"commands.describe\"}",
                                    timeoutCts.Token);
                                Dictionary<string, object> descObj = Protocol10Json.ParseObject(descReply);
                                Assert.AreEqual(true, descObj["ok"]);
                                var cmds = (descObj["result"] as Dictionary<string, object>)["commands"] as List<object>;
                                Assert.AreEqual(1, cmds.Count);
                                Assert.AreEqual("qa.echoThread", (cmds[0] as Dictionary<string, object>)["name"]);

                                string execReply = await SendAndReceiveTextAsync(
                                    client,
                                    "{\"id\":\"ws-exec\",\"method\":\"commands.execute\",\"sessionId\":\"" + sessionId + "\",\"command\":\"qa.echoThread\",\"argumentsJson\":\"{}\"}",
                                    timeoutCts.Token);
                                Dictionary<string, object> execObj = Protocol10Json.ParseObject(execReply);
                                Assert.AreEqual(true, execObj["ok"]);
                                Assert.AreEqual("ok", (execObj["result"] as Dictionary<string, object>)["value"]);
                                Assert.AreEqual(pumpThreadId, handlerThreadId);
                            }
                        }).GetAwaiter().GetResult();
                    }
                    finally
                    {
                        pumpCts.Cancel();
                        pumpThread.Join(TimeSpan.FromSeconds(5));
                        manager.StopServer();
                    }
                }
            }
        }

        [Test]
        public void LogsGetAndPush_SplitLargeLogBatchesUnderByteLimit_WithoutDroppingEntries()
        {
            using (var logService = new GameLogService(maxCapacity: 100))
            {
                string bigChunk = new string('L', 50 * 1024); // ~50 KB per entry
                for (int i = 0; i < 20; i++)
                {
                    logService.AddLog(GameLogService.LevelInfo, "entry-" + i + "-" + bigChunk, GameLogService.SourceGame);
                }

                var handler = new MessageHandler(CreateSettings(), null, null, null, logService);
                var session = new ClientSession { IsAuthenticated = true, SessionId = "sess-big" };

                // Paginate via logs.get: no single response may exceed 1 MB (and should stay <= MaxOutgoingLogBatchBytes)
                var recoveredSequences = new List<long>();
                long cursor = 0;
                int pageCount = 0;
                while (true)
                {
                    string rawResp = handler.ProcessRawMessage(
                        "{\"id\":\"big-" + pageCount + "\",\"method\":\"logs.get\",\"afterSequence\":" + cursor + ",\"limit\":64}",
                        session);
                    Assert.Less(Encoding.UTF8.GetByteCount(rawResp), 1024 * 1024);

                    Dictionary<string, object> resp = Protocol10Json.ParseObject(rawResp);
                    Assert.AreEqual(true, resp["ok"]);
                    var page = resp["result"] as Dictionary<string, object>;
                    var entries = page["entries"] as List<object>;
                    for (int i = 0; i < entries.Count; i++)
                    {
                        recoveredSequences.Add((long)(entries[i] as Dictionary<string, object>)["sequence"]);
                    }

                    pageCount++;
                    if (!(bool)page["hasMore"])
                    {
                        break;
                    }
                    cursor = (long)page["nextSequence"];
                }

                Assert.Greater(pageCount, 1, "Expected 1 MB of logs to be split across multiple pages.");
                Assert.AreEqual(20, recoveredSequences.Count, "All 20 log entries must be recovered without dropping.");

                // Also verify TryBuildLogPushEventJson splits push batches under 1 MB
                handler.ProcessRawMessage("{\"id\":\"sub-big\",\"method\":\"logs.subscribe\",\"afterSequence\":0}", session);
                int pushCount = 0;
                var pushedSequences = new List<long>();
                while (true)
                {
                    string pushJson = handler.TryBuildLogPushEventJson(session, out long batchLastSeq);
                    if (pushJson == null)
                    {
                        break;
                    }
                    Assert.Less(Encoding.UTF8.GetByteCount(pushJson), 1024 * 1024);
                    var pushObj = Protocol10Json.ParseObject(pushJson);
                    var data = pushObj["data"] as Dictionary<string, object>;
                    var entries = data["entries"] as List<object>;
                    for (int i = 0; i < entries.Count; i++)
                    {
                        pushedSequences.Add((long)(entries[i] as Dictionary<string, object>)["sequence"]);
                    }
                    session.LastSentLogSequence = batchLastSeq;
                    pushCount++;
                }

                Assert.Greater(pushCount, 1);
                Assert.AreEqual(20, pushedSequences.Count);
            }
        }

        [Test]
        public void LogsGetAndPush_TruncateOversizedSingleEntry_ToFitWebSocketFrameLimit()
        {
            using (var logService = new GameLogService())
            {
                string hugeMessage = new string('M', 1200 * 1024); // ~1.2 MB single entry
                logService.AddLog(GameLogService.LevelError, hugeMessage, GameLogService.SourceGame);

                var handler = new MessageHandler(CreateSettings(), null, null, null, logService);
                var session = new ClientSession { IsAuthenticated = true, SessionId = "sess-huge" };

                string getResp = handler.ProcessRawMessage("{\"id\":\"huge-1\",\"method\":\"logs.get\",\"afterSequence\":0,\"limit\":10}", session);
                Assert.Less(Encoding.UTF8.GetByteCount(getResp), 1024 * 1024);
                var entries = ((Protocol10Json.ParseObject(getResp)["result"] as Dictionary<string, object>)["entries"] as List<object>);
                Assert.AreEqual(1, entries.Count);
                string msg = (entries[0] as Dictionary<string, object>)["message"] as string;
                Assert.IsTrue(msg.EndsWith("...[TRUNCATED]", StringComparison.Ordinal));

                handler.ProcessRawMessage("{\"id\":\"sub-huge\",\"method\":\"logs.subscribe\",\"afterSequence\":0}", session);
                string pushJson = handler.TryBuildLogPushEventJson(session, out long batchSeq);
                Assert.IsNotNull(pushJson);
                Assert.Less(Encoding.UTF8.GetByteCount(pushJson), 1024 * 1024);
                Assert.AreEqual(1L, batchSeq);
            }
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

        private static async Task<string> SendAndReceiveResponseByIdAsync(ClientWebSocket client, string text, string expectedId, CancellationToken ct)
        {
            byte[] outBytes = Encoding.UTF8.GetBytes(text);
            await client.SendAsync(new ArraySegment<byte>(outBytes), WebSocketMessageType.Text, true, ct);

            var buffer = new byte[8192];
            while (true)
            {
                WebSocketReceiveResult result = await client.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                string message = Encoding.UTF8.GetString(buffer, 0, result.Count);
                Dictionary<string, object> parsed = Protocol10Json.ParseObject(message);
                if (parsed.TryGetValue("id", out object idObj) &&
                    string.Equals(idObj as string, expectedId, StringComparison.Ordinal))
                {
                    return message;
                }
            }
        }
    }
}
