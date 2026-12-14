using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading;
using UnityEngine;

namespace GameLifter.SDK
{
    /// <summary>
    /// Serializable data transfer object representing a single captured log entry
    /// from either the GameLifter SDK ("sdk") or the running Unity game ("game").
    /// </summary>
    [Serializable]
    public class LogEntry
    {
        public long timestamp;
        public string level;
        public string message;
        public string source;
        public long sequence;
        public string utc;
        public string type;
        public string stackTrace;
        public int threadId;
    }

    /// <summary>
    /// Protocol 1.0 log entry DTO (<c>UnityLogEntry</c>).
    /// </summary>
    [Serializable]
    public class SequencedLogEntry
    {
        public long sequence;
        public string utc;
        public string level;
        public string type;
        public string message;
        public string stackTrace;
        public int threadId;
    }

    /// <summary>
    /// Protocol 1.0 paginated log response (<c>UnityLogPage</c>).
    /// </summary>
    [Serializable]
    public class SequencedLogPage
    {
        public SequencedLogEntry[] entries;
        public long firstAvailableSequence;
        public long lastSequence;
        public long nextSequence;
        public bool gap;
        public bool hasMore;
    }

    /// <summary>
    /// Provider interface that separates log storage and retrieval from
    /// WebSocket transport and JSON command routing.
    /// </summary>
    public interface IGameLogProvider
    {
        /// <summary>
        /// Returns true if the specified log level filter is supported ("debug", "info", "warning", "error") or empty.
        /// </summary>
        bool IsSupportedLogLevel(string level);

        /// <summary>
        /// Records a new log entry into the bounded in-memory log buffer.
        /// </summary>
        void AddLog(string level, string message, string source = "sdk");

        /// <summary>
        /// Retrieves the most recent log entries matching the optional level and source filters,
        /// capped at the requested limit.
        /// </summary>
        LogEntry[] GetLogs(string levelFilter = null, int limit = 50, string sourceFilter = null);

        /// <summary>
        /// Retrieves sequenced log entries strictly after <paramref name="afterSequence"/>,
        /// up to <paramref name="limit"/> entries, using Protocol 1.0 cursor pagination.
        /// </summary>
        SequencedLogPage GetLogsAfter(long afterSequence, int limit);

        /// <summary>
        /// Clears all buffered log entries.
        /// </summary>
        void Clear();
    }

    /// <summary>
    /// Thread-safe, bounded in-memory logging system for the GameLifter SDK.
    /// Captures both internal SDK diagnostic events (source = "sdk") and Unity game logs
    /// emitted via Debug.Log / Debug.LogWarning / Debug.LogError (source = "game").
    /// Prevents infinite logging loops by ignoring Unity Console messages prefixed with "[GameLifterSDK]".
    /// Never accesses the local filesystem or exposes system logs.
    /// </summary>
    public class GameLogService : IGameLogProvider, IDisposable
    {
        public const string LevelDebug = "debug";
        public const string LevelInfo = "info";
        public const string LevelWarning = "warning";
        public const string LevelError = "error";

        public const string SourceSDK = "sdk";
        public const string SourceGame = "game";
        public const string SDKConsolePrefix = "[GameLifterSDK]";

        public const int DefaultMaxCapacity = 500;
        public const int DefaultQueryLimit = 50;
        public const int MaxQueryLimit = 200;
        public const int MinProtocolLogLimit = 1;
        public const int MaxProtocolLogLimit = 64;

        private readonly List<LogEntry> _entries = new List<LogEntry>();
        private readonly object _lock = new object();
        private readonly int _maxCapacity;
        private long _nextSequence = 1;
        private bool _attachedToUnityLog;

        public GameLogService(int maxCapacity = DefaultMaxCapacity)
        {
            _maxCapacity = maxCapacity > 0 ? maxCapacity : DefaultMaxCapacity;
        }

        /// <summary>
        /// Subscribes to Unity's Application.logMessageReceived event on the main thread
        /// to automatically capture game logs (Debug.Log, Debug.LogWarning, Debug.LogError).
        /// </summary>
        public void AttachUnityLogListener()
        {
            if (_attachedToUnityLog)
            {
                return;
            }

            Application.logMessageReceived += OnUnityLogMessageReceived;
            _attachedToUnityLog = true;
        }

