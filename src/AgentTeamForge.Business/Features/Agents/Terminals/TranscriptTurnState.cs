using System.Text;
using System.Text.Json;
using AgentTeamForge.DAL.Files;

namespace AgentTeamForge.Business.Features.Agents.Terminals;

internal sealed partial class InteractiveTranscriptReader
{
    /// <summary>
    /// What one log says about the turn of one marker, up to the offset of its cursor. Each read parses only the new
    /// records, and only bounded parts of them are kept. Used under the lock of its <see cref="TranscriptLog"/>.
    /// </summary>
    internal sealed class TurnState(string id, InteractiveAgentKind kind, string marker)
    {
        const int MaxOlderProgressChars = 256 * 1024;
        const int StringOverheadChars = 64;

        readonly byte[] _markerBytes = Encoding.UTF8.GetBytes(marker);
        DateTimeOffset? lastActivity;
        string? nativeTurn;
        bool markerSeen;
        bool completed;
        bool ended;
        bool incomplete;
        bool interrupted;
        bool unqualifiedAbort;
        DateTimeOffset? interruptedAt;
        bool taskStarted;
        string? latestStartedTurn;
        bool followingInput;
        readonly RecentIds messageIds = new();
        readonly RecentIds recordIds = new();
        bool nativeEndMatched;
        string? nativeEndMessage;
        InteractiveApiError? nativeEndError;
        string? assistantLast;
        string? last;
        InteractiveApiError? apiError;
        DateTimeOffset? rateLimitReset;
        readonly List<string> progress = [];
        readonly List<string?> times = [];
        int _dropped;
        int _progressChars;
        readonly HashSet<string> backgroundTools = [];
        readonly HashSet<string> backgroundTasks = [];
        readonly HashSet<string> knownTasks = [];
        readonly HashSet<string> monitors = []; // The known tasks that are Monitors.
        bool endedOnBackground;
        bool _stopped; // Nothing after this point of the log belongs to the turn.
        InteractiveTranscript? _snapshot;

        public string SessionId => id;
        public InteractiveAgentKind Kind => kind;
        public JsonLineCursor Cursor { get; } = new();
        public long LastUsed { get; set; }
        public int KeptChars { get; private set; }

        /// <summary>
        /// Calls <c>measured</c> after each record with the size of the record, of its parsed copy and of the read buffer.
        /// </summary>
        public InteractiveTranscript? Read(string path, Action<int, int, int> measured, Action<long> skipped)
        {
            if (!_stopped)
            {
                var offset = Cursor.Offset;
                var partial = Cursor.HasPartialTail;
                Cursor.Read(path, line =>
                {
                    _snapshot = null;
                    _stopped = !Process(line, out var copyBytes, out var tooLarge);
                    if (tooLarge) { skipped(Cursor.Offset - line.Length - 1); }
                    KeptChars = Measure();
                    measured(line.Length, copyBytes, Cursor.BufferBytes);
                    return !_stopped;
                }, at =>
                {
                    measured(0, 0, Cursor.BufferBytes);
                    skipped(at);
                });
                if (offset != Cursor.Offset || partial != Cursor.HasPartialTail) { _snapshot = null; }
            }
            return _snapshot ??= Snapshot();
        }

        /// <summary>Every string this state holds, for the memory test.</summary>
        public IEnumerable<string> KeptStrings() => progress.Concat(times.OfType<string>())
            .Concat(recordIds.Values).Concat(messageIds.Values).Concat(backgroundTasks).Concat(OtherStrings());

        IEnumerable<string> OtherStrings() => new[]
        {
            last, assistantLast, nativeEndMessage, nativeTurn, latestStartedTurn,
            apiError?.Message, apiError?.LimitText, nativeEndError?.Message, nativeEndError?.LimitText,
        }.OfType<string>().Concat(backgroundTools).Concat(knownTasks);

        int Measure()
        {
            var total = _progressChars + recordIds.Chars + messageIds.Chars;
            var counted = new HashSet<object>(ReferenceEqualityComparer.Instance);
            if (progress.Count > 0) { counted.Add(progress[^1]); } // Already part of the progress.
            foreach (var text in OtherStrings())
            {
                if (counted.Add(text)) { total += Chars(text); }
            }
            return total;
        }

        static int Chars(string? text) => text is null ? 0 : text.Length + StringOverheadChars;

