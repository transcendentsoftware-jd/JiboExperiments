using System.Globalization;
using System.Text.Json;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Domain.Models;
using Jibo.Runtime.Abstractions;

namespace Jibo.Cloud.Application.Services;

public sealed partial class JiboInteractionService
{
    private async Task<JiboInteractionDecision> BuildWeatherReportDecisionAsync(
        TurnContext turn,
        string transcript,
        CancellationToken cancellationToken)
    {
        var referenceLocalTime = TryResolveReferenceLocalTime(turn);
        var catalog = await contentCache.GetCatalogAsync(cancellationToken);
        var normalizedTranscript = NormalizeCommandPhrase(transcript);
        var locationQuery = TryResolveWeatherLocationQuery(transcript);
        var weatherDate = ResolveWeatherDateEntity(turn, transcript, normalizedTranscript, referenceLocalTime);
        var isRangeForecastRequest = IsRangeForecastRequest(normalizedTranscript);
        var isOpenEndedForecastRequest = IsOpenEndedForecastRequest(
            normalizedTranscript,
            weatherDate,
            isRangeForecastRequest,
            locationQuery);
        if (ShouldDefaultForecastToTomorrow(
                normalizedTranscript,
                weatherDate,
                isRangeForecastRequest,
                isOpenEndedForecastRequest))
            weatherDate = new WeatherDateEntity("tomorrow", 1, "Tomorrow");

        if (weatherReportProvider is null)
            return new JiboInteractionDecision(
                "weather",
                ChooseWeatherServiceDownReply(catalog)) { ReportSourceFailed = true };

        var weatherCoordinates = string.IsNullOrWhiteSpace(locationQuery)
            ? TryResolveWeatherCoordinates(turn)
            : null;
        // Prefer the robot's known place name (e.g. Pleasant Hill) over OpenWeather's
        // nearest POI label (e.g. Lone Jack) when fetching by GPS.
        var preferredLocationName = string.IsNullOrWhiteSpace(locationQuery)
            ? TryResolveCurrentLocationName(turn)
            : null;
        var useCelsius = ShouldUseCelsius(turn, transcript);
        var isNextWeekForecast = IsNextWeekForecastRequest(normalizedTranscript, isRangeForecastRequest);
        var isThisWeekForecast = IsThisWeekForecastRequest(normalizedTranscript, isRangeForecastRequest);

        if (isNextWeekForecast || isThisWeekForecast || isOpenEndedForecastRequest)
        {
            const int rangeStartOffset = 1;
            var rangeEndOffset = isThisWeekForecast
                ? ResolveThisWeekForecastEndOffset(referenceLocalTime)
                : MaxWeatherForecastDayOffset;
            var weeklySnapshots = new List<(int DayOffset, WeatherReportSnapshot Snapshot)>();
            for (var offset = rangeStartOffset; offset <= rangeEndOffset; offset += 1)
            {
                WeatherReportSnapshot? weeklySnapshot;
                try
                {
                    weeklySnapshot = await weatherReportProvider.GetReportAsync(
                        new WeatherReportRequest(
                            locationQuery,
                            weatherCoordinates?.Latitude,
                            weatherCoordinates?.Longitude,
                            offset == 1,
                            useCelsius,
                            offset,
                            preferredLocationName),
                        cancellationToken);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    weeklySnapshot = null;
                }

                if (weeklySnapshot is not null)
                    weeklySnapshots.Add((
                        offset,
                        ApplyPreferredWeatherLocationName(weeklySnapshot, preferredLocationName, locationQuery)));
            }

            if (weeklySnapshots.Count == 0)
                return await TryBuildAiWeatherFallbackAsync(transcript, locationQuery, cancellationToken) ??
                       new JiboInteractionDecision(
                           "weather",
                           "I couldn't fetch the weather right now. Please try again.");

            var weeklySegments = BuildWeeklyForecastCardSegments(weeklySnapshots, referenceLocalTime);
            var weeklySpokenReply = BuildWeeklyForecastSpokenReply(
                weeklySegments,
                weeklySnapshots[0].Snapshot.LocationName,
                weeklySnapshots[0].Snapshot.UseCelsius,
                isThisWeekForecast);
            var weeklyWeatherPayload = BuildWeeklyWeatherSkillPayload(
                weeklySpokenReply,
                weeklySnapshots[0].Snapshot,
                weeklySegments,
                referenceLocalTime);
            AddWeatherRequestDiagnostics(
                weeklyWeatherPayload,
                transcript,
                normalizedTranscript,
                locationQuery,
                weatherDate,
                isRangeForecastRequest,
                isThisWeekForecast,
                isNextWeekForecast);
            return new JiboInteractionDecision(
                "weather",
                weeklySpokenReply,
                "chitchat-skill",
                weeklyWeatherPayload);
        }

        if (weatherDate.ForecastDayOffset > MaxWeatherForecastDayOffset)
            return new JiboInteractionDecision(
                "weather",
                $"I can forecast up to {MaxWeatherForecastDayOffset} days ahead. Try tomorrow or another day this week.");
        WeatherReportSnapshot? snapshot;
        try
        {
            snapshot = await weatherReportProvider.GetReportAsync(
                new WeatherReportRequest(
                    locationQuery,
                    weatherCoordinates?.Latitude,
                    weatherCoordinates?.Longitude,
                    string.Equals(weatherDate.DateEntity, "tomorrow", StringComparison.OrdinalIgnoreCase),
                    useCelsius,
                    weatherDate.ForecastDayOffset,
                    preferredLocationName),
                cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            snapshot = null;
        }

        if (snapshot is null)
            return await TryBuildAiWeatherFallbackAsync(transcript, locationQuery, cancellationToken) ??
                   new JiboInteractionDecision(
                       "weather",
                       ChooseWeatherServiceDownReply(catalog)) { ReportSourceFailed = true };

        snapshot = ApplyPreferredWeatherLocationName(snapshot, preferredLocationName, locationQuery);
        var spokenReply = BuildWeatherSpokenReply(snapshot, weatherDate, catalog);
        var comment = weatherDate.ForecastDayOffset == 0
            ? ChooseWetNowDryLaterReply(catalog, snapshot, referenceLocalTime)
            : null;
        if (comment is not null)
            spokenReply += " The forecast for today looks drier.";

        var request = TranscriptTextNormalizer.StripTrailingCourtesyWords(normalizedTranscript);
        if (comment is null && weatherDate.ForecastDayOffset == 0 && request is
                ("how is the weather" or "how's the weather" or "how s the weather" or
                 "what is the weather" or "what's the weather" or "what s the weather" or
                 "tell me the weather" or "what do you think of the weather" or "what do you think of this weather"))
        {
            var mimId = "WeatherComment" + ResolveWeatherPromptToken(ResolveWeatherAnimationIcon(snapshot, referenceLocalTime));
            LegacyMimScriptedReplyBuilder.TrySelectMimReply(catalog, randomizer, "weather",
                LegacyMimScriptedReplyBuilder.BuildScriptedContext(referenceLocalTime), null, mimId, [], out comment);
        }
        var weatherPayload = BuildWeatherSkillPayload(spokenReply, snapshot, referenceLocalTime, comment);
        AddWeatherRequestDiagnostics(
            weatherPayload,
            transcript,
            normalizedTranscript,
            locationQuery,
            weatherDate,
            isRangeForecastRequest,
            isThisWeekForecast,
            isNextWeekForecast);
        return new JiboInteractionDecision(
            "weather",
            string.IsNullOrWhiteSpace(comment?.ReplyText) ? spokenReply : $"{spokenReply} {comment.ReplyText}",
            "chitchat-skill",
            weatherPayload);
    }

    // When OpenWeather has nothing for a named place (unknown spelling, a country, a region),
    // let the AI answer with a live web search instead of "the weather service is offline".
    private async Task<JiboInteractionDecision?> TryBuildAiWeatherFallbackAsync(
        string transcript,
        string? locationQuery,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(locationQuery) || knowledgeSearchService?.IsConfigured != true)
            return null;

        await EnsureSearchThinkingPreludeAsync(cancellationToken);
        var decision = await TryBuildKnowledgeSearchDecisionAsync(transcript, cancellationToken);
        return decision is not null &&
               string.Equals(decision.IntentName, "knowledge_search", StringComparison.OrdinalIgnoreCase)
            ? decision
            : null;
    }