        /// <summary>
        /// Unsubscribes from Unity's Application.logMessageReceived event.
        /// </summary>
        public void DetachUnityLogListener()
        {
            if (!_attachedToUnityLog)
            {
                return;
            }

            Application.logMessageReceived -= OnUnityLogMessageReceived;
            _attachedToUnityLog = false;
        }

        private void OnUnityLogMessageReceived(string condition, string stackTrace, LogType type)
        {
            if (string.IsNullOrEmpty(condition))
            {
                return;
            }

            // Avoid infinite logging loops and duplicate entries:
            // SDK console outputs are prefixed with "[GameLifterSDK]" and are recorded directly with source="sdk".
            if (condition.StartsWith(SDKConsolePrefix, StringComparison.Ordinal))
            {
                return;
            }

            string level;
            switch (type)
            {
                case LogType.Warning:
                    level = LevelWarning;
                    break;
                case LogType.Error:
                case LogType.Exception:
                case LogType.Assert:
                    level = LevelError;
                    break;
                default:
                    level = LevelInfo;
                    break;
            }

            AddLogInternal(level, condition, SourceGame, type.ToString(), stackTrace);
        }

        public bool IsSupportedLogLevel(string level)
        {
            if (string.IsNullOrWhiteSpace(level))
            {
                return true;
            }
            return NormalizeLogLevel(level) != null;
        }

        /// <summary>
        /// Normalizes a log level string ("info", "warn", "warning", "error", "debug")
        /// to its canonical value, or returns null if invalid.
        /// </summary>
        public static string NormalizeLogLevel(string rawLevel)
        {
            if (string.IsNullOrWhiteSpace(rawLevel))
            {
                return null;
            }

            string trimmed = rawLevel.Trim().ToLowerInvariant();
            if (trimmed == LevelDebug) return LevelDebug;
            if (trimmed == LevelInfo) return LevelInfo;
            if (trimmed == LevelWarning || trimmed == "warn") return LevelWarning;
            if (trimmed == LevelError || trimmed == "err") return LevelError;
            return null;
        }

        public void AddLog(string level, string message, string source = SourceSDK)
        {
            string canonicalLevel = NormalizeLogLevel(level) ?? LevelInfo;
            AddLogInternal(canonicalLevel, message, source, MapLevelToUnityType(canonicalLevel), string.Empty);
        }

        private void AddLogInternal(string level, string message, string source, string unityType, string stackTrace)
        {
            if (string.IsNullOrEmpty(message))
            {
                return;
            }

            string canonicalLevel = NormalizeLogLevel(level) ?? LevelInfo;
            string normalizedSource = string.IsNullOrWhiteSpace(source) ? SourceSDK : source.Trim().ToLowerInvariant();
            string safeMessage = MessageHandler.SanitizeMessageForLogging(message);
            string safeStackTrace = string.IsNullOrEmpty(stackTrace)
                ? string.Empty
                : MessageHandler.SanitizeMessageForLogging(stackTrace);
            DateTimeOffset nowUtc = DateTimeOffset.UtcNow;

            lock (_lock)
            {
                long seq = _nextSequence++;
                LogEntry entry = new LogEntry
                {
                    timestamp = nowUtc.ToUnixTimeMilliseconds(),
                    level = canonicalLevel,
                    message = safeMessage,
                    source = normalizedSource,
                    sequence = seq,
                    utc = nowUtc.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture),
                    type = string.IsNullOrEmpty(unityType) ? MapLevelToUnityType(canonicalLevel) : unityType,
                    stackTrace = safeStackTrace,
                    threadId = Thread.CurrentThread.ManagedThreadId
                };

                if (_entries.Count >= _maxCapacity)
                {
                    _entries.RemoveAt(0);
                }
                _entries.Add(entry);
            }
        }

        private static string MapLevelToUnityType(string canonicalLevel)
        {
            if (canonicalLevel == LevelWarning) return "Warning";
            if (canonicalLevel == LevelError) return "Error";
            return "Log";
        }

