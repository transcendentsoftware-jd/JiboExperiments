namespace Jibo.Cloud.Domain.Models;

public sealed class WebSocketTurnState
{
    private int _finalizationInProgress;
    private long _requestGeneration;
    public long RequestGeneration => Volatile.Read(ref _requestGeneration);

    public void AdvanceRequestGeneration() => Interlocked.Increment(ref _requestGeneration);
    private ReportContext _reportContext = new(null, null);

    public static readonly TimeSpan DefaultLateAudioIgnoreWindow = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan DiagnosticSpeechLateAudioIgnoreWindow = TimeSpan.FromSeconds(7);
    public static readonly TimeSpan StopCommandLateAudioIgnoreWindow = TimeSpan.FromSeconds(4);
    public static readonly TimeSpan LateListenSetupIgnoreWindow = TimeSpan.FromMilliseconds(1500);

    public string? TransId { get; set; }
    public string? ContextPayload => CurrentReportContext.Payload;
    public ReportContext CurrentReportContext => Volatile.Read(ref _reportContext);

    public void ReplaceReportContext(string? transactionId, string? payload) =>
        Volatile.Write(ref _reportContext, new ReportContext(transactionId, payload));

    public sealed class ReportContext(string? transactionId, string? payload)
    {
        private string? _pendingTransactionId = transactionId;
        public string? Payload { get; } = payload;

        public string? ConsumeTransactionId() => Interlocked.Exchange(ref _pendingTransactionId, null);
    }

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

    public bool IsFinalizing => Volatile.Read(ref _finalizationInProgress) != 0;

    public bool TryBeginFinalization()
    {
        return Interlocked.CompareExchange(ref _finalizationInProgress, 1, 0) == 0;
    }

    public void EndFinalization()
    {
        Volatile.Write(ref _finalizationInProgress, 0);
    }
}
