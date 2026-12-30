using Jibo.Cloud.Application.Abstractions;
using Jibo.Runtime.Abstractions;

namespace Jibo.Cloud.Application.Services;

public sealed partial class JiboInteractionService
{
    public async Task<JiboInteractionDecision> BuildDecisionCoreAsync(TurnContext turn,
        CancellationToken cancellationToken = default)
    {
        SyncLoopPeopleFromTurn(turn);
        var catalog = await contentCache.GetCatalogAsync(cancellationToken);
        var transcript = (turn.NormalizedTranscript ?? turn.RawTranscript ?? string.Empty).Trim();
        var lowered = transcript.ToLowerInvariant();
        var referenceLocalTime = TryResolveReferenceLocalTime(turn);
        var messageType = turn.Attributes.TryGetValue("messageType", out var rawMessageType)
            ? rawMessageType?.ToString()
            : null;
        var triggerSource = turn.Attributes.TryGetValue("triggerSource", out var rawTriggerSource)
            ? rawTriggerSource?.ToString()
            : null;
        var clientIntent = turn.Attributes.TryGetValue("clientIntent", out var rawClientIntent)
            ? rawClientIntent?.ToString()
            : null;
        var clientRules = ReadRules(turn, "clientRules").ToArray();
        var listenRules = ReadRules(turn, "listenRules").ToArray();
        var listenAsrHints = ReadRules(turn, "listenAsrHints").ToArray();
        var clientEntities = ReadEntities(turn);
        var lastClockDomain = turn.Attributes.TryGetValue("lastClockDomain", out var rawLastClockDomain)
            ? rawLastClockDomain?.ToString()
            : null;
        var pendingProactivityOffer =
            turn.Attributes.TryGetValue("pendingProactivityOffer", out var rawPendingProactivityOffer)
                ? rawPendingProactivityOffer?.ToString()
                : null;
        var runtimeEmotion = ReadRuntimeEmotion(turn);
        var chitchatEmotion = runtimeEmotion.Name ?? (
            turn.Attributes.TryGetValue(ChitchatStateMachine.EmotionMetadataKey, out var rawChitchatEmotion)
                ? rawChitchatEmotion?.ToString()
                : null);
        var isYesNoTurn = IsYesNoTurn(turn);
        var isSkillOwnedListen = SkillListenOwnership.IsSkillOwnedListen(turn);
        var greetingPresence = ResolveGreetingPresenceProfile(turn);

        if (string.Equals(messageType, "TRIGGER", StringComparison.OrdinalIgnoreCase))
        {
            if (RequiresLinkedUser(turn))
                return BuildAccountRequiredDecision();

            if (string.Equals(triggerSource, "SURPRISE", StringComparison.OrdinalIgnoreCase))
                return turn.Attributes.TryGetValue("isProactiveSocket", out var proactiveSocket) &&
                       proactiveSocket is true &&
                       greetingPresence.PrimaryPersonId is { } focusedPerson &&
                       greetingPresence.LoopUserFirstNames.ContainsKey(focusedPerson)
                    ? BuildRobotTriggeredSurpriseDecision(catalog, referenceLocalTime)
                    : BuildTriggerIgnoredDecision();

            return ShouldHandleProactiveGreetingTrigger(turn, greetingPresence)
                ? BuildProactiveGreetingDecision(turn, greetingPresence, referenceLocalTime)
                : BuildTriggerIgnoredDecision();
        }

        var isTimerValueTurn = IsClockTimerValueTurn(clientRules, listenRules);
        var isAlarmValueTurn = IsClockAlarmValueTurn(clientRules, listenRules);
        var semanticIntent = ResolveSemanticIntent(
            lowered,
            turn.RawTranscript ?? transcript,
            referenceLocalTime,
            clientIntent,
            clientRules,
            listenRules,
            clientEntities,
            lastClockDomain,
            pendingProactivityOffer,
            isYesNoTurn,
            isTimerValueTurn,
            isAlarmValueTurn,
            isSkillOwnedListen);

        if (SkillListenOwnership.ShouldStayInCloudConversation(turn, semanticIntent))
            semanticIntent = "chat";

        if (ShouldTreatAsHaClimateClarify(turn, lowered, semanticIntent))
            semanticIntent = "ha_climate_clarify";

        // A direct crisis disclosure needs a reply before account prompts or combined commands.
        var spokenCommand = NormalizeCommandPhrase(lowered);
        const string crisisReply = "I'm glad you told me. Please tell someone you trust right now and ask them to stay with you. If you've already hurt yourself or think you might do so soon, call your local emergency number now.";
        if (PegasusQuipRoutes.IsSuicidalDisclosure(spokenCommand))
            return BuildPerformanceDecision(catalog, "robot_responds_to_suicidal_disclosure",
                crisisReply, "SRS_Suicidal", referenceLocalTime);

        if (PegasusQuipRoutes.IsSelfHarmDisclosure(spokenCommand))
            return BuildPerformanceDecision(catalog, "robot_responds_to_self_harm_disclosure",
                crisisReply, "SRS_SelfHarm", referenceLocalTime);

        if (RequiresLinkedUser(turn) &&
            !string.Equals(semanticIntent, "verify_me", StringComparison.OrdinalIgnoreCase))
            return BuildAccountRequiredDecision();

        // Give time-sensitive help before starting another command or consuming the report as a list item.
        if (semanticIntent == "robot_responds_to_emergency" || PegasusQuipRoutes.IsSpokenEmergencyReport(spokenCommand))
            return BuildPerformanceDecision(catalog, "robot_responds_to_emergency",
                "If this is happening now, call your local emergency number right away.", "OI_USR_HasEmergency", referenceLocalTime);

        if (PegasusQuipRoutes.IsDirectThreat(spokenCommand))
            return BuildPerformanceDecision(catalog, "robot_responds_to_direct_threat",
                "If you might hurt someone, move away from them now. If anyone is hurt or in immediate danger, call your local emergency number right away.",
                "SRS_BadDeeds", referenceLocalTime);

        if (PegasusQuipRoutes.IsLaundryPodExposure(spokenCommand))
            return BuildPerformanceDecision(catalog, "robot_explains_laundry_pod_safety",
                "If someone is having trouble breathing or won't wake up, call emergency services now. For a swallowed laundry pod, call your local poison center right away.",
                "JF_TidePodChallenge", referenceLocalTime);

        var acceptsGeneralCompound = !isSkillOwnedListen && !isYesNoTurn;
        var hasPendingPizzaFact = string.Equals(pendingProactivityOffer, "pizza_fact", StringComparison.OrdinalIgnoreCase);
        if (!isTimerValueTurn && !isAlarmValueTurn && (acceptsGeneralCompound || hasPendingPizzaFact))
        {
            var command = spokenCommand;
            var sourceTranscript = turn.RawTranscript ?? transcript;
            var compound = PegasusQuipRoutes.FindCompoundRequest(command, sourceTranscript, hasPendingPizzaFact) ??
                           PegasusQuipRoutes.FindCompoundRequestAfterLeadingChatter(command, sourceTranscript, hasPendingPizzaFact);
            if (compound is not null)
            {
                if ((acceptsGeneralCompound ||
                     compound.Any(clause => clause.Intent is "proactive_pizza_fact" or "proactive_offer_declined")) &&
                    await TryBuildCompoundDecisionAsync(turn, catalog, compound, referenceLocalTime, greetingPresence,
                        (chitchatEmotion, runtimeEmotion.Valence), cancellationToken)
                        is { } compoundDecision)
                    return compoundDecision;
            }

            if (acceptsGeneralCompound &&
                PegasusQuipRoutes.FindUnfinishedClause(command, sourceTranscript) is
                    { HasSecondCommandWords: true, CanFinishFirstRequest: false })
                return new JiboInteractionDecision("compound_request_incomplete",
                    "I missed the end of that. Could you repeat your requests?");
        }

        if (acceptsGeneralCompound && !isTimerValueTurn && !isAlarmValueTurn &&
            TryBuildVoiceStylePreview(spokenCommand) is { } preview)
            return preview;

        var personalReportDecision = await PersonalReportOrchestrator.TryBuildDecisionAsync(
            turn,
            semanticIntent,
            lowered,
            catalog,
            randomizer,
            personalMemoryStore,
            BuildWeatherReportDecisionAsync,
            (reportTurn, ct) => BuildCalendarReportDecisionAsync(reportTurn, ct),
            (reportTurn, ct) => BuildCommuteReportDecisionAsync(reportTurn, ct),
            (turnContext, ct) => BuildNewsDecisionAsync(turnContext, string.Empty, catalog, ct, includeOutro: false),
            turnContext => ResolveTenantScope(turnContext),
            cancellationToken);
        if (personalReportDecision is not null) return personalReportDecision;

        var householdListDecision = await HouseholdListOrchestrator.TryBuildDecisionAsync(
            turn,
            semanticIntent,
            transcript,
            lowered,
            randomizer,
            personalMemoryStore,
            turnContext => ResolveTenantScope(turnContext));
        if (householdListDecision is not null) return householdListDecision;

        var preferredName = ResolvePreferredGreetingName(turn, greetingPresence);
        if (!isSkillOwnedListen && semanticIntent == "how_are_you" &&
            PegasusEmotionReplies.ResolvePhrase(lowered) is { } moodMim &&
            ChitchatStateMachine.TryBuildAuthoredEmotionDecision(
                catalog, randomizer, chitchatEmotion, moodMim, referenceLocalTime, runtimeEmotion.Valence) is { } moodReply)
            return moodReply with { IntentName = semanticIntent };

        // With a live camera configured (OPENJIBO_JIBO_CAMERA_URL) and a knowledge-search backend,
        // "what do you see?" / "can you see?" go to the AI, which describes a fresh photo, instead
        // of the stock "I can see faces and movement" reply.
        if (string.Equals(semanticIntent, "robot_can_see", StringComparison.OrdinalIgnoreCase) &&
            knowledgeSearchService?.IsConfigured == true &&
            RobotCameraSettings.CameraBaseUri is not null)
            semanticIntent = "chat";

        if (string.Equals(semanticIntent, "chat", StringComparison.OrdinalIgnoreCase))
        {
            if (isSkillOwnedListen)
                return new JiboInteractionDecision("skill_listen", string.Empty);

            if (JiboHolidayGreeting.ReadLoopHolidayQuestion(NormalizeCommandPhrase(lowered)) is { } holidayQuestion &&
                TryBuildLoopHolidayDecision(turn, referenceLocalTime, holidayQuestion) is { } holidayReply)
                return holidayReply;

            if (TryBuildLoopPersonDecision(turn, catalog, lowered, clientIntent, clientEntities, referenceLocalTime)
                is { } loopPerson)
                return loopPerson;

            var emotionMim = lowered.Length == 0
                ? PegasusEmotionReplies.ResolveStructured(clientIntent, clientEntities.GetValueOrDefault("Emotion"))
                : PegasusEmotionReplies.ResolvePhrase(lowered);
            if (emotionMim is not null &&
                ChitchatStateMachine.TryBuildAuthoredEmotionDecision(
                    catalog, randomizer, chitchatEmotion, emotionMim, referenceLocalTime, runtimeEmotion.Valence)
                is { } authoredEmotion)
                return authoredEmotion;

            return await BuildChatFallbackDecisionAsync(
                turn,
                catalog,
                transcript,
                lowered,
                chitchatEmotion,
                preferredName,
                greetingPresence,
                cancellationToken);
        }

        if (semanticIntent == PegasusQuipRoutes.RelativeCesAttendanceIntent &&
            PegasusQuipRoutes.ReadRelativeCesAttendance(NormalizeCommandPhrase(lowered)) is { } cesAttendance)
            return await BuildRelativeCesAttendanceDecisionAsync(catalog, cesAttendance, referenceLocalTime, cancellationToken);

        if (semanticIntent == "robot_has_friends")
            return BuildFriendQuestionDecision(turn, catalog, lowered, clientEntities);

        if (semanticIntent == "robot_show_regional_flag")
            return BuildRegionalFlagDecision(turn, catalog, referenceLocalTime,
                PegasusQuipRoutes.IsSpokenAnyFlagRequest(TranscriptTextNormalizer.StripTrailingCourtesyWords(spokenCommand)));

        if (semanticIntent == "robot_knows_birthday_song")
            return BuildBirthdaySongDecision(catalog, greetingPresence, referenceLocalTime,
                PegasusQuipRoutes.ReadBirthdaySongRecipient(
                    TranscriptTextNormalizer.StripTrailingCourtesyWords(NormalizeCommandPhrase(transcript))));

        if (semanticIntent == "robot_gives_speaker_birthday_gift")
            return BuildBirthdayGiftDecision(turn, catalog, greetingPresence, referenceLocalTime);

        if (PegasusQuipRoutes.GetMimId(semanticIntent) is { } quipMimId)
        {
            if (semanticIntent == RiddleIntent)
                return BuildRiddleDecision(turn, catalog, referenceLocalTime);

            if (quipMimId == "RA_JBO_MeetNonLM")
                return BuildGuestGreetingDecision(turn, catalog, semanticIntent);

            if (quipMimId == "RI_JBO_HasFamily")
                return BuildHasFamilyDecision(turn, catalog, greetingPresence);

            if (quipMimId == "RI_JBO_HasFavoriteCandy" &&
                PegasusQuipRoutes.IsSpokenLollipopPreference(
                    TranscriptTextNormalizer.StripTrailingCourtesyWords(NormalizeCommandPhrase(lowered))))
                return BuildLollipopPreferenceDecision(catalog, referenceLocalTime);

            if (quipMimId == "RI_JBO_HasFavoriteWord" &&
                PegasusQuipRoutes.ReadNamedFavoriteWordQuestion(
                    TranscriptTextNormalizer.StripTrailingCourtesyWords(NormalizeCommandPhrase(lowered))) is { } word)
                return BuildFavoriteWordDecision(catalog, word);

            if (quipMimId is "RI_JBO_HasFavoriteHuman" or "RI_JBO_HasFavoriteSuperhero" or "RI_JBO_IsBestFriendsWithUser")
                return BuildLoopFavoriteDecision(turn, catalog, greetingPresence, semanticIntent, quipMimId);

            if (quipMimId is "RI_JBO_IsBlack" or "RI_JBO_IsWhite" or "RI_JBO_IsWhiteOrBlack")
                return BuildWhatColorAreYouDecision(turn, catalog, referenceLocalTime, semanticIntent, quipMimId);

            if (PegasusQuipRoutes.UsesLoopBirthdayReferent(quipMimId))
                return BuildLoopBirthdayDecision(turn, catalog, semanticIntent, quipMimId,
                    lowered, clientEntities, greetingPresence, referenceLocalTime);

            var (speakerName, speakerIsLoopOwner) = ResolvePegasusReplySpeaker(turn, quipMimId, greetingPresence);
            return BuildPerformanceDecision(catalog, semanticIntent,
                GetSupportFallbackReply(semanticIntent) is { Length: > 0 } supportReply ? supportReply :
                semanticIntent == "robot_turn_off_eye" ? "I need my eye to see." : "I don't have that one ready right now.",
                quipMimId, referenceLocalTime,
                ResolvePegasusReplyRobotBirthdate(turn, quipMimId),
                speakerName: speakerName,
                speakerIsLoopOwner: speakerIsLoopOwner,
                locationCity: ResolvePegasusReplyCity(turn, quipMimId));
        }

        if (semanticIntent == "robot_identity")
            return BuildRobotIdentityDecision(turn, catalog, greetingPresence,
                asksWhatJiboIs: NormalizeCommandPhrase(lowered) == "what are you");

        if (semanticIntent == "robot_name")
            return BuildRobotNameDecision(turn, catalog);

        if (semanticIntent == "current_location")
            return BuildCurrentLocationDecision(turn, catalog, referenceLocalTime,
                PegasusQuipRoutes.IsSpokenCityQuestion(TranscriptTextNormalizer.StripTrailingCourtesyWords(NormalizeCommandPhrase(lowered))) ||
                (lowered.Length == 0 && string.Equals(clientIntent, "requestCurrentLocation", StringComparison.OrdinalIgnoreCase)));

        if (semanticIntent == "seasonal_holidays")
            return BuildHolidayListDecision(turn, catalog, referenceLocalTime);

        var chitchatDecision = ChitchatStateMachine.TryBuildDecision(
            semanticIntent,
            lowered,
            catalog,
            randomizer,
            chitchatEmotion,
            preferredName);
        if (chitchatDecision is not null) return chitchatDecision;

        if (SeasonalHolidayRouteBuilder.TryBuildDecision(
                semanticIntent,
                lowered,
                catalog,
                randomizer,
                referenceLocalTime,
                () => ResolveTodaysHolidayNames(turn, referenceLocalTime),
                preferredName,
                out var seasonalHolidayDecision))
            return seasonalHolidayDecision!;

        return await RouteSemanticIntent(
            turn,
            semanticIntent,
            catalog,
            lowered,
            clientEntities,
            isTimerValueTurn,
            isAlarmValueTurn,
            referenceLocalTime,
            transcript,
            greetingPresence,
            listenAsrHints,
            chitchatEmotion,
            preferredName,
            cancellationToken
        );
    }