        public SequencedLogPage GetLogsAfter(long afterSequence, int limit)
        {
            if (afterSequence < 0)
            {
                throw new ArgumentOutOfRangeException("afterSequence", "afterSequence must be non-negative.");
            }
            if (limit < MinProtocolLogLimit || limit > MaxProtocolLogLimit)
            {
                throw new ArgumentOutOfRangeException(
                    "limit",
                    string.Format(CultureInfo.InvariantCulture, "limit must be between {0} and {1}.", MinProtocolLogLimit, MaxProtocolLogLimit));
            }

            lock (_lock)
            {
                if (_entries.Count == 0)
                {
                    long latestSeq = _nextSequence - 1;
                    return new SequencedLogPage
                    {
                        entries = new SequencedLogEntry[0],
                        firstAvailableSequence = 0,
                        lastSequence = latestSeq,
                        nextSequence = afterSequence,
                        gap = false,
                        hasMore = false
                    };
                }

                long firstAvailable = _entries[0].sequence;
                long lastAvailable = _entries[_entries.Count - 1].sequence;
                bool gap = afterSequence < (firstAvailable - 1);

                var matched = new List<SequencedLogEntry>();
                bool hasMore = false;

                for (int i = 0; i < _entries.Count; i++)
                {
                    LogEntry e = _entries[i];
                    if (e.sequence <= afterSequence)
                    {
                        continue;
                    }

                    if (matched.Count >= limit)
                    {
                        hasMore = true;
                        break;
                    }

                    matched.Add(new SequencedLogEntry
                    {
                        sequence = e.sequence,
                        utc = e.utc ?? string.Empty,
                        level = e.level ?? LevelInfo,
                        type = e.type ?? "Log",
                        message = e.message ?? string.Empty,
                        stackTrace = e.stackTrace ?? string.Empty,
                        threadId = e.threadId
                    });
                }

                long nextSeq = matched.Count > 0
                    ? matched[matched.Count - 1].sequence
                    : Math.Max(afterSequence, lastAvailable);

                return new SequencedLogPage
                {
                    entries = matched.ToArray(),
                    firstAvailableSequence = firstAvailable,
                    lastSequence = lastAvailable,
                    nextSequence = nextSeq,
                    gap = gap,
                    hasMore = hasMore
                };
            }
        }

        public LogEntry[] GetLogs(string levelFilter = null, int limit = DefaultQueryLimit, string sourceFilter = null)
        {
            string canonicalLevel = null;
            if (!string.IsNullOrWhiteSpace(levelFilter))
            {
                canonicalLevel = NormalizeLogLevel(levelFilter);
                if (canonicalLevel == null)
                {
                    throw new ArgumentException(
                        string.Format("Unsupported log level '{0}'. Supported levels: debug, info, warning, error.", levelFilter.Trim()));
                }
            }

            string normalizedSource = string.IsNullOrWhiteSpace(sourceFilter) ? null : sourceFilter.Trim().ToLowerInvariant();
            int effectiveLimit = limit <= 0 ? DefaultQueryLimit : (limit > MaxQueryLimit ? MaxQueryLimit : limit);

            lock (_lock)
            {
                if (_entries.Count == 0)
                {
                    return new LogEntry[0];
                }

                // Collect up to effectiveLimit most recent matching entries in chronological order
                List<LogEntry> matchedReverse = new List<LogEntry>();
                for (int i = _entries.Count - 1; i >= 0 && matchedReverse.Count < effectiveLimit; i--)
                {
                    LogEntry e = _entries[i];
                    if (canonicalLevel != null && !string.Equals(e.level, canonicalLevel, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    if (normalizedSource != null && !string.Equals(e.source, normalizedSource, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                    matchedReverse.Add(e);
                }

                matchedReverse.Reverse();
                return matchedReverse.ToArray();
            }
        }

        public void Clear()
        {
            lock (_lock)
            {
                _entries.Clear();
            }
        }

        public void Dispose()
        {
            DetachUnityLogListener();
        }
    }
}