    private static WeatherReportSnapshot ApplyPreferredWeatherLocationName(
        WeatherReportSnapshot snapshot,
        string? preferredLocationName,
        string? locationQuery)
    {
        if (string.IsNullOrWhiteSpace(preferredLocationName) ||
            !string.IsNullOrWhiteSpace(locationQuery))
            return snapshot;

        return snapshot with { LocationName = preferredLocationName.Trim() };
    }

    internal const string PrivateReportRecognitionKey = "privateReportRecognition";

    internal sealed record PrivateReportRecognition(string DeviceId, string AccountId, string Context)
    {
        internal string? Token { get; init; }
        internal HubTokenCredentialBinding? Credential { get; init; }
        internal Func<bool>? IsCurrent { get; init; }
        internal Func<CancellationToken, Task<bool>>? RevalidateAsync { get; set; }
        internal Func<Func<ValueTask<bool>>, ValueTask<bool>>? StartAuthorizedSend { get; set; }
        internal string? AuthorizedMemberId { get; set; }
    }

    private async Task<(TurnContext? MemberTurn, bool VerifierUnavailable)> ScopePrivateReportToSpeakerAsync(
        TurnContext turn, CancellationToken cancellationToken)
    {
        if (privateReportSpeakerVerifier is null ||
            (privateReportSpeakerVerifier is StockPrivateReportSpeakerVerifier stock &&
             !stock.SupportsLocalCommitFor(cloudStateStore)))
            return (null, true);

        if (cloudStateStore is null ||
            !turn.Attributes.TryGetValue(PrivateReportRecognitionKey, out var value) ||
            value is not PrivateReportRecognition recognition || recognition.IsCurrent?.Invoke() == false ||
            ResolveGreetingPresenceProfile(turn, recognition.Context).SpeakerId is not { } speaker ||
            string.Equals(speaker, "NOT_TRAINED", StringComparison.OrdinalIgnoreCase) ||
            recognition.Token is not { Length: > 0 } token ||
            recognition.Credential is not { } credential ||
            (!credential.OperationAuthenticated && !privateReportSpeakerVerifier.AcceptsCredentialOnly) ||
            ResolvePrivateReportLoop(recognition, credential.CredentialFingerprint) is not { } loop ||
            !await cloudStateStore.IsHubTokenCredentialBindingCurrentAsync(token, credential, cancellationToken))
            return (null, false);

        var stockVerifier = privateReportSpeakerVerifier as StockPrivateReportSpeakerVerifier;
        StockPrivateReportSpeakerVerifier.Authorization? approval = null;
        string? memberId;
        try
        {
            if (stockVerifier is null)
                memberId = await privateReportSpeakerVerifier.ResolveMemberAsync(
                    token, recognition.DeviceId, loop.LoopId, speaker, turn.TurnId, cancellationToken);
            else
            {
                if (recognition.IsCurrent is { } currentTurn)
                    await stockVerifier.RequestConfirmationAsync(token, recognition.DeviceId, loop.LoopId, speaker,
                        turn.TurnId, currentTurn, cancellationToken);
                approval = await stockVerifier.ResolveApprovalAsync(token, recognition.DeviceId, loop.LoopId, speaker,
                    turn.TurnId, cancellationToken);
                memberId = approval?.Proof.MemberId;
            }
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, true);
        }
        if (string.IsNullOrWhiteSpace(memberId)) return (null, false);

