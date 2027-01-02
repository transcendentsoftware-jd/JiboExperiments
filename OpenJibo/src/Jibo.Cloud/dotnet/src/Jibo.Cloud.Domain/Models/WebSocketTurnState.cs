namespace Jibo.Cloud.Domain.Models;

public sealed class WebSocketTurnState
{
    private readonly object _replyOrder = new();
    private TaskCompletionSource? _finalization;
    private long _requestGeneration;
    private long? _completedRecognitionGeneration;
    private long? _directRecognitionGeneration;
    private string? _acceptedTransaction;
    private string? _observedContextTransaction;
    private bool _hasAcceptedRequest;
    private string? _ambiguousListenTransaction;
    private long _replyReservationGeneration;
    private int _replyReservations;
    private bool _finalizingBufferedListen;
    public const int MaximumTransactionIdLength = 128;
    internal const int MaximumRetiredTransactions = 8192;
    private readonly HashSet<string> _retiredTransactions = new(StringComparer.Ordinal);
    private bool _requiresRecognitionSessionRenewal;
    private CancellationTokenSource? _finalizationCancellation;
    private long _finalizingGeneration;
    private Task? _finalizationCancellationCompletion;
    private string? _transId;
    private ReportContext _reportContext = new(null, null);

    public static readonly TimeSpan DefaultLateAudioIgnoreWindow = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DiagnosticSpeechLateAudioIgnoreWindow = TimeSpan.FromSeconds(7);
    public static readonly TimeSpan StopCommandLateAudioIgnoreWindow = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan LateListenSetupIgnoreWindow = TimeSpan.FromMilliseconds(1500);

    public string? TransId
    {
        get { lock (_replyOrder) return _transId; }
        set { lock (_replyOrder) _transId = value; }
    }

    public string? ContextPayload => CurrentReportContext.Payload;
    public ReportContext CurrentReportContext => Volatile.Read(ref _reportContext);

    public void ReplaceReportContext(string? transactionId, string? payload)
    {
        lock (_replyOrder)
            Volatile.Write(ref _reportContext, new ReportContext(transactionId, payload, _requestGeneration));
    }

    public void InvalidateReportRecognition(ReportContext observed)
    {
        lock (_replyOrder)
        {
            if (ReferenceEquals(_reportContext, observed))
                Volatile.Write(ref _reportContext, new ReportContext(null, observed.Payload));
        }
    }

    public (string? Transaction, bool Superseded, bool Completed) ClassifyIncomingTransaction(string? transaction)
    {
        lock (_replyOrder)
        {
            var current = _hasAcceptedRequest ? _acceptedTransaction : _transId;
            return (current,
                transaction is not null && _retiredTransactions.Contains(transaction),
                transaction is not null && transaction == current &&
                    _completedRecognitionGeneration == _requestGeneration);
        }
    }

    public void MarkRecognitionComplete(long generation)
    {
        lock (_replyOrder)
            if (generation == _requestGeneration)
                _completedRecognitionGeneration = generation;
    }

    public long AcceptRequest(string? transaction = null)
    {
        lock (_replyOrder) return RecordAcceptedRequest(transaction);
    }

    public bool TryAcceptListenRequest(string? transaction, bool reserve, out long generation, out IDisposable? reservation)
    {
        lock (_replyOrder)
        {
            _ambiguousListenTransaction = IsReusedListenTransaction(transaction) ? transaction : null;
            return TryAcceptReplyRequest(transaction, reserve, out generation, out reservation);
        }
    }

    private bool IsReusedListenTransaction(string? transaction)
    {
        if (transaction is null) return false;
        var current = _hasAcceptedRequest ? _acceptedTransaction : _transId;
        return _acceptedTransaction == transaction || _retiredTransactions.Contains(transaction) ||
               (transaction == current &&
                (SawListen || AwaitingTurnCompletion || _finalization is not null ||
                 (_replyReservationGeneration == _requestGeneration && _replyReservations > 0)));
    }

