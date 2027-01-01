using System.Text.Json;
using Jibo.Cloud.Domain.Models;
using Jibo.Runtime.Abstractions;

namespace Jibo.Cloud.Application.Services;

public sealed class ProtocolToTurnContextMapper
{
    public static TurnContext MapListenMessage(WebSocketMessageEnvelope envelope, CloudSession session,
        string messageType)
    {
        var turnState = session.TurnState;
        var protocolOperation = messageType.ToLowerInvariant();
        var attributes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["messageType"] = messageType
        };
        var text = ExtractTranscript(envelope.Text, attributes);

        if (string.Equals(envelope.Kind, "neo-hub-proactive", StringComparison.OrdinalIgnoreCase))
            attributes["isProactiveSocket"] = true;

        if (!string.IsNullOrWhiteSpace(turnState.TransId)) attributes["transID"] = turnState.TransId;

        if (!string.IsNullOrWhiteSpace(session.AccountId)) attributes["accountId"] = session.AccountId;
        if (session.Metadata.TryGetValue("registeredDeviceId", out var registeredDeviceId) &&
            registeredDeviceId is string registeredDeviceIdText &&
            !string.IsNullOrWhiteSpace(registeredDeviceIdText))
            attributes["registeredDeviceId"] = registeredDeviceIdText;
        if (session.Metadata.TryGetValue("registeredRobotId", out var registeredRobotId) &&
            registeredRobotId is string registeredRobotIdText)
            attributes["registeredRobotId"] = registeredRobotIdText;

        var robotFriendlyId = SessionRobotIdentityBinder.ResolveRobotFriendlyId(session, turnState.ContextPayload);
        if (!string.IsNullOrWhiteSpace(robotFriendlyId))
        {
            attributes["deviceId"] = robotFriendlyId;
            attributes["robotId"] = robotFriendlyId;
            attributes["robotID"] = robotFriendlyId;
            attributes["friendlyId"] = robotFriendlyId;
            attributes["robotFriendlyId"] = robotFriendlyId;
        }
        else if (!string.IsNullOrWhiteSpace(session.DeviceId))
        {
            attributes["deviceId"] = session.DeviceId;
        }

        if (session.Metadata.TryGetValue("loopId", out var loopId) &&
            loopId is string loopIdText &&
            !string.IsNullOrWhiteSpace(loopIdText))
            attributes["loopId"] = loopIdText;

        if (!string.IsNullOrWhiteSpace(turnState.ContextPayload)) attributes["context"] = turnState.ContextPayload;

        if (session.Metadata.TryGetValue("lastClockDomain", out var lastClockDomain) &&
            lastClockDomain is string lastClockDomainText &&
            !string.IsNullOrWhiteSpace(lastClockDomainText))
            attributes["lastClockDomain"] = lastClockDomainText;

        if (session.Metadata.TryGetValue("pendingProactivityOffer", out var pendingProactivityOffer) &&
            pendingProactivityOffer is string pendingProactivityOfferText &&
            !string.IsNullOrWhiteSpace(pendingProactivityOfferText))
            attributes["pendingProactivityOffer"] = pendingProactivityOfferText;

        if (session.Metadata.TryGetValue("sleepState", out var sleepState) &&
            sleepState is string sleepStateText &&
            !string.IsNullOrWhiteSpace(sleepStateText))
            attributes["sleepState"] = sleepStateText;

        foreach (var pair in session.Metadata)
        {
            if ((!pair.Key.StartsWith("personalReport", StringComparison.OrdinalIgnoreCase) &&
                 !pair.Key.StartsWith("householdList", StringComparison.OrdinalIgnoreCase) &&
                 !pair.Key.StartsWith("chitchat", StringComparison.OrdinalIgnoreCase) &&
                 !pair.Key.StartsWith("greetings", StringComparison.OrdinalIgnoreCase)) ||
                pair.Value is null)
                continue;

            attributes[pair.Key] = pair.Value;
        }

        if (session.Metadata.TryGetValue(SkillListenOwnership.LastContextSkillIdKey, out var lastContextSkillId) &&
            lastContextSkillId is string lastContextSkillIdText &&
            !string.IsNullOrWhiteSpace(lastContextSkillIdText))
            attributes[SkillListenOwnership.LastContextSkillIdKey] = lastContextSkillIdText;

        attributes["listenHotphrase"] = turnState.ListenHotphrase;

        if (turnState.ListenRules.Count > 0) attributes["listenRules"] = turnState.ListenRules;

        if (turnState.ListenAsrHints.Count > 0) attributes["listenAsrHints"] = turnState.ListenAsrHints;

        attributes["followUpOpen"] = session.FollowUpOpen;
        if (!string.IsNullOrWhiteSpace(session.LastListenType))
            attributes["lastListenType"] = session.LastListenType;