        // Roster discovery cannot enroll a member. Require an active, enrolled member
        // even when the verifier returns an owner-approved alias.
        string[] FindEligibleMembers(string id) => cloudStateStore.GetLoopMembers(loop.LoopId).Where(member =>
            JiboIdentityResolver.IsActiveHumanLoopMember(member) &&
            (member.FaceEnrolled || member.VoiceEnrolled) &&
            member.Id.Equals(id, StringComparison.OrdinalIgnoreCase)).Select(member => member.Id).Take(2).ToArray();
        var members = FindEligibleMembers(memberId);
        if (members.Length != 1 ||
            (recognition.AuthorizedMemberId is { } earlier && earlier != members[0])) return (null, false);

        var canonicalMemberId = members[0];
        bool IsMemberEligible() =>
            ResolvePrivateReportLoop(recognition, credential.CredentialFingerprint)?.LoopId == loop.LoopId &&
            FindEligibleMembers(canonicalMemberId) is [var current] && current == canonicalMemberId;

        Func<Func<ValueTask<bool>>, ValueTask<bool>>? customAuthorization = null;
        if (stockVerifier is null)
        {
            if (!cloudStateStore.SupportsLocalReportCommitChecks) return (null, true);
            try
            {
                customAuthorization = privateReportSpeakerVerifier.BindSendAuthorization(token, recognition.DeviceId,
                    loop.LoopId, speaker, turn.TurnId, canonicalMemberId);
            }
            catch (Exception) when (!cancellationToken.IsCancellationRequested)
            {
                return (null, true);
            }
            if (customAuthorization is null) return (null, true);
        }