    public bool TryAcceptInlineListen(string? transaction, bool reserve, out long generation,
        out IDisposable? reservation)
    {
        lock (_replyOrder)
        {
            generation = _requestGeneration;
            reservation = null;
            if (_requiresRecognitionSessionRenewal || IsReusedListenTransaction(transaction) ||
                HasAmbiguousListenRecognition(transaction)) return false;
            if (!TryAcceptReplyRequest(transaction, reserve, out generation, out reservation)) return false;
            _directRecognitionGeneration = generation;
            return true;
        }
    }

    public bool TryAcceptClientRecognition(string? transaction, long expectedGeneration, bool continuation,
        bool reserve, out long generation, out IDisposable? reservation)
    {
        lock (_replyOrder)
        {
            generation = _requestGeneration;
            reservation = null;
            var (_, superseded, completed) = ClassifyIncomingTransaction(transaction);
            if (_requiresRecognitionSessionRenewal || expectedGeneration != _requestGeneration ||
                superseded || completed || HasAmbiguousListenRecognition(transaction)) return false;
            if (continuation)
            {
                generation = BufferedRequestGeneration;
                return true;
            }
            if (transaction is not null && transaction == _acceptedTransaction &&
                _directRecognitionGeneration == _requestGeneration) return false;
            if (!TryAcceptReplyRequest(transaction, reserve, out generation, out reservation)) return false;
            _directRecognitionGeneration = generation;
            return true;
        }
    }

    public bool TryObserveListenContext(string? transaction, out long generation, out Task? supersededFinalization)
    {
        lock (_replyOrder)
        {
            generation = _requestGeneration;
            supersededFinalization = null;
            if (_requiresRecognitionSessionRenewal || HasAmbiguousListenRecognition(transaction)) return false;
            if (transaction is null)
            {
                if (_finalizingGeneration != generation) supersededFinalization = _finalization?.Task;
                return true;
            }
            var (_, superseded, completed) = ClassifyIncomingTransaction(transaction);
            if (superseded || (completed && transaction != _transId)) return false;
            var previous = _observedContextTransaction ?? (_hasAcceptedRequest ? _acceptedTransaction : _transId);
            if (previous is not null && previous != transaction)
                generation = RecordAcceptedRequest(null);
            if (_finalizingGeneration != generation) supersededFinalization = _finalization?.Task;
            _observedContextTransaction = transaction;
            return !_requiresRecognitionSessionRenewal;
        }
    }

    public bool HasAmbiguousListenRecognition(string? transaction)
    {
        lock (_replyOrder)
            return _ambiguousListenTransaction is not null && (transaction is null || transaction == _ambiguousListenTransaction);
    }

    public bool IsFinalizingBufferedListen
    {
        get { lock (_replyOrder) return _finalizingBufferedListen; }
    }

    public bool TryAcceptReplyRequest(string? transaction, bool reserve, out long generation, out IDisposable? reservation)
    {
        lock (_replyOrder)
        {
            generation = _requestGeneration;
            reservation = null;
            if (_requiresRecognitionSessionRenewal) return false;
            generation = RecordAcceptedRequest(transaction);
            if (_requiresRecognitionSessionRenewal) return false;
            reservation = reserve ? ReserveReplies(generation) : null;
            return true;
        }
    }

    public IDisposable? ReserveReplies(long generation)
    {
        lock (_replyOrder)
        {
            if (generation != _requestGeneration) return null;
            if (_replyReservationGeneration != generation)
            {
                _replyReservationGeneration = generation;
                _replyReservations = 0;
            }
            _replyReservations++;
            return new ReplyReservation(this, generation);
        }
    }

    private void ReleaseReplies(long generation)
    {
        lock (_replyOrder)
            if (_replyReservationGeneration == generation) _replyReservations--;
    }