        InteractiveTranscript? Snapshot()
        {
            if (!markerSeen) { return null; }
            var pending = !ended && (backgroundTools.Count > 0 || backgroundTasks.Count > 0);
            // The lists are copied: this state changes later, on the thread of another reader.
            return new(id, last, [.. progress], completed, pending,
                ApiError: backgroundTools.Count == 0 && backgroundTasks.Count == 0 ? apiError : null, Times: [.. times], Superseded: ended,
                Incomplete: incomplete || (!_stopped && Cursor.HasPartialTail))
            {
                DroppedMessages = _dropped,
                WaitingOnBackground = pending && endedOnBackground,
                BackgroundTasks = [.. backgroundTasks],
                WaitingOnMonitor = pending && endedOnBackground && monitors.Overlaps(backgroundTasks),
                LastActivityAt = lastActivity,
                Interrupted = interrupted || unqualifiedAbort,
                InterruptedAt = interruptedAt,
                NativeTurnId = nativeTurn,
                NativeTaskStarted = taskStarted,
                FollowingInput = followingInput,
                NativeEndMatched = nativeEndMatched,
                NativeEndMessage = nativeEndMessage,
                NativeEndError = nativeEndError
            };
        }

        /// <summary>False when nothing after this record can belong to the turn.</summary>
        bool Process(ReadOnlyMemory<byte> line, out int copyBytes, out bool tooLarge)
        {
            copyBytes = 0;
            tooLarge = false;
            // Discovery reads every recent Codex and Pi log, so most lines are not parsed before the task.
            if (!markerSeen && kind != InteractiveAgentKind.Claude
                && line.Span.IndexOf(_markerBytes) < 0 && line.Span.IndexOf("task_started"u8) < 0) { return true; }
            try
            {
                using var json = TranscriptJson.Parse(line, out copyBytes);
                if (json is null) { tooLarge = true; return true; }
                var root = json.RootElement;
                if (kind == InteractiveAgentKind.Claude && Str(root, "sessionId") is { } recordSession && recordSession != id) { return true; }
                var userText = UserText(root, kind) ?? (kind == InteractiveAgentKind.Claude ? ClaudeInboxText(root) : null);
                if (markerSeen) { return Follow(root, userText); }
                FindTask(root, userText);
                return true;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                // Unreadable (bad JSON or text): it could be the next turn's boundary,
                // so nothing after it is attributed to this turn.
                if (!markerSeen) { return true; }
                incomplete = true;
                return false;
            }
        }

        /// <summary>A record before the task: binds the task when this record delivered it.</summary>
        void FindTask(JsonElement root, string? userText)
        {
            if (kind == InteractiveAgentKind.Codex && EventType(root) == "task_started"
                && root.TryGetProperty("payload", out var beforeStart)) { latestStartedTurn = Str(beforeStart, "turn_id"); }
            if (kind == InteractiveAgentKind.Claude)
            {
                // A task that joins a running turn also waits for that turn's background tasks.
                if (userText is not null && !userText.TrimStart().StartsWith("<task-notification>", StringComparison.Ordinal)) { ForgetBackgroundTasks(); }
                TrackBackgroundTasks(root, backgroundTools, backgroundTasks, knownTasks, monitors);
                if ((userText ?? QueuedCommand(root)) is { } notification) { TaskNotification(notification, backgroundTasks, knownTasks, out _); }
            }
            // Bind only on a native user record; echoes and metadata never bind.
            if (userText is not null && (kind == InteractiveAgentKind.Claude
                ? OwnsTrailer(userText, marker, inbox: Flag(root, "isMeta"))
                : userText.Contains(marker, StringComparison.Ordinal)))
            {
                markerSeen = true;
                ForgetBackgroundTasks();
            }
            else if (kind == InteractiveAgentKind.Claude && IsQueuedTask(root, marker))
            {
                markerSeen = true;
            }
            if (!markerSeen) { return; }
            if (root.TryGetProperty("payload", out var input)
                && input.TryGetProperty("internal_chat_message_metadata_passthrough", out var metadata))
            {
                nativeTurn = Str(metadata, "turn_id");
                taskStarted = nativeTurn is not null && nativeTurn == latestStartedTurn;
            }
            if (DateTimeOffset.TryParse(Str(root, "timestamp"), out var inputAt)) { lastActivity = inputAt; }
            if (Str(root, "uuid") is { } inputUuid) { recordIds.Add(inputUuid); }
        }