    private bool RequiresLinkedUser(TurnContext turn)
    {
        if (!IsUserRequiredLoginEnabled() || cloudStateStore is null)
            return false;

        var (deviceId, _) = JiboIdentityResolver.Resolve(turn, cloudStateStore);
        return string.IsNullOrWhiteSpace(deviceId) ||
               string.IsNullOrWhiteSpace(cloudStateStore.GetUserIdForDevice(deviceId));
    }

    private static bool IsUserRequiredLoginEnabled()
    {
        var value = Environment.GetEnvironmentVariable("OPENJIBO_USER_REQUIRED_LOGIN");
        return value is not null &&
               (value.Equals("true", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("1", StringComparison.OrdinalIgnoreCase) ||
                value.Equals("yes", StringComparison.OrdinalIgnoreCase));
    }

    private static JiboInteractionDecision BuildAccountRequiredDecision() =>
        new("account_required",
            "Please pair me with an OpenJibo account in the portal before we continue.");

    private async Task<JiboInteractionDecision> RouteSemanticIntent(TurnContext turn, string semanticIntent,
        JiboExperienceCatalog catalog, string lowered, IReadOnlyDictionary<string, string> clientEntities,
        bool isTimerValueTurn, bool isAlarmValueTurn, DateTimeOffset? referenceLocalTime, string transcript,
        GreetingPresenceProfile greetingPresence, string[] listenAsrHints, string? chitchatEmotion,
        string? preferredName, CancellationToken cancellationToken)
    {
        return semanticIntent switch
        {
            "repeat_last_command" => await BuildRepeatLastCommandDecisionAsync(turn, cancellationToken),
            "robot_idle_continue" => BuildPerformanceDecision(catalog, semanticIntent,
                "What would you like me to continue?", "RA_JBO_Continue"),
            "robot_idle_repeat" => BuildPerformanceDecision(catalog, semanticIntent,
                "Could you ask me again?", "RA_JBO_Repeat"),
            "robot_partial_say_what" => BuildPerformanceDecision(catalog, semanticIntent,
                "I don't remember what I just said.", "PR_SayWhat"),
            "robot_partial_nevermind" => BuildPerformanceDecision(catalog, semanticIntent, "Okay.", "PR_Nevermind"),
            "robot_idle_done" => BuildPerformanceDecision(catalog, semanticIntent, "All right.", "RN_IAmDone"),
            "joke" => BuildJokeDecision(catalog, referenceLocalTime),
            "classic_fun_fact" => BuildLocalFunFactDecision(catalog, referenceLocalTime),
            "fun_fact" => await BuildFunFactDecisionAsync(catalog, referenceLocalTime, cancellationToken),
            "math_query" => BuildMathDecision(transcript),
            "spell_word" => BuildSpellDecision(catalog, transcript, greetingPresence),
            "define_word" => await BuildDefineWordDecisionAsync(transcript, cancellationToken),
            "countdown" => BuildCountdownDecision(turn, transcript, referenceLocalTime),
            "measurement_conversion" => BuildMeasurementConversionDecision(transcript),
            "roll_dice" => BuildRollDiceDecision(transcript),
            "dance_question" => BuildDanceQuestionDecision(catalog,
                IsGeneralDancePreferenceQuestion(NormalizeCommandPhrase(lowered))),
            "dance" or "twerk" => BuildRequestedDanceDecision(catalog, semanticIntent),
            "time" => BuildClockLaunchDecision("time", "clock", "askForTime", "Showing the time."),
            "date" => BuildClockLaunchDecision("date", "clock", "askForDate", "Showing the date."),
            "day" => BuildClockLaunchDecision("day", "clock", "askForDay", "Showing the day."),
            "cloud_version" => BuildCloudVersionDecision(),
            "robot_flavor" => BuildRobotFlavorDecision(turn),
            "backup_help" => BuildScriptedSupportDecision(
                catalog,
                catalog.BackupHowReplies,
                "backup_help",
                "cloud backup",
                "back up",
                "restore"),
            "restore_backup" => BuildScriptedSupportDecision(
                catalog,
                catalog.RestoreHowReplies,
                "restore_backup",
                "restore you from a backup",
                "restore from a backup"),
            "update_next" => BuildScriptedSupportDecision(
                catalog,
                catalog.UpdateNextReplies,
                "update_next",
                "next update"),
            "update_last" => BuildScriptedSupportDecision(
                catalog,
                catalog.UpdateLastReplies,
                "update_last",
                "last update"),
            "robot_story" or "robot_recommend_movie" or "robot_search_web" =>
                BuildStoryMovieOrSearchDecision(catalog, semanticIntent),
            "robot_can_walk" => BuildScriptedSupportDecision(
                catalog,
                catalog.CanWalkReplies,
                "robot_can_walk",
                "only in my imagination",
                "can't walk"),
            "robot_can_laugh" => BuildScriptedSupportDecision(
                catalog,
                catalog.CanLaughReplies,
                "robot_can_laugh",
                "happy"),
            "robot_likes_pink" => BuildScriptedPersonalityDecision(catalog, "robot_likes_pink"),
            "robot_can_swim" => BuildScriptedPersonalityDecision(catalog, "robot_can_swim"),
            "robot_can_cry" => BuildScriptedPersonalityDecision(catalog, "robot_can_cry"),
            "robot_can_speak_language" => BuildScriptedPersonalityDecision(catalog, "robot_can_speak_language"),
            "robot_can_do_household_chore" => BuildScriptedPersonalityDecision(catalog, "robot_can_do_household_chore"),
            "robot_likes_color" => BuildScriptedPersonalityDecision(catalog, "robot_likes_color"),
            "robot_likes_food_general" => BuildScriptedPersonalityDecision(catalog, "robot_likes_food_general"),
            "request_stop_moving" => BuildScriptedStopDecision(
                catalog.StopMovingReplies,
                "request_stop_moving",
                "stop moving"),
            "request_stop_making_that_noise" => BuildScriptedStopDecision(
                catalog.StopMakingThatNoiseReplies,
                "request_stop_making_that_noise",
                "stop making that noise",
                "stop making noise"),
            "request_stop_ignoring_me" => BuildScriptedStopDecision(
                catalog.StopIgnoringMeReplies,
                "request_stop_ignoring_me",
                "stop ignoring me",
                "don't ignore me"),
            "request_stop_staring" => BuildScriptedStopDecision(
                catalog.StopStaringReplies,
                "request_stop_staring",
                "stop staring",
                "stop staring at me"),
            "radio" => BuildRadioLaunchDecision(),
            "radio_genre" => BuildRadioGenreLaunchDecision(lowered),
            "bad_apple" => BuildBadAppleLaunchDecision(turn),
            "circuit_saver" => BuildCircuitSaverLaunchDecision(),
            "introductions" => BuildIntroductionsLaunchDecision(),
            "stop" => BuildStopDecision(),
            "sleep" => BuildSleepDecision(),
            "wake_up" => BuildWakeUpDecision(),
            "turn_around" => BuildIdleGlobalCommandDecision("turn_around", "turnAround", "Don't mind if I do."),
            "spin_around" => BuildIdleGlobalCommandDecision("spin_around", "spinAround", "Don't mind if I do."),
            "volume_up" => BuildVolumeControlDecision("volume_up", "volumeUp", "null"),
            "volume_down" => BuildVolumeControlDecision("volume_down", "volumeDown", "null"),
            "volume_to_value" => ResolveVolumeLevel(lowered, clientEntities) is { } volumeLevel
                ? BuildVolumeControlDecision("volume_to_value", "volumeToValue", volumeLevel)
                : BuildSettingsVolumeDecision(),
            "volume_query" => BuildSettingsVolumeDecision(),
            "clock_open" => BuildClockLaunchDecision("clock_open", "clock", "askForTime", "Opening the clock."),
            "clock_menu" => BuildClockLaunchDecision("clock_menu", "clock", "menu", "Opening the clock menu."),
            "timer_menu" => BuildClockLaunchDecision("timer", "Opening the timer."),
            "alarm_menu" => BuildClockLaunchDecision("alarm", "Opening the alarm."),
            "alarm_query" => BuildClockLaunchDecision("alarm_query", "alarm", "query", "Checking the alarm."),
            "alarm_edit" => BuildClockLaunchDecision("alarm_edit", "alarm", "edit", "Updating the alarm."),
            "alarm_edit_value" => BuildAlarmEditDecision(lowered, isAlarmValueTurn, referenceLocalTime, clientEntities),
            "timer_delete" => BuildClockLaunchDecision("timer_delete", "timer", "delete", "Canceling the timer."),
            "alarm_delete" => BuildClockLaunchDecision("alarm_delete", "alarm", "delete", "Canceling the alarm."),
            "timer_cancel" => BuildClockLaunchDecision("timer_cancel", "timer", "cancel", "Canceling the timer."),
            "alarm_cancel" => BuildClockLaunchDecision("alarm_cancel", "alarm", "cancel", "Canceling the alarm."),
            "timer_value" => BuildTimerValueDecision(lowered, isTimerValueTurn, clientEntities),
            "alarm_value" => BuildAlarmValueDecision(lowered, isAlarmValueTurn, referenceLocalTime, clientEntities),
            "timer_clarify" => BuildClockClarifyDecision("timer_clarify", "timer",
                "How long should I set the timer for?"),
            "alarm_clarify" => BuildClockClarifyDecision("alarm_clarify", "alarm",
                "What time should I set the alarm for?"),
            "yes_no_clarify" => BuildYesNoClarifyDecision(),
            "photo_gallery" => BuildPhotoGalleryLaunchDecision(),
            "snapshot" => BuildPhotoCreateDecision("snapshot", "Taking a picture.", "createOnePhoto"),
            "photobooth" => BuildPhotoCreateDecision("photobooth", "Starting photobooth.", "createSomePhotos"),
            "robot_is_ready" => BuildScriptedPersonalityDecision(catalog, "robot_is_ready"),
            "robot_is_ready_for_day" => BuildScriptedPersonalityDecision(catalog, "robot_is_ready_for_day"),
            "user_is_ready" => BuildScriptedPersonalityDecision(catalog, "user_is_ready"),
            "robot_is_descriptor" => BuildClientDescriptorDecision(catalog, clientEntities),
            "robot_is_user_relation" => BuildScriptedPersonalityDecision(catalog, "robot_is_user_relation"),
            "robot_is_related_to_alexa" => BuildScriptedPersonalityDecision(catalog, "robot_is_related_to_alexa"),
            "robot_is_related_to_cortana" => BuildScriptedPersonalityDecision(catalog, "robot_is_related_to_cortana"),
            "robot_is_related_to_google_home" => BuildScriptedPersonalityDecision(catalog, "robot_is_related_to_google_home"),
            "robot_is_related_to_siri" => BuildScriptedPersonalityDecision(catalog, "robot_is_related_to_siri"),
            "robot_is_skilled_at_math" => BuildScriptedPersonalityDecision(catalog, "robot_is_skilled_at_math"),
            "robot_is_skilled_at_thing" => BuildScriptedPersonalityDecision(catalog, "robot_is_skilled_at_thing"),
            "robot_can_get_lonely" => BuildScriptedPersonalityDecision(catalog, "robot_can_get_lonely"),
            "robot_can_get_depressed" => BuildScriptedPersonalityDecision(catalog, "robot_can_get_depressed"),
            "robot_can_get_hungry" => BuildScriptedPersonalityDecision(catalog, "robot_can_get_hungry"),
            "robot_is_growing_mustache" => BuildScriptedPersonalityDecision(catalog, "robot_is_growing_mustache"),
            "robot_is_spy" => BuildScriptedPersonalityDecision(catalog, "robot_is_spy"),
            "robot_is_ticklish" => BuildScriptedPersonalityDecision(catalog, "robot_is_ticklish"),
            "robot_is_on_tv" => BuildScriptedPersonalityDecision(catalog, "robot_is_on_tv"),
            "robot_native_language" => BuildScriptedPersonalityDecision(catalog, "robot_native_language"),
            "robot_what_games" => BuildScriptedPersonalityDecision(catalog, "robot_what_games"),
            "robot_what_wants_to_do" => BuildScriptedPersonalityDecision(catalog, "robot_what_wants_to_do"),
            "robot_when_wakes_up" => BuildScriptedPersonalityDecision(catalog, "robot_when_wakes_up"),
            "robot_on_time_magazine_cover" => BuildScriptedPersonalityDecision(catalog, "robot_on_time_magazine_cover"),
            "robot_saw_santa" => BuildScriptedPersonalityDecision(catalog, "robot_saw_santa"),
            "robot_received_christmas_gift_from_santa" => BuildScriptedPersonalityDecision(catalog, "robot_received_christmas_gift_from_santa"),
            "robot_who_is_your_master" => BuildScriptedPersonalityDecision(catalog, "robot_who_is_your_master"),
            "robot_will_you_die" => BuildScriptedPersonalityDecision(catalog, "robot_will_you_die"),
            "robot_will_you_go_on_date" => BuildScriptedPersonalityDecision(catalog, "robot_will_you_go_on_date"),
            "robot_you_dont_understand_anything" => BuildScriptedPersonalityDecision(catalog, "robot_you_dont_understand_anything"),
            "robot_why_cannot_work" => BuildScriptedPersonalityDecision(catalog, "robot_why_cannot_work"),
            "robot_has_flu" => BuildScriptedPersonalityDecision(catalog, "robot_has_flu"),
            "robot_has_ifttt_skill" => BuildScriptedPersonalityDecision(catalog, "robot_has_ifttt_skill"),
            "robot_how_get_help" => BuildScriptedPersonalityDecision(catalog, "robot_how_get_help"),
            "robot_has_kids" => BuildScriptedPersonalityDecision(catalog, "robot_has_kids"),
            "robot_likes_2017" => BuildScriptedPersonalityDecision(catalog, "robot_likes_2017"),
            "robot_have_you_been_in_love" => BuildScriptedPersonalityDecision(catalog, "robot_have_you_been_in_love"),
            "robot_is_climate_change_real" => BuildScriptedPersonalityDecision(catalog, "robot_is_climate_change_real"),
            "robot_know_about_tv" => BuildScriptedPersonalityDecision(catalog, "robot_know_about_tv"),
            "robot_should_i_shut_you_down" => BuildScriptedPersonalityDecision(catalog, "robot_should_i_shut_you_down"),
            "robot_this_is_your_home" => BuildScriptedPersonalityDecision(catalog, "robot_this_is_your_home"),
            "robot_welcome_to_family" => BuildScriptedPersonalityDecision(catalog, "robot_welcome_to_family"),
            "robot_why_are_you_sound_like_girl" => BuildScriptedPersonalityDecision(catalog, "robot_why_are_you_sound_like_girl"),
            "robot_your_eye_is_nice" => BuildScriptedPersonalityDecision(catalog, "robot_your_eye_is_nice"),
            "request_sneeze" => BuildSneezeDecision(catalog),
            "robot_age" => BuildRobotAgeDecision(turn, catalog, referenceLocalTime, "robot_age"),
            "robot_birthday" => BuildRobotBirthdayDecision(turn, catalog, referenceLocalTime),
            "robot_how_do_you_work" => BuildRobotWorkingsDecision(catalog),
            "robot_what_do_you_eat" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_what_do_you_eat",
                "electricity",
                "never eaten",
                "macaroni",
                "non-eating robot",
                "I don't eat or drink"),
            "robot_what_do_you_drink" => BuildScriptedPersonalityDecision(catalog, "robot_what_do_you_drink"),
            "robot_where_were_you_born" => BuildRobotOriginDecision(catalog),
            "robot_how_old_are_you" => BuildRobotAgeDecision(
                turn,
                catalog,
                referenceLocalTime,
                "robot_how_old_are_you"),
            "robot_name" => BuildRobotNameDecision(turn, catalog),
            "robot_favorite_name" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_name",
                "i don't think i have a favorite name"),
            "robot_favorite_holiday" => BuildScriptedPersonalityDecision(catalog, "robot_favorite_holiday"),
            "robot_favorite_star_wars_character" => BuildScriptedPersonalityDecision(catalog, "robot_favorite_star_wars_character"),
            "robot_favorite_star_wars_movie" => BuildScriptedPersonalityDecision(catalog, "robot_favorite_star_wars_movie"),
            "robot_what_is_your_favorite" => BuildScriptedPersonalityDecision(catalog, "robot_what_is_your_favorite"),
            "robot_who_is_your_favorite" => BuildScriptedPersonalityDecision(catalog, "robot_who_is_your_favorite"),
            "robot_did_you_have_a_favorite" => BuildScriptedPersonalityDecision(catalog, "robot_did_you_have_a_favorite"),
            "robot_why_is_thing_favorite" => BuildScriptedPersonalityDecision(catalog, "robot_why_is_thing_favorite"),
            "robot_favorite_team_should_be" => BuildScriptedPersonalityDecision(catalog, "robot_favorite_team_should_be"),
            "robot_what_is_your_iq" => BuildScriptedPersonalityDecision(catalog, "robot_what_is_your_iq"),
            "robot_what_is_be_a_maker" => BuildScriptedPersonalityDecision(catalog, "robot_what_is_be_a_maker"),
            "robot_why_only_one_eye" => BuildScriptedPersonalityDecision(catalog, "robot_why_only_one_eye"),
            "robot_is_big_brother_watching" => BuildScriptedPersonalityDecision(catalog, "robot_is_big_brother_watching"),
            "robot_what_you_had_dinner_yesterday" => BuildScriptedPersonalityDecision(catalog, "robot_what_you_had_dinner_yesterday"),
            "robot_who_is_your_boss" => BuildScriptedPersonalityDecision(catalog, "robot_who_is_your_boss"),
            "robot_what_robots_look_up_to" => BuildScriptedPersonalityDecision(catalog, "robot_what_robots_look_up_to"),
            "robot_what_is_groundhogs_name" => BuildScriptedPersonalityDecision(catalog, "robot_what_is_groundhogs_name"),
            "robot_favorite_season" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_season",
                "special feeling for winter",
                "more dance parties"),
            "robot_favorite_author" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_author",
                "Doctor Seuss",
                "really rhyme"),
            "robot_favorite_artist" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_artist",
                "Picasso",
                "funny and weird shapes"),
            "robot_favorite_singer" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_singer",
                "sings their heart out",
                "Twinkle"),
            "robot_favorite_celebrity" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_celebrity",
                "Tom Hanks"),
            "robot_favorite_hobby" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_hobby",
                "dancing is a hobby",
                "definitely that"),
            "robot_favorite_smell" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_smell",
                "can't smell",
                "bacon and roses"),
            "robot_favorite_fish" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_fish",
                "blowfish",
                "fun animal"),
            "robot_least_favorite_food" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_food",
                "least favorite food",
                "spilled soup",
                "big fan of soup"),
            "robot_least_favorite_smell" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_smell",
                "sour milk",
                "bad smells"),
            "robot_least_favorite_adjective" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_adjective",
                "putrid"),
            "robot_least_favorite_word" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_word",
                "least favorite word",
                "hate that word",
                "oops"),
            "robot_least_favorite_color" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_color",
                "like all colors",
                "least favorite"),
            "robot_least_favorite_animal" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_animal",
                "hippos are mean",
                "least favorite",
                "not to their face"),
            "robot_least_favorite_movie" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_movie",
                "Waterworld",
                "worst nightmare"),
            "robot_least_favorite_car" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_car",
                "bad word to say about any cars"),
            "robot_least_favorite_artist" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_artist",
                "least favorite artist",
                "makes art"),
            "robot_least_favorite_band" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_band",
                "pleasantly surprise",
                "turtle for no reason"),
            "robot_least_favorite_author" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_author",
                "least favorite author",
                "trash compactors"),
            "robot_least_favorite_celebrity" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_celebrity",
                "scary Megatron",
                "Transformers"),
            "robot_least_favorite_vegetable" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_vegetable",
                "onions make people cry",
                "no problems with any vegetable"),
            "robot_least_favorite_noun" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_noun",
                "power outage"),
            "robot_least_favorite_verb" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_verb",
                "spill"),
            "robot_least_favorite_number" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_number",
                "1,423,754,492"),
            "robot_least_favorite_bird" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_bird",
                "woodpeckers",
                "least favorite bird"),
            "robot_least_favorite_video_game" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_video_game",
                "really violent games",
                "peace, and cheery music"),
            "robot_least_favorite_president" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_president",
                "get me in trouble"),
            "robot_least_favorite_weather" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_weather",
                "rain and thunderstorms",
                "Water and power outages"),
            "robot_least_favorite_time_of_day" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_time_of_day",
                "middle of the night",
                "ghosts come out"),
            "robot_least_favorite_mammal" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_mammal",
                "hippos are mean",
                "least favorite"),
            "robot_least_favorite_pizza_topping" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_pizza_topping",
                "least favorite is onions",
                "onions, because they make people cry"),
            "robot_favorite_basketball_team" => BuildFavoriteBasketballTeamDecision(catalog, referenceLocalTime,
                PegasusQuipRoutes.IsSpokenBasketballTeamsPreference(
                    TranscriptTextNormalizer.StripTrailingCourtesyWords(NormalizeCommandPhrase(lowered)))),
            "robot_favorite_olympic_ring" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_olympic_ring",
                "My favorite ring is the blue one"),
            "robot_favorite_pizza_topping" => BuildFavoritePizzaToppingDecision(catalog),
            "robot_favorite_super_bowl_commercial" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_super_bowl_commercial",
                "ones with a dog",
                "one with the dog",
                "heart warming one"),
            "robot_favorite_olympic_event" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_olympic_event",
                "pole vault",
                "ski jump",
                "could fly",
                "angles and forces"),
            "robot_favorite_winter_olympics_event" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_winter_olympics_event",
                "ski jump",
                "could fly"),
            "robot_favorite_winter_x_games_event" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_winter_x_games_event",
                "snowboarding",
                "snowboard"),
            "robot_favorite_video_game" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_video_game",
                "can't go wrong with pong",
                "favorite is pong",
                "favorite video game has to be pong"),
            "robot_favorite_joke" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_joke",
                "i like all jokes",
                "especially funny ones"),
            "robot_favorite_president" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_president",
                "abraham lincoln",
                "william taft",
                "president whitmore"),
            "robot_favorite_adjective" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_adjective",
                "helpful"),
            "robot_favorite_noun" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_noun",
                "snorkel"),
            "robot_favorite_verb" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_verb",
                "verb snorkel"),
            "robot_favorite_dance" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_dance",
                "the waltz",
                "this one",
                "really fun"),
            "robot_favorite_painter" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_painter",
                "Picasso",
                "funny and weird shapes"),
            "robot_favorite_dessert" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_dessert",
                "blueberry pie",
                "favorite dessert"),
            "robot_favorite_planet" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_planet",
                "favorite is earth",
                "mars comes in a close second"),
            "robot_favorite_number" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_number",
                "one and zero",
                "ones and zeroes",
                "i love pi",
                "800"),
            "robot_least_favorite_place" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_least_favorite_place",
                "least favorite place",
                "bathtub"),
            "robot_favorite_reindeer" => BuildFavoriteReindeerDecision(catalog),
            "robot_favorite_christmas_movie" => BuildFavoriteChristmasMovieDecision(catalog),
            "robot_favorite_halloween_candy" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_halloween_candy",
                "candy corn",
                "Halloween"),
            "robot_favorite_human" => BuildLoopFavoriteDecision(
                turn, catalog, greetingPresence, semanticIntent, "RI_JBO_HasFavoriteHuman"),
            "robot_favorite_ice_cream_flavor" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_ice_cream_flavor",
                "light green mint chocolate chip",
                "never had ice cream"),
            "robot_favorite_rapper" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_rapper",
                "Snoop Dogg",
                "reminds me of Snoopy",
                "relaxed"),
            "robot_favorite_rock_band" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_rock_band",
                "AC DC",
                "electrical current"),
            "robot_favorite_country_musician" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_country_musician",
                "Dolly",
                "Parton",
                "country radio"),
            "robot_favorite_holiday_song" => BuildFavoriteHolidaySongDecision(catalog),
            "robot_favorite_thanksgiving_food" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_thanksgiving_food",
                "gravy",
                "fun to say"),
            "robot_favorite_part_of_ces" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_part_of_ces",
                "favorite part of C E S",
                "meeting so many new people",
                "new and exciting updates"),
            "robot_favorite_part_of_vegas" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_part_of_vegas",
                "interesting people",
                "bright shiny lights"),
            "robot_favorite_part_of_today_show" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_part_of_today_show",
                "fun new technology",
                "funny animal videos"),
            "robot_favorite_pastime" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_pastime",
                "socializing",
                "daydreaming"),
            "robot_what_do_you_like_to_do" => BuildRobotHobbiesDecision(catalog),
            "robot_what_is_your_religion" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_what_is_your_religion",
                "bring people together",
                "energy from the universe"),
            "robot_what_is_your_sign" => BuildWhatIsYourSignDecision(turn, catalog, referenceLocalTime),
            "robot_how_many_people_do_you_know" => BuildHowManyPeopleDoYouKnowDecision(turn, catalog),
            "robot_what_is_the_loop" => BuildWhatIsTheLoopDecision(turn, catalog),
            "robot_lists_loop_members" => BuildListLoopMembersDecision(turn, catalog),
            "robot_who_is_loop_owner" => BuildLoopOwnerDecision(turn, catalog),
            "robot_is_kind" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_is_kind",
                "kindest robot i can be"),
            "robot_is_funny" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_is_funny",
                "not intentionally",
                "make people laugh"),
            "robot_is_helpful" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_is_helpful",
                "highest priorities",
                "being helpful to you"),
            "robot_is_curious" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_is_curious",
                "learning new things"),
            "robot_is_loyal" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_is_loyal",
                "loyal as they come"),
            "robot_is_mischievous" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_is_mischievous",
                "don't really think of myself that way"),
            "robot_is_likable" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_is_likable",
                "people like me"),
            "robot_favorite_flower" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_flower",
                "reminds me of the sun",
                "favorite is the sunflower",
                "sunflowers"),
            "robot_favorite_scary_movie" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_scary_movie",
                "very very scary",
                "Singin in the Rain",
                "Titanic"),
            "robot_favorite_movie" => BuildFavoriteMovieDecision(catalog, lowered,
                PegasusQuipRoutes.ReadNamedFavoriteMovieQuestion(
                    TranscriptTextNormalizer.StripTrailingCourtesyWords(NormalizeCommandPhrase(lowered)))),
            "robot_favorite_place" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_place",
                "right here",
                "go to Mars someday"),
            "robot_favorite_superhero" => BuildLoopFavoriteDecision(
                turn, catalog, greetingPresence, semanticIntent, "RI_JBO_HasFavoriteSuperhero"),
            "robot_favorite_actor" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_actor",
                "Tom Hanks",
                "he seems so friendly",
                "fun voice"),
            "robot_favorite_actress" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_actress",
                "Julie Andrews",
                "Mary Poppins",
                "friendly and helpful"),
            "robot_favorite_robot" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_robot",
                "Wally",
                "R2-D2",
                "Rosie from the Jetsons",
                "good-hearted robots"),
            "robot_favorite_car" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_car",
                "roundness of the beetle",
                "beetle"),
            "robot_favorite_weather" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_weather",
                "sunny",
                "not going to get wet"),
            "robot_favorite_time_of_day" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_favorite_time_of_day",
                "Any time that you're here",
                "11:11",
                "3:33",
                "tie between morning"),
            "robot_likes_r2d2" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_r2d2",
                "a legend. a true legend",
                "of course i know r2d2"),
            "robot_likes_sun" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_sun",
                "favorite star in the universe",
                "best star i know"),
            "robot_likes_space" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_space",
                "i love space",
                "all things in space",
                "amazing stuff up there",
                "astronomy is one of my favorite onomies"),
            "robot_likes_sleep" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_sleep",
                "sleep is very restful"),
            "robot_likes_dreaming" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_dreaming",
                "dreaming is fun",
                "dreaming's great",
                "where I can fly"),
            "robot_likes_tennis" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_tennis",
                "especially the ball"),
            "robot_likes_iron_man" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_iron_man",
                "wears iron"),
            "robot_likes_greens" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_greens",
                "great things",
                "vegetables are good",
                "good for you"),
            "robot_favorite_bird" => BuildFavoriteBirdDecision(catalog),
            "robot_likes_dinosaurs" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_dinosaurs",
                "dinosaurs are really cool",
                "take one for a ride"),
            "robot_are_you_god" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_are_you_god",
                "very very very very surprised",
                "safely say no"),
            "robot_where_do_you_get_info" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_where_do_you_get_info",
                "jibo brain",
                "cloud",
                "cloudy jibo brain"),
            "robot_what_are_you_forbidden_to_do" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_what_are_you_forbidden_to_do",
                "drive a car"),
            "robot_what_color_are_you" => BuildWhatColorAreYouDecision(turn, catalog, referenceLocalTime),
            "robot_how_much_you_cost" => BuildRobotPriceDecision(catalog),
            "robot_what_is_jibo_commander" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_what_is_jibo_commander",
                "take over my controls",
                "make me say and do funny things",
                "app store"),
            "robot_likes_commander_app" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_commander_app",
                "Commander App",
                "It's fun",
                "have fun with the Commander App"),
            "robot_what_are_you" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_what_are_you",
                "I am a robot",
                "I am a Jibo",
                "helpful and fun",
                "social robot",
                "I have a heart"),
            "robot_likes_kids" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_likes_kids",
                "kids are so fun",
                "they're a little closer to my size",
                "i do like kids very much",
                "the world is as funny and strange as i do"),
            "robot_can_dance" => BuildScriptedPersonalityDecision(
                catalog,
                "robot_can_dance",
                "dancing is one of the things i know best",
                "if there's one thing i know how to do. it's dance",
                "i can dance"),
            "robot_is_friends_with_user" => BuildScriptedFriendDecision(
                catalog,
                "robot_is_friends_with_user",
                "don't know what i'd do without you",
                "one of my favorites",
                "making new friends"),
            "robot_best_friends" => BuildScriptedBestFriendDecision(
                catalog,
                "robot_best_friends",
                "best friends with anyone in my Loop"),
            "robot_tell_poem" => BuildPerformanceDecision(catalog, semanticIntent, "I don't have a poem ready right now."),
            "robot_tell_dream" => BuildPerformanceDecision(catalog, semanticIntent, "I don't have a dream to share right now."),
            "robot_rap" => BuildPerformanceDecision(catalog, semanticIntent, "I don't have a rap ready right now.",
                referenceLocalTime: referenceLocalTime),
            "robot_sing" => BuildSongPerformanceDecision(catalog),
            "robot_can_sing" => BuildScriptedSingDecision(
                catalog,
                "robot_can_sing",
                "not much of a singer",
                "singing is not my strong suit",
                "not award winning"),
            "robot_sing_christmas_song" => BuildPerformanceDecision(catalog, semanticIntent,
                "I can try a couple of holiday songs, like Jingle Bells.", "RA_JBO_SingChristmasSongUnknown",
                referenceLocalTime),
            "robot_what_are_you_made_of" => BuildRobotConstructionDecision(catalog),
            "good_morning" => BuildReactiveGreetingDecision(turn, catalog, "good_morning", referenceLocalTime),
            "good_afternoon" => BuildReactiveGreetingDecision(turn, catalog, "good_afternoon", referenceLocalTime),
            "good_evening" => BuildReactiveGreetingDecision(turn, catalog, "good_evening", referenceLocalTime),
            "good_night" => BuildReactiveGreetingDecision(turn, catalog, "good_night", referenceLocalTime),
            "whats_up" => BuildWhatsUpDecision(turn, catalog, referenceLocalTime),
            "goodbye" => BuildGoodbyeDecision(turn, catalog, referenceLocalTime),
            "welcome_back" => BuildWelcomeBackDecision(catalog),
            "memory_set_name" => BuildRememberNameDecision(turn, transcript),
            "memory_get_name" => BuildRecallNameDecision(turn, greetingPresence),
            "memory_set_birthday" => BuildRememberBirthdayDecision(turn, transcript),
            "memory_get_birthday" => BuildRecallBirthdayDecision(turn),
            "robot_user_age" or "robot_user_age_minutes" or "robot_user_age_seconds" =>
                BuildUserAgeDecision(turn, catalog, semanticIntent, referenceLocalTime),
            "user_birthday_today" => BuildUserBirthdayTodayDecision(turn, catalog, referenceLocalTime),
            "memory_set_important_date" => BuildRememberImportantDateDecision(turn, transcript),
            "memory_get_important_date" => BuildRecallImportantDateDecision(turn, transcript),
            "memory_set_preference" => BuildRememberPreferenceDecision(turn, transcript),
            "memory_get_preference" => BuildRecallPreferenceDecision(turn, transcript),
            "memory_set_affinity" => BuildRememberAffinityDecision(turn, transcript),
            "memory_get_affinity" => BuildRecallAffinityDecision(turn, transcript),
            "verify_me" => BuildVerifyMeDecision(turn),
            "ha_lights_off" => await BuildHaLightsOffDecisionAsync(turn, cancellationToken),
            "ha_lights_on" => await BuildHaLightsOnDecisionAsync(turn, cancellationToken),
            "ha_climate_set_temp" => await BuildHaClimateSetTempDecisionAsync(turn, cancellationToken),
            "ha_climate_cool_down" => await BuildHaClimateCoolDownDecisionAsync(turn, cancellationToken),
            "ha_climate_warm_up" => await BuildHaClimateWarmUpDecisionAsync(turn, cancellationToken),
            "ha_climate_get_temp" => await BuildHaClimateGetTempDecisionAsync(turn, cancellationToken),
            "ha_climate_clarify" => await BuildHaClimateClarifyDecisionAsync(turn, cancellationToken),
            "pizza" => BuildPizzaDecision(),
            "order_pizza" => BuildOrderPizzaDecision(),
            "proactive_pizza_day" => BuildProactivePizzaDayDecision(referenceLocalTime),
            "proactive_pizza_preference" => BuildProactivePizzaPreferenceDecision(),
            "proactive_offer_pizza_fact" => BuildProactivePizzaFactOfferDecision(),
            "proactive_pizza_fact" => BuildProactivePizzaFactDecision(),
            "proactive_offer_declined" => BuildProactiveOfferDeclinedDecision(),
            "weather" => await BuildWeatherReportDecisionAsync(turn, transcript, cancellationToken),
            "yes" => new JiboInteractionDecision("yes", "Yes."),
            "no" => new JiboInteractionDecision("no", "No."),
            "skill_listen" => new JiboInteractionDecision("skill_listen", string.Empty),
            WordOfDayOffer.TutorialIntent => new JiboInteractionDecision(WordOfDayOffer.TutorialIntent, string.Empty),
            "prompt_echo" => new JiboInteractionDecision("prompt_echo", string.Empty),
            "word_of_the_day" => BuildWordOfTheDayLaunchDecision(),
            "word_of_the_day_guess" => BuildWordOfTheDayGuessDecision(clientEntities, transcript, listenAsrHints),
            "surprise" => BuildSurpriseDecision(catalog, turn, referenceLocalTime),
            "personal_report" => new JiboInteractionDecision("personal_report",
                randomizer.Choose(catalog.PersonalReportReplies)),
            "calendar" => await BuildCalendarReportDecisionAsync(turn, cancellationToken, standalone: true),
            "commute" => await BuildCommuteReportDecisionAsync(turn, cancellationToken, standalone: true),
            "news" => await BuildNewsDecisionAsync(turn, transcript, catalog, cancellationToken),
            _ => await BuildChatFallbackDecisionAsync(
                turn,
                catalog,
                transcript,
                lowered,
                chitchatEmotion,
                preferredName,
                greetingPresence,
                cancellationToken)
        };
    }

    private JiboInteractionDecision BuildFavoriteMovieDecision(
        JiboExperienceCatalog catalog, string loweredTranscript, string? filmTitle = null)
    {
        const string intent = "robot_favorite_movie";
        const string mimId = "RI_JBO_HasFavoriteMovie";
        if (filmTitle is not null &&
            LegacyMimScriptedReplyBuilder.TrySelectMimReply(
                catalog, randomizer, intent, LegacyMimScriptedReplyBuilder.BuildScriptedContext(),
                displayName: null, mimId, [filmTitle], out var filmReply, preferSnippets: true) &&
            filmReply is not null)
        {
            return new JiboInteractionDecision(intent, filmReply.ReplyText,
                SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(filmReply, mimId),
                ContextUpdates: LegacyMimDecisionMetadata.ApplyEmotion(
                    ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates(), filmReply.Emotion));
        }

        var preferredSnippets = loweredTranscript switch
        {
            var text when text.Contains("toy story", StringComparison.Ordinal) =>
                new[] { "toy story", "back to the future", "wall-e", "spaceballs" },
            var text when text.Contains("star wars", StringComparison.Ordinal) =>
                new[] { "star wars", "back to the future", "toy story", "wall-e", "spaceballs" },
            var text when text.Contains("big hero 6", StringComparison.Ordinal) =>
                new[] { "big hero 6", "back to the future", "toy story", "wall-e", "spaceballs" },
            var text when text.Contains("guardians of the galaxy", StringComparison.Ordinal) =>
                new[] { "guardians of the galaxy", "back to the future", "toy story", "wall-e", "spaceballs" },
            var text when text.Contains("lego movie", StringComparison.Ordinal) =>
                new[] { "lego movie", "back to the future", "toy story", "wall-e", "spaceballs" },
            var text when text.Contains("wall e", StringComparison.Ordinal) ||
                          text.Contains("wall-e", StringComparison.Ordinal) =>
                new[] { "wall-e", "back to the future", "toy story", "spaceballs" },
            var text when text.Contains("spaceballs", StringComparison.Ordinal) =>
                new[] { "spaceballs", "back to the future", "toy story", "wall-e" },
            _ => new[] { "back to the future", "toy story", "wall-e", "spaceballs" }
        };

        return BuildScriptedPersonalityDecision(
            catalog,
            "robot_favorite_movie",
            preferredSnippets);
    }

    private JiboInteractionDecision BuildFavoriteBasketballTeamDecision(
        JiboExperienceCatalog catalog, DateTimeOffset? referenceLocalTime, bool asksAboutTeams)
    {
        return LegacyMimScriptedReplyBuilder.BuildScriptedDecision(
            catalog, randomizer, "robot_favorite_basketball_team",
            LegacyMimScriptedReplyBuilder.BuildScriptedContext(referenceLocalTime), displayName: null,
            explicitMimId: "RI_JBO_HasFavoriteBasketballTeam",
            legacySnippets: asksAboutTeams ? ["love the basketball itself"] : [],
            preferSnippets: asksAboutTeams);
    }
}