        var latestApproval = approval;
        async Task<bool> IsSpeakerStillApprovedAsync(CancellationToken cancellation)
        {
            if (stockVerifier is null)
                return string.Equals(await privateReportSpeakerVerifier.ResolveMemberAsync(token, recognition.DeviceId,
                    loop.LoopId, speaker, turn.TurnId, cancellation), canonicalMemberId, StringComparison.OrdinalIgnoreCase);

            var current = await stockVerifier.ResolveApprovalAsync(token, recognition.DeviceId, loop.LoopId, speaker,
                turn.TurnId, cancellation);
            if (approval?.Proof.Matches(current?.Proof) != true) return false;
            Volatile.Write(ref latestApproval, current);
            return true;
        }

        async Task<bool> RevalidateAsync(CancellationToken cancellation) =>
            recognition.IsCurrent?.Invoke() != false &&
            await cloudStateStore.IsHubTokenCredentialBindingCurrentAsync(token, credential, cancellation) &&
            IsMemberEligible() &&
            await IsSpeakerStillApprovedAsync(cancellation) &&
            IsMemberEligible() &&
            recognition.IsCurrent?.Invoke() != false;

        try
        {
            if (!await RevalidateAsync(cancellationToken)) return (null, false);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            return (null, true);
        }

        recognition.AuthorizedMemberId = canonicalMemberId;
        recognition.RevalidateAsync ??= RevalidateAsync;
        recognition.StartAuthorizedSend ??= start => cloudStateStore.TryStartLocalReportSend(() =>
        {
            if (!IsMemberEligible()) return ValueTask.FromResult(false);
            if (stockVerifier is not null && Volatile.Read(ref latestApproval) is { } approved)
                return stockVerifier.TryStartApprovedSend(token, turn.TurnId, approved, start);
            return customAuthorization is not null &&
                   cloudStateStore.FindIssuedToken(token) is { Kind: "hub" } issued &&
                   issued.Token == token && issued.ExpiresUtc > DateTimeOffset.UtcNow &&
                   HubTokenCredentialBinding.TryRead(issued.Metadata, out var liveCredential) && liveCredential == credential
                ? PrivateReportSendInitiation.TryStart(customAuthorization, start) : ValueTask.FromResult(false);
        });