        void ForgetBackgroundTasks()
        {
            backgroundTools.Clear();
            backgroundTasks.Clear();
            knownTasks.Clear();
            monitors.Clear();
        }

        /// <summary>A record after the task. False at the boundary of the next turn.</summary>
        bool Follow(JsonElement root, string? userText)
        {
            if (interrupted)
            {
                if (kind == InteractiveAgentKind.Claude && Str(root, "type") == "queue-operation" && Str(root, "operation") == "dequeue")
                { followingInput = true; return false; }
                if (userText is not null && !(kind == InteractiveAgentKind.Claude
                    && TaskNotification(userText, backgroundTasks, knownTasks, out _))) { followingInput = true; return false; }
                if (kind == InteractiveAgentKind.Codex && EventType(root) == "task_started"
                    && root.TryGetProperty("payload", out var afterStart) && Str(afterStart, "turn_id") != nativeTurn)
                { followingInput = true; return false; }
                return true;
            }
            if (DateTimeOffset.TryParse(Str(root, "timestamp"), out var activityAt)) { lastActivity = activityAt; }
            if (kind == InteractiveAgentKind.Claude && Str(root, "type") == "user"
                && root.TryGetProperty("message", out var notificationMessage)
                && notificationMessage.TryGetProperty("content", out var notificationContent)
                && notificationContent.ValueKind == JsonValueKind.String
                && TaskNotification(notificationContent.GetString()!, backgroundTasks, knownTasks, out var wasPending))
            {
                // The notification starts a continuation, not a human turn. Its
                // own final assistant record must arrive before completion.
                if (wasPending) { completed = false; endedOnBackground = false; }
                if (wasPending) { apiError = null; }
                return true;
            }
            // Claude folds a notification that arrives mid-turn into the running turn as a
            // queued_command attachment instead of a user record.
            if (kind == InteractiveAgentKind.Claude && QueuedCommand(root) is { } queued
                && TaskNotification(queued, backgroundTasks, knownTasks, out var drainedPending))
            {
                if (drainedPending) { completed = false; apiError = null; endedOnBackground = false; }
                return true;
            }
            if (userText is not null)
            {
                // Codex records the same input as both response_item and event_msg.
                if (kind == InteractiveAgentKind.Codex && userText.Contains(marker, StringComparison.Ordinal)) { return true; }
                if (kind == InteractiveAgentKind.Claude && ClaudeInterruptSentinel(root)
                    && (Str(root, "interruptedMessageId") is not { } interruptedId || messageIds.Contains(interruptedId))
                    && (Str(root, "parentUuid") is not { } parentUuid || recordIds.Contains(parentUuid)))
                {
                    interrupted = true;
                    if (DateTimeOffset.TryParse(Str(root, "timestamp"), out var at)) { interruptedAt = at; }
                    return true;
                }
                ended = true;
                return false; // Next native user input: a new turn.
            }
            if (kind == InteractiveAgentKind.Codex && EventType(root) == "task_started"
                && root.TryGetProperty("payload", out var taskStart) && Str(taskStart, "turn_id") is { } taskId)
            {
                nativeTurn ??= taskId;
                taskStarted = taskId == nativeTurn;
            }
            // Some Codex versions write task_started after input without input turn metadata.
            // A start record alone proves a different turn only when both IDs are known.
            if (kind == InteractiveAgentKind.Codex && EventType(root) == "task_started"
                && nativeTurn is not null && root.TryGetProperty("payload", out var start)
                && Str(start, "turn_id") is { } startedTurn && startedTurn != nativeTurn)
            {
                ended = true;
                return false;
            }
            if (kind == InteractiveAgentKind.Claude)
            {
                if (Str(root, "uuid") is { } uuid) { recordIds.Add(uuid); }
                if (Str(root, "type") == "assistant" && root.TryGetProperty("message", out var assistant)
                    && Str(assistant, "id") is { } messageId) { messageIds.Add(messageId); }
                if (Str(root, "type") == "rate_limit_event"
                    && root.TryGetProperty("rate_limit_info", out var limit)
                    && limit.ValueKind == JsonValueKind.Object
                    && Str(limit, "status") == "rejected"
                    && limit.TryGetProperty("resetsAt", out var resetsAt)
                    && resetsAt.ValueKind == JsonValueKind.Number
                    && resetsAt.TryGetInt64(out var epoch))
                {
                    try { rateLimitReset = DateTimeOffset.FromUnixTimeSeconds(epoch); }
                    catch (ArgumentOutOfRangeException) { }
                }
                TrackBackgroundTasks(root, backgroundTools, backgroundTasks, knownTasks, monitors);
                if (Str(root, "type") == "assistant")
                {
                    var turnEnded = CompletedTurn(root, kind);
                    completed = turnEnded && backgroundTools.Count == 0 && backgroundTasks.Count == 0;
                    endedOnBackground = turnEnded && !completed;
                    apiError = ApiError(root, rateLimitReset);
                }
                else if (Str(root, "type") == "system" && Str(root, "subtype") == "turn_duration")
                {
                    if (apiError is not null) { apiError = apiError with { TurnEnded = true }; }
                    completed = backgroundTools.Count == 0 && backgroundTasks.Count == 0;
                }
            }
            else
            {
                var matchesTurn = nativeTurn is null || !root.TryGetProperty("payload", out var completion)
                    || Str(completion, "turn_id") is null || Str(completion, "turn_id") == nativeTurn;
                completed |= matchesTurn && CompletedTurn(root, kind);
                if (kind == InteractiveAgentKind.Codex && EventType(root) == "task_complete"
                    && nativeTurn is not null && root.TryGetProperty("payload", out var nativeEnd)
                    && Str(nativeEnd, "turn_id") == nativeTurn)
                {
                    nativeEndMatched = true;
                    nativeEndMessage = Keep(Str(nativeEnd, "last_agent_message")) ?? assistantLast;
                    nativeEndError = CodexEndError(root);
                }
                // Preserve ordinary abort diagnostics without ending the evidence scan.
                // Only a qualified target abort enters the post-interruption branch.
                unqualifiedAbort |= matchesTurn && EventType(root) == "turn_aborted";
                if (EventType(root) == "turn_aborted"
                    && root.TryGetProperty("payload", out var abort) && Str(abort, "reason") == "interrupted"
                    && nativeTurn is not null && Str(abort, "turn_id") == nativeTurn
                    && DateTimeOffset.TryParse(Str(root, "timestamp"), out var at))
                {
                    interrupted = true;
                    interruptedAt = at;
                    return true;
                }
                if (completed && last is null && kind == InteractiveAgentKind.Codex
                    && root.TryGetProperty("payload", out var final)) { last = Keep(Str(final, "last_agent_message")); }
                if (matchesTurn && kind == InteractiveAgentKind.Codex && CodexEndError(root) is { } turnError) { apiError = turnError; }
            }
            if (AssistantText(root, kind) is { } text) { AddProgress(Keep(text)!, Str(root, "timestamp")); }
            return true;
        }