    private sealed class ReplyReservation(WebSocketTurnState state, long generation) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) state.ReleaseReplies(generation);
        }
    }

    public bool TryRetireListen(Action? clearCapture = null)
    {
        lock (_replyOrder)
        {
            if (!AwaitingTurnCompletion && !SawListen && BufferedAudioBytes == 0 &&
                (_replyReservations == 0 || _replyReservationGeneration != _requestGeneration)) return false;
            AwaitingTurnCompletion = false;
            _ambiguousListenTransaction = null;
            Volatile.Write(ref _reportContext, new ReportContext(null, null));
            RecordAcceptedRequest(null);
            clearCapture?.Invoke();
            return true;
        }
    }

    private long RecordAcceptedRequest(string? transaction)
    {
        var previous = _hasAcceptedRequest ? _acceptedTransaction : _transId;
        _hasAcceptedRequest = true;
        _acceptedTransaction = transaction;
        if (_ambiguousListenTransaction != transaction) _ambiguousListenTransaction = null;
        RetireTransaction(previous, transaction);
        RetireTransaction(_observedContextTransaction, transaction);
        _observedContextTransaction = null;
        return ++_requestGeneration;
    }

    private void RetireTransaction(string? previous, string? next)
    {
        if (previous is null || previous == next || _requiresRecognitionSessionRenewal) return;
        _retiredTransactions.Add(previous);
        _requiresRecognitionSessionRenewal = _retiredTransactions.Count >= MaximumRetiredTransactions;
    }

    public bool RequiresRecognitionSessionRenewal
    {
        get { lock (_replyOrder) return _requiresRecognitionSessionRenewal; }
    }

    public bool TryMutateCurrentRequest(long generation, string? transaction, Action mutate)
    {
        lock (_replyOrder)
        {
            if (!Matches(generation, transaction, null)) return false;
            mutate();
            return true;
        }
    }

    public Task CancelSupersededFinalizationAsync(long generation)
    {
        lock (_replyOrder)
            return generation == _requestGeneration && _finalizingGeneration != generation &&
                   _finalizationCancellation is { } cancellation
                ? (_finalizationCancellationCompletion ??= cancellation.CancelAsync())
                : Task.CompletedTask;
    }

    public bool TryAcceptProactiveRequest(long expectedGeneration, string? transaction,
        out long generation, out string? replyTransaction)
    {
        lock (_replyOrder)
        {
            generation = _requestGeneration;
            replyTransaction = _transId;
            if (_requiresRecognitionSessionRenewal || _finalization is null ||
                _finalizingGeneration != expectedGeneration || _requestGeneration != expectedGeneration ||
                (_replyReservationGeneration == expectedGeneration && _replyReservations > 0)) return false;
            generation = RecordAcceptedRequest(transaction);
            if (_requiresRecognitionSessionRenewal) return false;
            _completedRecognitionGeneration = generation;
            _finalizingGeneration = generation;
            _transId = replyTransaction = transaction ?? _transId;
            return true;
        }
    }

    public long CurrentRequestGeneration
    {
        get { lock (_replyOrder) return _requestGeneration; }
    }

    public bool ReplyIsCurrent(long generation, string? transactionId, ReportContext context)
    {
        lock (_replyOrder) return Matches(generation, transactionId, context);
    }

    public ValueTask<bool> SendCurrentReplyAsync(long generation, string? transactionId,
        ReportContext? context, Func<ValueTask> startSend)
    {
        ValueTask send;
        lock (_replyOrder)
        {
            if (!Matches(generation, transactionId, context)) return ValueTask.FromResult(false);
            // Serialize the start of the send with incoming requests and recognition updates.
            // The socket's asynchronous completion runs outside the session lock.
            send = startSend();
        }
        return AwaitSendAsync(send);
    }

    private bool Matches(long generation, string? transactionId, ReportContext? context) =>
        !_requiresRecognitionSessionRenewal && generation == _requestGeneration &&
        string.Equals(_transId, transactionId, StringComparison.Ordinal)
        && (context is null || ReferenceEquals(_reportContext, context));

    private static async ValueTask<bool> AwaitSendAsync(ValueTask send)
    {
        await send;
        return true;
    }

    public sealed class ReportContext(string? transactionId, string? payload, long generation = 0)
    {
        private string? _pendingTransactionId = transactionId;
        public string? Payload { get; } = payload;
        public long Generation { get; } = generation;

        public bool IsPendingFor(string? transaction, long requestGeneration) =>
            transaction is not null && Generation == requestGeneration &&
            string.Equals(transaction, Volatile.Read(ref _pendingTransactionId), StringComparison.Ordinal);

        public string? ConsumeTransactionId() => Interlocked.Exchange(ref _pendingTransactionId, null);
    }

    public long BufferedRequestGeneration { get; set; }
    public DateTimeOffset? ListenOpenedUtc { get; set; }
    public bool ListenHotphrase { get; set; }
    public int HotphraseEmptyTurnCount { get; set; }
    public DateTimeOffset? IgnoreAdditionalAudioUntilUtc { get; set; }
    public DateTimeOffset? IgnoreLateListenSetupUntilUtc { get; set; }
    public DateTimeOffset? AutoFinalizeBlockedUntilUtc { get; set; }
    public string? AudioTranscriptHint { get; set; }
    public string? LastSttError { get; set; }
    public DateTimeOffset? LastSttErrorUtc { get; set; }
    public DateTimeOffset? FirstAudioReceivedUtc { get; set; }
    public DateTimeOffset? LastAudioReceivedUtc { get; set; }
    public DateTimeOffset? LastAutoFinalizeAttemptUtc { get; set; }
    public TimeSpan? ListenSosTimeout { get; set; }
    public TimeSpan? ListenMaxSpeechTimeout { get; set; }
    public int BufferedAudioChunkCount { get; set; }
    public int BufferedAudioBytes { get; set; }
    /// <summary>
    /// Buffered byte count when an early probe deferred for an incomplete command.
    /// Early probes must wait for additional audio before re-running STT.
    /// </summary>
    public int DeferredIncompleteAudioBytes { get; set; }
    public int IncompletePegasusDeferralCount { get; set; }
    public string? DeferredPegasusClauseTranscript { get; set; }
    public string? DeferredPegasusBackgroundTranscript { get; set; }
    private readonly List<byte[]> _bufferedAudioFrames = [];

    public IReadOnlyList<byte[]> BufferedAudioFrames
    {
        get { lock (_replyOrder) return _bufferedAudioFrames.ToArray(); }
    }

    public int BufferedAudioFrameCount
    {
        get { lock (_replyOrder) return _bufferedAudioFrames.Count; }
    }

    public (byte[][] Frames, int Bytes, int Chunks) SnapshotBufferedAudio()
    {
        lock (_replyOrder)
            return (_bufferedAudioFrames.ToArray(), BufferedAudioBytes, BufferedAudioChunkCount);
    }

    public void SynchronizeAudioMutation(Action mutate)
    {
        lock (_replyOrder) mutate();
    }

    public void AddBufferedAudioFrame(byte[] bytes)
    {
        lock (_replyOrder) _bufferedAudioFrames.Add(bytes);
    }

    public void ClearBufferedAudioFrames()
    {
        lock (_replyOrder) _bufferedAudioFrames.Clear();
    }
    public int FinalizeAttemptCount { get; set; }
    public string? LastLocalNoInputRule { get; set; }
    public int LocalNoInputCount { get; set; }
    public bool AwaitingTurnCompletion { get; set; }
    public bool SawListen { get; set; }
    public bool SawContext { get; set; }
    public IReadOnlyList<string> ListenRules { get; set; } = [];
    public IReadOnlyList<string> ListenAsrHints { get; set; } = [];

    public bool IsFinalizing
    {
        get { lock (_replyOrder) return _finalization is not null; }
    }

    public bool TryBeginFinalization(long? expectedGeneration = null,
        CancellationTokenSource? cancellation = null, bool bufferedListen = false)
    {
        lock (_replyOrder)
        {
            if (_finalization is not null ||
                (expectedGeneration.HasValue && expectedGeneration != _requestGeneration)) return false;
            _finalization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _finalizationCancellation = cancellation;
            _finalizingGeneration = _requestGeneration;
            _finalizingBufferedListen = bufferedListen;
            return true;
        }
    }

    public Task WaitForFinalizationAsync(CancellationToken cancellationToken)
    {
        lock (_replyOrder) return _finalization?.Task.WaitAsync(cancellationToken) ?? Task.CompletedTask;
    }

    public void EndFinalization() => ReleaseFinalization();

    public Task ReleaseFinalization()
    {
        lock (_replyOrder)
        {
            var cancellationCompletion = _finalizationCancellationCompletion ?? Task.CompletedTask;
            _finalization?.SetResult();
            _finalization = null;
            _finalizationCancellation = null;
            _finalizingBufferedListen = false;
            _finalizationCancellationCompletion = null;
            return cancellationCompletion;
        }
    }
}
