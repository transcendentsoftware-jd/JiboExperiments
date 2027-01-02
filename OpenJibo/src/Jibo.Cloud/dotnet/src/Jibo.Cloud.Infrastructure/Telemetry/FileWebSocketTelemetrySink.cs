using System.Collections.Concurrent;
using System.Text.Json;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Domain.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Jibo.Cloud.Infrastructure.Telemetry;

public sealed class FileWebSocketTelemetrySink(
    ILogger<FileWebSocketTelemetrySink> logger,
    IOptions<WebSocketTelemetryOptions> options) : IWebSocketTelemetrySink
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly ConcurrentDictionary<(string Session, string Connection), CapturedWebSocketFixtureBuilder>
        _fixtures = new();

    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public async Task RecordConnectionOpenedAsync(WebSocketMessageEnvelope envelope, CloudSession session,
        CancellationToken cancellationToken = default)
    {
        if (!options.Value.Enabled) return;

        try
        {
            if (options.Value.ExportFixtures)
                _fixtures[(session.SessionId, envelope.ConnectionId)] = new CapturedWebSocketFixtureBuilder
                {
                    Session = new CapturedWebSocketFixtureSession
                    {
                        HostName = envelope.HostName,
                        Path = envelope.Path,
                        Kind = envelope.Kind,
                        Token = envelope.Token
                    }
                };

            await WriteRecordAsync(BuildRecord("connection_opened", envelope, session, null, "internal", null, null),
                cancellationToken);
            await AppendIndexAsync(envelope, session, "connection_opened", null, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Skipping websocket telemetry open record because capture storage was unavailable.");
        }
    }

    public async Task RecordInboundAsync(WebSocketMessageEnvelope envelope, CloudSession session, string? messageType,
        CancellationToken cancellationToken = default)
    {
        if (!options.Value.Enabled) return;

        try
        {
            if (_fixtures.TryGetValue((session.SessionId, envelope.ConnectionId), out var fixture))
                fixture.TrackInbound(envelope);
            await WriteRecordAsync(BuildRecord("message_in", envelope, session, messageType, "in", null, null),
                cancellationToken);
            await AppendIndexAsync(envelope, session, "message_in", new Dictionary<string, object?>
            {
                ["messageType"] = messageType
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Skipping websocket telemetry inbound record because capture storage was unavailable.");
        }
    }

    public async Task RecordTurnEventAsync(WebSocketMessageEnvelope envelope, CloudSession session, string eventType,
        IReadOnlyDictionary<string, object?> details, CancellationToken cancellationToken = default)
    {
        if (!options.Value.Enabled) return;

        try
        {
            await WriteRecordAsync(BuildRecord(eventType, envelope, session, null, "internal", null, details),
                cancellationToken);
            await AppendIndexAsync(envelope, session, eventType, details, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Skipping websocket telemetry event {EventType} because capture storage was unavailable.",
                eventType);
        }
    }

    public async Task RecordOutboundAsync(WebSocketMessageEnvelope envelope, CloudSession session,
        IReadOnlyList<WebSocketReply> replies, CancellationToken cancellationToken = default)
    {
        if (!options.Value.Enabled) return;

        try
        {
            var replyTypes = replies
                .Select(reply => ReadReplyType(reply.Text))
                .Where(type => !string.IsNullOrWhiteSpace(type))
                .Select(type => type!)
                .ToArray();

            if (_fixtures.TryGetValue((session.SessionId, envelope.ConnectionId), out var fixture))
                fixture.Complete(envelope, new CapturedWebSocketFixtureStep
                {
                    Text = ParseJsonElement(envelope.Text),
                    Binary = envelope.Binary?.Select(value => (int)value).ToArray(),
                    ExpectedReplyTypes = replyTypes
                });
            await WriteRecordAsync(BuildRecord("message_out", envelope, session, null, "out", replyTypes, null),
                cancellationToken);
            await AppendIndexAsync(envelope, session, "message_out", new Dictionary<string, object?>
            {
                ["replyTypes"] = replyTypes
            }, cancellationToken);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Skipping websocket telemetry outbound record because capture storage was unavailable.");
        }
    }

    public async Task RecordConnectionClosedAsync(WebSocketMessageEnvelope envelope, CloudSession session,
        string reason, CancellationToken cancellationToken = default)
    {
        _fixtures.TryRemove((session.SessionId, envelope.ConnectionId), out var fixture);
        if (!options.Value.Enabled) return;

        try
        {
            await WriteRecordAsync(BuildRecord(
                "connection_closed",
                envelope,
                session,
                null,
                "internal",
                null,
                new Dictionary<string, object?> { ["reason"] = reason }), cancellationToken);
            await AppendIndexAsync(envelope, session, "connection_closed", new Dictionary<string, object?>
            {
                ["reason"] = reason
            }, cancellationToken);

            if (fixture is null) return;
            var steps = fixture.GetCompletedSteps();
            if (steps.Length == 0) return;

            var fixtureName = BuildFixtureName(session, fixture, envelope.ConnectionId);
            var capturedFixture = new CapturedWebSocketFixture
            {
                Name = fixtureName,
                Session = fixture.Session,
                Steps = steps
            };

            var fixtureDirectory = Path.Combine(GetBaseDirectory(), "fixtures");
            Directory.CreateDirectory(fixtureDirectory);
            var fixturePath = Path.Combine(fixtureDirectory, $"{fixtureName}.flow.json");

            await _writeLock.WaitAsync(cancellationToken);
            try
            {
                await File.WriteAllTextAsync(fixturePath, JsonSerializer.Serialize(capturedFixture, JsonOptions),
                    cancellationToken);
            }
            finally
            {
                _writeLock.Release();
            }

            await AppendIndexAsync(envelope, session, "fixture_export", new Dictionary<string, object?>
            {
                ["fixturePath"] = fixturePath,
                ["stepCount"] = steps.Length,
                ["fixtureName"] = fixtureName,
                ["tags"] = BuildFixtureTags(fixtureName),
                ["note"] = BuildFixtureNote(fixtureName)
            }, cancellationToken);

            logger.LogInformation("Exported websocket fixture {FixturePath}", fixturePath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex,
                "Skipping websocket telemetry close record because capture storage was unavailable.");
        }
    }

    private async Task WriteRecordAsync(WebSocketTelemetryRecord record, CancellationToken cancellationToken)
    {
        var directory = GetBaseDirectory();
        Directory.CreateDirectory(directory);
        var filePath = GetDailyEventFilePath(directory);
        var line = JsonSerializer.Serialize(record) + Environment.NewLine;

        await _writeLock.WaitAsync(cancellationToken);
        try
        {
            await File.AppendAllTextAsync(filePath, line, cancellationToken);
        }
        finally
        {
            _writeLock.Release();
        }

        var rawFrameCount = record.BufferedAudioRawFrames;
        var audioBearingPageCount = record.BufferedAudioAudioBearingPages;
        var metadataPageCount = record.BufferedAudioMetadataPages;
        logger.LogDebug(
            "WebSocket telemetry {EventType} session={SessionId} transId={TransId} bufferedBytes={BufferedBytes} rawFrames={RawFrames} audioPages={AudioPages} metadataPages={MetadataPages} replyTypes={ReplyTypes}",
            record.EventType,
            record.SessionId,
            record.TransId,
            record.BufferedAudioBytes,
            rawFrameCount,
            audioBearingPageCount,
            metadataPageCount,
            string.Join(",", record.ReplyTypes));
    }

    private static WebSocketTelemetryRecord BuildRecord(
        string eventType,
        WebSocketMessageEnvelope envelope,
        CloudSession session,
        string? messageType,
        string direction,
        IReadOnlyList<string>? replyTypes,
        IReadOnlyDictionary<string, object?>? details)
    {
        var (frames, bufferedBytes, bufferedChunks) = session.TurnState.SnapshotBufferedAudio();
        var audioPageCounts = BufferedAudioPageClassifier.Describe(frames);
        return new WebSocketTelemetryRecord
        {
            EventType = eventType,
            SessionId = session.SessionId,
            ConnectionId = envelope.ConnectionId,
            Token = envelope.Token,
            HostName = envelope.HostName,
            Path = envelope.Path,
            Kind = envelope.Kind,
            TransId = ReadTransaction(envelope, session),
            MessageType = messageType,
            Direction = direction,
            Text = envelope.Text,
            BinaryLength = envelope.Binary?.Length,
            ReplyTypes = replyTypes ?? [],
            BufferedAudioBytes = bufferedBytes,
            BufferedAudioChunks = bufferedChunks,
            BufferedAudioRawFrames = audioPageCounts.RawFrameCount,
            BufferedAudioMetadataPages = audioPageCounts.MetadataPageCount,
            BufferedAudioAudioBearingPages = audioPageCounts.AudioBearingPageCount,
            FinalizeAttempts = session.TurnState.FinalizeAttemptCount,
            AwaitingTurnCompletion = session.TurnState.AwaitingTurnCompletion,
            Details = details ?? new Dictionary<string, object?>()
        };
    }

    private static string? ReadTransaction(WebSocketMessageEnvelope envelope, CloudSession session)
    {
        var payload = ParseJsonElement(envelope.Text);
        if (payload is { ValueKind: JsonValueKind.Object } &&
            payload.Value.TryGetProperty("transID", out var transaction) &&
            transaction.ValueKind == JsonValueKind.String)
            return transaction.GetString();
        return session.TurnState.TransId ?? session.LastTransId;
    }

    private static string? ReadReplyType(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                ? type.GetString()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private static JsonElement? ParseJsonElement(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            using var document = JsonDocument.Parse(text);
            return document.RootElement.Clone();
        }
        catch
        {
            return null;
        }
    }

    private string GetBaseDirectory()
    {
        return CapturePathResolver.Resolve(
            options.Value.DirectoryPath,
            Directory.GetCurrentDirectory(),
            AppContext.BaseDirectory);
    }

    private async Task AppendIndexAsync(
        WebSocketMessageEnvelope envelope,
        CloudSession session,
        string eventType,
        IReadOnlyDictionary<string, object?>? details,
        CancellationToken cancellationToken)
    {
        var directory = GetBaseDirectory();
        await CaptureIndexWriter.AppendAsync(
            directory,
            "websocket",
            eventType,
            new Dictionary<string, object?>
            {
                ["sessionId"] = session.SessionId,
                ["hostName"] = envelope.HostName,
                ["path"] = envelope.Path,
                ["kind"] = envelope.Kind,
                ["token"] = envelope.Token,
                ["transId"] = ReadTransaction(envelope, session),
                ["eventFilePath"] = GetDailyEventFilePath(directory),
                ["details"] = details
            },
            cancellationToken);
    }

    private static string GetDailyEventFilePath(string directory)
    {
        return Path.Combine(directory, $"{DateTimeOffset.UtcNow:yyyyMMdd}.events.ndjson");
    }

    private static string BuildFixtureName(CloudSession session, CapturedWebSocketFixtureBuilder fixture,
        string connectionId)
    {
        var host = SanitizeName(fixture.Session.HostName);
        var kind = SanitizeName(fixture.Session.Kind);
        var transId = SanitizeName(session.TurnState.TransId ?? session.LastTransId ?? session.SessionId);
        return $"{host}-{kind}-{transId}-{SanitizeName(connectionId)}";
    }

    private static string[] BuildFixtureTags(string fixtureName)
    {
        return fixtureName.Contains("bufferedaudio", StringComparison.OrdinalIgnoreCase) ||
               fixtureName.Contains("shortburst", StringComparison.OrdinalIgnoreCase)
            ? ["stt", "replay", "buffered-audio"]
            : [];
    }

    private static string? BuildFixtureNote(string fixtureName)
    {
        return fixtureName.Contains("bufferedaudio", StringComparison.OrdinalIgnoreCase) ||
               fixtureName.Contains("shortburst", StringComparison.OrdinalIgnoreCase)
            ? "Header-only and mixed short-burst STT replay fixture."
            : null;
    }

    private static string SanitizeName(string value)
    {
        var chars = value
            .ToLowerInvariant()
            .Select(character => char.IsLetterOrDigit(character) ? character : '-')
            .ToArray();

        return string.Join(string.Empty, new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
    }

    private sealed class CapturedWebSocketFixtureBuilder
    {
        public CapturedWebSocketFixtureSession Session { get; init; } = new();
        private readonly object _sync = new();
        private readonly Dictionary<WebSocketMessageEnvelope, int> _pending = [];
        private readonly SortedDictionary<int, CapturedWebSocketFixtureStep> _completed = [];
        private int _nextIndex;

        public void TrackInbound(WebSocketMessageEnvelope envelope)
        {
            lock (_sync) _pending.TryAdd(envelope, _nextIndex++);
        }

        public void Complete(WebSocketMessageEnvelope envelope, CapturedWebSocketFixtureStep step)
        {
            lock (_sync)
            {
                var index = _pending.Remove(envelope, out var pendingIndex) ? pendingIndex : _nextIndex++;
                _completed.Add(index, step);
            }
        }

        public CapturedWebSocketFixtureStep[] GetCompletedSteps()
        {
            lock (_sync) return [.. _completed.Values];
        }
    }
}