        if (turnState.BufferedAudioBytes > 0)
        {
            var audioPageCounts = BufferedAudioPageClassifier.Describe(turnState.BufferedAudioFrames);
            attributes["bufferedAudioBytes"] = turnState.BufferedAudioBytes;
            attributes["bufferedAudioChunks"] = turnState.BufferedAudioChunkCount;
            attributes["bufferedAudioRawFrames"] = audioPageCounts.RawFrameCount;
            attributes["bufferedAudioMetadataPages"] = audioPageCounts.MetadataPageCount;
            attributes["bufferedAudioAudioBearingPages"] = audioPageCounts.AudioBearingPageCount;
            attributes["bufferedAudioFrames"] =
                turnState.BufferedAudioFrames.Select(frame => frame.ToArray()).ToArray();
        }

        if (!string.IsNullOrWhiteSpace(turnState.AudioTranscriptHint))
            attributes["audioTranscriptHint"] = turnState.AudioTranscriptHint;

        if (turnState.FinalizeAttemptCount > 0) attributes["finalizeAttemptCount"] = turnState.FinalizeAttemptCount;

        return new TurnContext
        {
            SessionId = session.SessionId,
            InputMode = session.FollowUpOpen ? TurnInputMode.FollowUp : TurnInputMode.DirectText,
            SourceKind = TurnSourceKind.Api,
            RawTranscript = text,
            NormalizedTranscript = text?.Trim(),
            DeviceId = robotFriendlyId ?? session.DeviceId,
            HostName = envelope.HostName,
            RequestId = envelope.ConnectionId,
            ProtocolService = "neo-hub",
            ProtocolOperation = protocolOperation,
            FirmwareVersion = session.Metadata.TryGetValue("firmwareVersion", out var firmwareVersion)
                ? firmwareVersion as string
                : null,
            ApplicationVersion = session.Metadata.TryGetValue("applicationVersion", out var applicationVersion)
                ? applicationVersion as string
                : null,
            IsFollowUpEligible = true,
            Attributes = attributes
        };
    }

    internal static string? ExtractTranscript(string? text, IDictionary<string, object?> attributes)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;

        try
        {
            using var document = JsonDocument.Parse(text);
            var root = document.RootElement;

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object) return null;

            if (data.TryGetProperty("intent", out var intent) && intent.ValueKind == JsonValueKind.String)
                attributes["clientIntent"] = intent.GetString();

            if (data.TryGetProperty("triggerSource", out var triggerSource) &&
                triggerSource.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(triggerSource.GetString()))
                attributes["triggerSource"] = triggerSource.GetString();

            if (data.TryGetProperty("triggerData", out var triggerData) &&
                triggerData.ValueKind == JsonValueKind.Object &&
                triggerData.TryGetProperty("looperID", out var triggerLooperId) &&
                triggerLooperId.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(triggerLooperId.GetString()))
                attributes["triggerLooperId"] = triggerLooperId.GetString();

            if (data.TryGetProperty("rules", out var rules) && rules.ValueKind == JsonValueKind.Array)
                attributes["clientRules"] = rules.EnumerateArray()
                    .Where(item => item.ValueKind == JsonValueKind.String)
                    .Select(item => item.GetString() ?? string.Empty)
                    .Where(rule => !string.IsNullOrWhiteSpace(rule))
                    .ToArray();

            if (data.TryGetProperty("entities", out var entities) && entities.ValueKind == JsonValueKind.Object)
                attributes["clientEntities"] = entities.Clone();

            if (data.TryGetProperty("text", out var transcript) && transcript.ValueKind == JsonValueKind.String)
            {
                var value = transcript.GetString();
                var intentName = intent.ValueKind == JsonValueKind.String ? intent.GetString() : null;
                var isReportIntent = string.Equals(intentName, "requestCalendar", StringComparison.OrdinalIgnoreCase) ||
                                     string.Equals(intentName, "requestCommute", StringComparison.OrdinalIgnoreCase);
                if (!string.IsNullOrWhiteSpace(value) || !isReportIntent)
                    return value;
            }

            if (data.TryGetProperty("asr", out var asr) &&
                asr.ValueKind == JsonValueKind.Object &&
                asr.TryGetProperty("text", out var asrText) &&
                asrText.ValueKind == JsonValueKind.String)
                return asrText.GetString();

            if (data.TryGetProperty("transcriptHint", out var transcriptHint) &&
                transcriptHint.ValueKind == JsonValueKind.String)
                return transcriptHint.GetString();

            return intent.ValueKind == JsonValueKind.String ? intent.GetString() : null;
        }
        catch
        {
            return text;
        }
    }
}
