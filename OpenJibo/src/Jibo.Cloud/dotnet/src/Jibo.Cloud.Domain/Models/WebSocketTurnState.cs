using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace Jibo.Cloud.Domain.Models;

public sealed class WebSocketTurnState
{
    private readonly object _replyOrder = new();
    private TaskCompletionSource? _finalization;
    private long _requestGeneration;
    private string? _acceptedTransaction;
    private bool _hasAcceptedRequest;
    private string? _ambiguousListenTransaction;
    private long _replyReservationGeneration;
    private int _replyReservations;
    private bool _finalizingBufferedListen;
    public const int MaximumTransactionIdLength = 128;
    // Fixed-size history. A collision can refuse a fresh text frame, but a retired ID is never forgotten.
    private const int RetiredTransactionBitCount = 1 << 16;
    private uint[]? _retiredTransactionBits;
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

    public (string? Transaction, bool Superseded) ClassifyIncomingTransaction(string? transaction)
    {
        lock (_replyOrder)
        {
            var current = _hasAcceptedRequest ? _acceptedTransaction : _transId;
            return (current, transaction is not null && transaction != current &&
                IsRetiredTransaction(transaction));
        }
    }

    public long AcceptRequest(string? transaction = null)
    {
        lock (_replyOrder) return RecordAcceptedRequest(transaction);
    }

    public long AcceptListenRequest(string? transaction, bool reserve, out IDisposable? reservation)
    {
        lock (_replyOrder)
        {
            var reusesCurrent = transaction == _transId &&
                (SawListen || AwaitingTurnCompletion || _finalization is not null ||
                 (_replyReservationGeneration == _requestGeneration && _replyReservations > 0));
            _ambiguousListenTransaction = transaction is not null &&
                (reusesCurrent || _acceptedTransaction == transaction ||
                 IsRetiredTransaction(transaction))
                ? transaction : null;
            return AcceptReplyRequest(transaction, reserve, out reservation);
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

    public long AcceptReplyRequest(string? transaction, bool reserve, out IDisposable? reservation)
    {
        lock (_replyOrder)
        {
            var generation = RecordAcceptedRequest(transaction);
            reservation = reserve ? ReserveReplies(generation) : null;
            return generation;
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
        if (previous is not null && previous != transaction) RememberRetiredTransaction(previous);
        return ++_requestGeneration;
    }

    private bool IsRetiredTransaction(string transaction)
    {
        if (_retiredTransactionBits is not { } bits) return false;
        return VisitRetiredTransactionBits(bits, transaction, insert: false);
    }

    private void RememberRetiredTransaction(string transaction)
    {
        _retiredTransactionBits ??= new uint[RetiredTransactionBitCount / 32];
        VisitRetiredTransactionBits(_retiredTransactionBits, transaction, insert: true);
    }

    private static bool VisitRetiredTransactionBits(uint[] bits, string transaction, bool insert)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes(transaction), digest);
        for (var offset = 0; offset < 8; offset += 2)
        {
            var bit = BinaryPrimitives.ReadUInt16LittleEndian(digest[offset..]);
            var mask = 1u << (bit % 32);
            if (insert) bits[bit / 32] |= mask;
            else if ((bits[bit / 32] & mask) == 0) return false;
        }
        return true;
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
            if (_finalization is null || _finalizingGeneration != expectedGeneration ||
                _requestGeneration != expectedGeneration ||
                (_replyReservationGeneration == expectedGeneration && _replyReservations > 0)) return false;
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