        return (new TurnContext
        {
            TurnId = turn.TurnId,
            SessionId = turn.SessionId,
            TimestampUtc = turn.TimestampUtc,
            InputMode = turn.InputMode,
            SourceKind = turn.SourceKind,
            WakePhrase = turn.WakePhrase,
            RawTranscript = turn.RawTranscript,
            NormalizedTranscript = turn.NormalizedTranscript,
            DeviceId = turn.DeviceId,
            HostName = turn.HostName,
            RequestId = turn.RequestId,
            ProtocolService = turn.ProtocolService,
            ProtocolOperation = turn.ProtocolOperation,
            FirmwareVersion = turn.FirmwareVersion,
            ApplicationVersion = turn.ApplicationVersion,
            Locale = turn.Locale,
            TimeZone = turn.TimeZone ?? ReadPrivateReportTimeZone(recognition.Context),
            IsFollowUpEligible = turn.IsFollowUpEligible,
            Attributes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["loopId"] = loop.LoopId,
                ["personId"] = canonicalMemberId
            }
        }, false);
    }

    private LoopRecord? ResolvePrivateReportLoop(PrivateReportRecognition recognition, string credentialFingerprint)
    {
        if (cloudStateStore?.ResolveRegisteredDevice(recognition.DeviceId) is not { IsActive: true } robot ||
            cloudStateStore.FindDeviceByAwsCredentialFingerprint(credentialFingerprint) is not { IsActive: true } boundRobot ||
            !string.Equals(boundRobot.DeviceId, robot.DeviceId, StringComparison.OrdinalIgnoreCase))
            return null;

        LoopRecord? loop;
        if (privateReportSpeakerVerifier is StockPrivateReportSpeakerVerifier)
        {
            var ownership = cloudStateStore.GetUserDeviceLink(robot.DeviceId);
            loop = ownership is null ? null : JiboIdentityResolver.FindStockReportLoop(cloudStateStore, robot, ownership.UserId);
        }
        else
        {
            var accountLoops = cloudStateStore.GetLoops().Where(candidate => !candidate.IsSuspended &&
                string.Equals(candidate.OwnerAccountId, recognition.AccountId, StringComparison.OrdinalIgnoreCase)).ToArray();
            var canonical = string.IsNullOrWhiteSpace(robot.RobotId)
                ? []
                : accountLoops.Where(candidate =>
                    string.Equals(candidate.RobotId, robot.RobotId, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(candidate.RobotFriendlyId, robot.RobotId, StringComparison.OrdinalIgnoreCase)).ToArray();
            var matches = canonical.Length > 0 ? canonical : accountLoops.Where(candidate =>
                string.Equals(candidate.RobotId, robot.DeviceId, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate.RobotFriendlyId, robot.DeviceId, StringComparison.OrdinalIgnoreCase)).ToArray();
            loop = matches.Length == 1 ? matches[0] : null;
        }
        if (loop is null) return null;
        var context = recognition.Context;

        bool MatchesRobot(string? value) => string.IsNullOrWhiteSpace(value) ||
            string.Equals(value, recognition.DeviceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, robot.DeviceId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, robot.RobotId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(value, JiboCloudProtocolService.StockOwnerPlaceholderId(loop.LoopId),
                StringComparison.OrdinalIgnoreCase);

        if (SessionRobotIdentityBinder.TryReadGeneralRobotIdentity(context, out var observed, out _) &&
            !MatchesRobot(observed) && !string.Equals(observed, loop.LoopId, StringComparison.OrdinalIgnoreCase))
            return null;

        JsonDocument document;
        try { document = JsonDocument.Parse(context); }
        catch (JsonException) { return null; }
        using var parsed = document;
        if (parsed.RootElement is { ValueKind: JsonValueKind.Object } data &&
            data.TryGetProperty("runtime", out var runtime) && runtime.ValueKind == JsonValueKind.Object &&
            runtime.TryGetProperty("loop", out var reportedLoop) && reportedLoop.ValueKind == JsonValueKind.Object)
        {
            if (reportedLoop.TryGetProperty("loopId", out var loopId) &&
                (loopId.ValueKind != JsonValueKind.String ||
                 !string.Equals(loopId.GetString(), loop.LoopId, StringComparison.OrdinalIgnoreCase)))
                return null;
            if (reportedLoop.TryGetProperty("jibo", out var jibo) && jibo.ValueKind == JsonValueKind.Object &&
                jibo.TryGetProperty("id", out var id) &&
                (id.ValueKind != JsonValueKind.String || !MatchesRobot(id.GetString())))
                return null;
        }
        return loop;
    }

    private static string? ReadPrivateReportTimeZone(string context)
    {
        try
        {
            using var document = JsonDocument.Parse(context);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("runtime", out var runtime) ||
                runtime.ValueKind != JsonValueKind.Object ||
                !runtime.TryGetProperty("location", out var location) ||
                location.ValueKind != JsonValueKind.Object)
                return null;

            if (TryReadStringProperty(location, "timeZone", "timezone") is { } zone) return zone;

            var iso = TryReadStringProperty(location, "iso");
            if (iso is null || !DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var timestamp)) return null;
            if (iso.EndsWith('Z')) return "UTC";
            return iso.Length >= 6 && (iso[^6] is '+' or '-') && iso[^3] == ':'
                ? timestamp.ToString("zzz", CultureInfo.InvariantCulture)
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<JiboInteractionDecision> BuildCommuteReportDecisionAsync(
        TurnContext turn,
        CancellationToken cancellationToken,
        bool standalone = false)
    {
        var (memberTurn, verifierUnavailable) = await ScopePrivateReportToSpeakerAsync(turn, cancellationToken);
        if (verifierUnavailable)
            return new JiboInteractionDecision("commute",
                "Spoken commute reports are unavailable right now.") { ReportSourceFailed = true };
        if (memberTurn is null)
            return new JiboInteractionDecision("commute",
                "I need to recognize who's speaking before I share commute information.") { ReportRecognitionRequired = true };

        var catalog = await contentCache.GetCatalogAsync(cancellationToken);

        if (commuteReportProvider is null)
            return new JiboInteractionDecision(
                "commute",
                ChooseCommuteServiceDownReply(catalog)) { ReportSourceFailed = true };

        CommuteReportSnapshot? snapshot;
        try
        {
            snapshot = await commuteReportProvider.GetReportAsync(memberTurn, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            snapshot = null;
        }

        if (snapshot is null)
            return new JiboInteractionDecision(
                "commute",
                ChooseCommuteServiceDownReply(catalog)) { ReportSourceFailed = true };

        if (snapshot.RequiresSetup)
            return new JiboInteractionDecision(
                "commute_setup",
                ChooseCommuteAppSetupReply(catalog));

        var duration = Math.Max(1, snapshot.DurationMinutes);
        var commuteReply = standalone
            ? $"For your commute, my estimate is about {duration} {(duration == 1 ? "minute" : "minutes")}."
            : BuildCommuteSpokenReply(snapshot, catalog);
        var commutePayload = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            ["skillId"] = "report-skill",
            ["cloudSkill"] = "commute",
            ["commute_view_enabled"] = true,
            ["commute_anim_cat"] = "commute",
            ["commute_anim_meta"] = ResolveCommuteAnimationMeta(snapshot),
            ["commute_duration_minutes"] = snapshot.DurationMinutes,
            ["commute_extra_minutes"] = snapshot.ExtraMinutes,
            ["commute_mode"] = snapshot.Mode,
            ["esml"] =
                $"<speak><anim cat='commute' meta='{ResolveCommuteAnimationMeta(snapshot)}' nonBlocking='true' /><break size='0.75'/><es cat='neutral' filter='!ssa-only, !sfx-only' endNeutral='true'>{EscapeForEsml(commuteReply)}</es></speak>"
        };
        return new JiboInteractionDecision(
            "commute",
            commuteReply,
            "report-skill",
            commutePayload);
    }

    private async Task<JiboInteractionDecision> BuildCalendarReportDecisionAsync(
        TurnContext turn,
        CancellationToken cancellationToken,
        bool standalone = false,
        bool todayOnly = false)
    {
        var (memberTurn, verifierUnavailable) = await ScopePrivateReportToSpeakerAsync(turn, cancellationToken);
        if (verifierUnavailable)
            return new JiboInteractionDecision("calendar",
                "Spoken calendar reports are unavailable right now.") { ReportSourceFailed = true };
        if (memberTurn is null)
            return new JiboInteractionDecision("calendar",
                "I need to recognize who's speaking before I share a calendar.") { ReportRecognitionRequired = true };

        var catalog = await contentCache.GetCatalogAsync(cancellationToken);

        if (calendarReportProvider is null)
            return new JiboInteractionDecision(
                "calendar",
                ChooseCalendarServiceDownReply(catalog),
                "report-skill",
                BuildCalendarSkillPayload(null)) { ReportSourceFailed = true };

        CalendarReportSnapshot? snapshot;
        try
        {
            snapshot = await calendarReportProvider.GetReportAsync(memberTurn, cancellationToken);
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            snapshot = null;
        }

        if (snapshot is null || snapshot.HasServiceError)
            return new JiboInteractionDecision(
                "calendar",
                ChooseCalendarServiceDownReply(catalog),
                "report-skill",
                BuildCalendarSkillPayload(null)) { ReportSourceFailed = true };

        var requestWords = NormalizeCommandPhrase(turn.NormalizedTranscript ?? turn.RawTranscript ?? string.Empty)
            .Split(' ');
        var tomorrowOnly = standalone && requestWords.Contains("tomorrow", StringComparer.Ordinal);
        var onlyToday = todayOnly || (standalone && requestWords.Contains("today", StringComparer.Ordinal));
        var calendarReply = BuildCalendarSpokenReply(snapshot, catalog, tomorrowOnly, onlyToday);
        return new JiboInteractionDecision(
            "calendar",
            calendarReply,
            "report-skill",
            BuildCalendarSkillPayload(snapshot));
    }

    private async Task<JiboInteractionDecision> BuildNewsDecisionAsync(
        TurnContext turn,
        string transcript,
        JiboExperienceCatalog catalog,
        CancellationToken cancellationToken,
        bool includeOutro = true)
    {
        var preferredCategories = ResolvePreferredNewsCategories(turn, transcript);
        if (newsBriefingProvider is not null)
            try
            {
                var snapshot = await newsBriefingProvider.GetBriefingAsync(
                    new NewsBriefingRequest(preferredCategories),
                    cancellationToken);

                if (snapshot?.Headlines.Count > 0)
                    return BuildProviderNewsDecision(
                        snapshot,
                        catalog,
                        preferredCategories,
                        MaxNewsHeadlines,
                        includeOutro);

                var providerStatus = ResolveNewsProviderStatus(snapshot);
                var providerMessage = snapshot?.ProviderMessage;
                var providerEndpoint = snapshot?.ProviderEndpoint;
                var providerHttpStatusCode = snapshot?.ProviderHttpStatusCode;
                var providerErrorCode = snapshot?.ProviderErrorCode;

                var fallbackBriefingWhenEmpty = randomizer.Choose(catalog.NewsBriefings);
                return BuildNewsDecision(
                    fallbackBriefingWhenEmpty,
                    null,
                    preferredCategories.Count > 0 ? preferredCategories : null,
                    null,
                    BuildNewsProviderDiagnostics(
                        providerStatus,
                        preferredCategories,
                        MaxNewsHeadlines,
                        snapshot?.Headlines.Count ?? 0,
                        providerMessage,
                        providerHttpStatusCode,
                        providerEndpoint,
                        providerErrorCode));
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch
            {
                // Provider failures should never block baseline news behavior.
                var fallbackBriefingOnError = randomizer.Choose(catalog.NewsBriefings);
                return BuildNewsDecision(
                    fallbackBriefingOnError,
                    null,
                    preferredCategories.Count > 0 ? preferredCategories : null,
                    null,
                    BuildNewsProviderDiagnostics(
                        "provider_exception",
                        preferredCategories,
                        MaxNewsHeadlines));
            }

        var fallbackBriefing = randomizer.Choose(catalog.NewsBriefings);
        return BuildNewsDecision(
            fallbackBriefing,
            null,
            preferredCategories.Count > 0 ? preferredCategories : null,
            null,
            BuildNewsProviderDiagnostics(
                "provider_unavailable",
                preferredCategories,
                MaxNewsHeadlines));
    }
}
