namespace Jibo.Cloud.Domain.Models;

public sealed class WebSocketTurnState
{
    private readonly object _replyOrder = new();
    private TaskCompletionSource? _finalization;
    private long _requestGeneration;
    private string? _acceptedTransaction;
    private bool _hasAcceptedRequest;
    private readonly LinkedList<string> _supersededTransactions = new();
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
            Volatile.Write(ref _reportContext, new ReportContext(transactionId, payload));
    }

    public void InvalidateReportRecognition(ReportContext observed)
    {
        lock (_replyOrder)
        {
            if (ReferenceEquals(_reportContext, observed))
                Volatile.Write(ref _reportContext, new ReportContext(null, observed.Payload));
        }
    }

    public (string? Transaction, bool Superseded, bool Previous) ClassifyIncomingTransaction(string? transaction)
    {
        lock (_replyOrder)
        {
            var current = _hasAcceptedRequest ? _acceptedTransaction : _transId;
            return (current, transaction is not null && transaction != current &&
                _supersededTransactions.Contains(transaction), transaction is not null &&
                transaction == _supersededTransactions.Last?.Value);
        }
    }

    public long AcceptRequest(string? transaction = null)
    {
        lock (_replyOrder) return RecordAcceptedRequest(transaction);
    }

    private long RecordAcceptedRequest(string? transaction)
    {
        var previous = _hasAcceptedRequest ? _acceptedTransaction : _transId;
        _hasAcceptedRequest = true;
        _acceptedTransaction = transaction;
        if (transaction is not null) _supersededTransactions.Remove(transaction);
        if (previous is not null && previous != transaction)
        {
            _supersededTransactions.AddLast(previous);
            if (_supersededTransactions.Count > 32) _supersededTransactions.RemoveFirst();
        }
        return ++_requestGeneration;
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
            if (_finalization is null || _finalizingGeneration != expectedGeneration ||
                _requestGeneration != expectedGeneration) return false;
            generation = RecordAcceptedRequest(transaction);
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
        generation == _requestGeneration && string.Equals(_transId, transactionId, StringComparison.Ordinal)
        && (context is null || ReferenceEquals(_reportContext, context));

    private static async ValueTask<bool> AwaitSendAsync(ValueTask send)
    {
        await send;
        return true;
    }

    public sealed class ReportContext(string? transactionId, string? payload)
    {
        private string? _pendingTransactionId = transactionId;
        public string? Payload { get; } = payload;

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
    public List<byte[]> BufferedAudioFrames { get; } = [];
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
        CancellationTokenSource? cancellation = null)
    {
        lock (_replyOrder)
        {
            if (_finalization is not null ||
                (expectedGeneration.HasValue && expectedGeneration != _requestGeneration)) return false;
            _finalization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _finalizationCancellation = cancellation;
            _finalizingGeneration = _requestGeneration;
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
            _finalizationCancellationCompletion = null;
            return cancellationCompletion;
        }
    }
}
