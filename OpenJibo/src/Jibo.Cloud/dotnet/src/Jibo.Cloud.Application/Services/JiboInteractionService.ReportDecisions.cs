using System.Globalization;
using System.Text.Json;
using Jibo.Cloud.Application.Abstractions;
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

    internal const string PrivateReportLoopKey = "privateReportLoopId";

    private TurnContext? ScopePrivateReportToSpeaker(TurnContext turn)
    {
        // The transport grants this turn access only for a fresh context on its issued robot session.
        if (cloudStateStore is null || ResolveGreetingPresenceProfile(turn).SpeakerId is not { } speaker ||
            string.Equals(speaker, "NOT_TRAINED", StringComparison.OrdinalIgnoreCase) ||
            ReadTenantAttribute(turn, PrivateReportLoopKey) is not { } loopId ||
            !cloudStateStore.GetLoops().Any(loop => !loop.IsSuspended &&
                loop.LoopId.Equals(loopId, StringComparison.OrdinalIgnoreCase)))
            return null;

        // A roster name or self-reported account is not a membership link.
        var members = cloudStateStore.GetLoopMembers(loopId).Where(member =>
            JiboIdentityResolver.IsActiveHumanLoopMember(member) &&
            member.Id.Equals(speaker, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
        if (members.Length != 1) return null;

        return new TurnContext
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
            TimeZone = turn.TimeZone ?? ReadPrivateReportTimeZone(turn),
            IsFollowUpEligible = turn.IsFollowUpEligible,
            Attributes = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["loopId"] = loopId,
                ["personId"] = members[0].Id
            }
        };
    }

    private static string? ReadPrivateReportTimeZone(TurnContext turn)
    {
        var context = ReadTenantAttribute(turn, "context");
        if (context is null) return null;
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
        if (ScopePrivateReportToSpeaker(turn) is not { } memberTurn)
            return new JiboInteractionDecision("commute",
                "I need to recognize who's speaking before I share commute information.") { ReportSourceFailed = true };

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
        bool standalone = false)
    {
        if (ScopePrivateReportToSpeaker(turn) is not { } memberTurn)
            return new JiboInteractionDecision("calendar",
                "I need to recognize who's speaking before I share a calendar.") { ReportSourceFailed = true };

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

        var request = NormalizeCommandPhrase(turn.NormalizedTranscript ?? turn.RawTranscript ?? string.Empty);
        var tomorrowOnly = standalone && request.Split(' ').Contains("tomorrow", StringComparer.Ordinal);
        var calendarReply = BuildCalendarSpokenReply(snapshot, catalog, tomorrowOnly);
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