        /// <summary>The kept form of a result text: cut to the result limit, and one instance for equal texts.</summary>
        string? Keep(string? text)
        {
            var capped = Capped(text);
            return capped == assistantLast ? assistantLast : capped;
        }

        void AddProgress(string text, string? time)
        {
            last = text;
            assistantLast = text;
            progress.Add(text);
            times.Add(time);
            _progressChars += Chars(text) + Chars(time);
            while (progress.Count > 1 && _progressChars - Chars(progress[^1]) - Chars(times[^1]) > MaxOlderProgressChars)
            {
                _progressChars -= Chars(progress[0]) + Chars(times[0]);
                progress.RemoveAt(0);
                times.RemoveAt(0);
                _dropped++;
            }
        }

        /// <summary>The newest record identifiers; the interrupt check needs only recent ones.</summary>
        sealed class RecentIds
        {
            const int Capacity = 1024;
            readonly HashSet<string> _set = [];
            readonly Queue<string> _order = new();

            public int Chars { get; private set; }
            public IEnumerable<string> Values => _order;
            public bool Contains(string id) => _set.Contains(id);

            public void Add(string id)
            {
                if (!_set.Add(id)) { return; }
                _order.Enqueue(id);
                Chars += TurnState.Chars(id);
                if (_order.Count <= Capacity) { return; }
                var oldest = _order.Dequeue();
                _set.Remove(oldest);
                Chars -= TurnState.Chars(oldest);
            }
        }
    }
}
