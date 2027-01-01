using System.Text.RegularExpressions;

namespace Jibo.Cloud.Application.Services;

public sealed partial class JiboInteractionService
{
    private static string ResolveSemanticIntentCore(
        string loweredTranscript,
        string sourceTranscript,
        DateTimeOffset? referenceLocalTime,
        string? clientIntent,
        IReadOnlyList<string> clientRules,
        IReadOnlyList<string> listenRules,
        IReadOnlyDictionary<string, string> clientEntities,
        string? lastClockDomain,
        string? pendingProactivityOffer,
        bool isYesNoTurn,
        bool isTimerValueTurn,
        bool isAlarmValueTurn,
        bool isSkillOwnedListen)
    {
        var wordOfDayPuzzleTurn = clientRules.Concat(listenRules)
            .Any(rule => string.Equals(rule, "word-of-the-day/puzzle", StringComparison.OrdinalIgnoreCase));

        if (string.Equals(clientIntent, "guess", StringComparison.OrdinalIgnoreCase) &&
            wordOfDayPuzzleTurn)
            return "word_of_the_day_guess";

        if (string.Equals(clientIntent, "loadMenu", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("destination", out var destination) &&
            string.Equals(destination, "word-of-the-day", StringComparison.OrdinalIgnoreCase))
            return "word_of_the_day";

        if (string.Equals(clientIntent, "loadMenu", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("destination", out var photoDestination))
            return photoDestination.ToLowerInvariant() switch
            {
                "snapshot" => "snapshot",
                "photobooth" => "photobooth",
                "gallery" or "photo-gallery" or "photos" => "photo_gallery",
                "circuit-saver" => "circuit_saver",
                _ => "chat"
            };

        if (string.Equals(clientIntent, "launchGame", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("skill", out var gameSkill) &&
            string.Equals(gameSkill, "@be/circuit-saver", StringComparison.OrdinalIgnoreCase))
            return "circuit_saver";

        var yesNoRule = ReadPrimaryYesNoRule(clientRules, listenRules);
        if (!string.IsNullOrWhiteSpace(pendingProactivityOffer) &&
            string.Equals(pendingProactivityOffer, "pizza_fact", StringComparison.OrdinalIgnoreCase))
        {
            if (IsAffirmativeReply(loweredTranscript) ||
                PegasusQuipRoutes.IsSurpriseSharingFollowUp(
                    TranscriptTextNormalizer.StripTrailingCourtesyWords(NormalizeCommandPhrase(loweredTranscript))))
                return "proactive_pizza_fact";

            if (IsNegativeReply(loweredTranscript)) return "proactive_offer_declined";
        }

        if (TranscriptHeuristics.IsLikelyPromptEchoTranscript(loweredTranscript) &&
            (isYesNoTurn || isSkillOwnedListen))
            return "skill_listen";

        if (TranscriptHeuristics.IsLikelySkillOfferPromptEcho(loweredTranscript))
            return isYesNoTurn || isSkillOwnedListen ? "skill_listen" : "prompt_echo";

        if (WordOfDayOffer.IsYesNoRule(yesNoRule) &&
            WordOfDayOffer.IsCancellation(NormalizeCommandPhrase(loweredTranscript)))
            return "no";

        if (isSkillOwnedListen && WordOfDayOffer.IsSurpriseRule(yesNoRule) &&
            ((loweredTranscript.Length == 0 && string.Equals(clientIntent, "whatsThat", StringComparison.OrdinalIgnoreCase)) ||
             WordOfDayOffer.IsTutorialReply(loweredTranscript)))
            return WordOfDayOffer.TutorialIntent;

        if (isYesNoTurn)
        {
            var yesNoReply = TryClassifyYesNoReply(NormalizeCommandPhrase(loweredTranscript));
            switch (yesNoReply)
            {
                case YesNoReply.Affirmative:
                    return "yes";
                case YesNoReply.Negative:
                    return "no";
                case YesNoReply.Ambiguous:
                    return "yes_no_clarify";
            }
        }

        if (RepeatLastCommandParser.IsRepeatRequest(loweredTranscript)) return "repeat_last_command";

        if (IsPreferenceRecallQuestion(loweredTranscript) || IsPreferenceRecallAttempt(loweredTranscript))
            return "memory_get_preference";

        if (IsNameSetStatement(loweredTranscript)) return "memory_set_name";

        if (IsNameRecallQuestion(loweredTranscript)) return "memory_get_name";

        if (IsVerifyMeRequest(loweredTranscript)) return "verify_me";

        var spokenRequest = NormalizeCommandPhrase(loweredTranscript);
        // A full calculation stays in math even if the legacy parser emits a general math intent.
        if ((string.Equals(clientIntent, "requestDivideByZero", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(clientIntent, "requestDoMath", StringComparison.OrdinalIgnoreCase)) &&
            MathCommandParser.TryParse(loweredTranscript, out _))
            return "math_query";

        var quipPhrase = spokenRequest is "thanks" or "thank you"
            ? spokenRequest
            : TranscriptTextNormalizer.StripTrailingCourtesyWords(spokenRequest);
        if (quipPhrase.Length == 0 && TranscriptTextNormalizer.StripLeadingWakePhrase(loweredTranscript) == "please")
            quipPhrase = "please";
        var quip = PegasusQuipRoutes.Resolve(quipPhrase, clientIntent, clientEntities);
        if (quip is not null && (quip != "robot_user_does_not_know" ||
            !(wordOfDayPuzzleTurn || isSkillOwnedListen || isYesNoTurn || isTimerValueTurn || isAlarmValueTurn)))
        {
            if (quip is not ("robot_user_likes_people_of_nationality" or "robot_user_dislikes_people_of_nationality" or
                "robot_user_likes_a_drug" or "robot_clarifies_mary_jane") &&
                string.Equals(clientIntent, "userLikesThing", StringComparison.OrdinalIgnoreCase) &&
                (IsPreferenceSetStatement(loweredTranscript) || IsPreferenceSetAttempt(loweredTranscript)))
                return "memory_set_preference";
            return quip switch
            {
                "robot_explains_appointment_report" => "calendar",
                "robot_explains_commute_report" => "commute",
                _ => quip
            };
        }

        if (!isSkillOwnedListen && !isYesNoTurn && !isTimerValueTurn && !isAlarmValueTurn &&
            PegasusQuipRoutes.ResolveGuestIntroduction(quipPhrase,
                string.Equals(clientIntent, "enrollment", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(clientEntities.GetValueOrDefault("style"), "RequestToMeet", StringComparison.OrdinalIgnoreCase))
                is { } guestIntroduction)
            return guestIntroduction;

        if (HomeAssistantLightCommandParser.TryParse(loweredTranscript, out var lightCommand))
            return lightCommand.Action == HomeAssistantLightCommandParser.LightAction.On
                ? "ha_lights_on"
                : "ha_lights_off";

        if (HomeAssistantClimateCommandParser.TryParse(loweredTranscript, out var climateCommand))
            return climateCommand.Action switch
            {
                HomeAssistantClimateCommandParser.ClimateAction.SetTemperature => "ha_climate_set_temp",
                HomeAssistantClimateCommandParser.ClimateAction.CoolDown => "ha_climate_cool_down",
                HomeAssistantClimateCommandParser.ClimateAction.WarmUp => "ha_climate_warm_up",
                HomeAssistantClimateCommandParser.ClimateAction.GetTemperature => "ha_climate_get_temp",
                _ => "chat"
            };

        if (MathCommandParser.TryParse(loweredTranscript, out _))
            return "math_query";

        if (SpellCommandParser.TryParse(loweredTranscript, out _))
            return "spell_word";

        if (MatchesAny(
                loweredTranscript,
                "what does jibo mean",
                "what does the name jibo mean",
                "what is the meaning of jibo"))
            return "robot_what_does_jibo_mean";

        if (DefineCommandParser.TryParse(loweredTranscript, out _))
            return "define_word";

        if (HowLongUntilCommandParser.TryParse(loweredTranscript, out _))
            return "countdown";

        if (HowManyUnitsCommandParser.TryParse(loweredTranscript, out _))
            return "measurement_conversion";

        if (RollDiceCommandParser.TryParse(loweredTranscript, out _))
            return "roll_dice";

        if (IsUserBirthdaySetStatement(loweredTranscript) || IsUserBirthdaySetAttempt(loweredTranscript))
            return "memory_set_birthday";

        if (IsUserBirthdayRecallQuestion(loweredTranscript) || IsUserBirthdayRecallAttempt(loweredTranscript))
            return "memory_get_birthday";

        if (PegasusQuipRoutes.ResolveSpokenUserAge(spokenRequest) is { } ageIntent)
            return ageIntent;
        if (string.Equals(clientIntent, "howDescriptorIsPerson", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(clientEntities.GetValueOrDefault("Person"), "User", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(clientEntities.GetValueOrDefault("GeneralDescriptor"), "Old", StringComparison.OrdinalIgnoreCase))
            return clientEntities.GetValueOrDefault("Unit")?.ToLowerInvariant() switch
            {
                "minute" => "robot_user_age_minutes",
                "second" => "robot_user_age_seconds",
                _ => "robot_user_age"
            };

        if (PegasusQuipRoutes.IsSpokenBirthdayAnnouncement(spokenRequest) ||
            (string.Equals(clientIntent, "eventIsAtTime", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(clientEntities.GetValueOrDefault("Event"), "UserBirthday", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(clientEntities.GetValueOrDefault("Timeframe"), "Today", StringComparison.OrdinalIgnoreCase)))
            return "user_birthday_today";

        if (IsRobotBirthdayQuestion(loweredTranscript) ||
            (string.Equals(clientIntent, "whenIsEvent", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(clientEntities.GetValueOrDefault("Holiday"), "JiboBirthday", StringComparison.OrdinalIgnoreCase)))
            return "robot_birthday";

        if (PegasusQuipRoutes.IsWakeUpTimeQuestion(quipPhrase)) return "robot_when_wakes_up";

        if (string.Equals(clientIntent, "askForTime", StringComparison.OrdinalIgnoreCase)) return "time";

        if (string.Equals(clientIntent, "askForDate", StringComparison.OrdinalIgnoreCase)) return "date";

        if (string.Equals(clientIntent, "askForDay", StringComparison.OrdinalIgnoreCase)) return "day";

        if (string.Equals(clientIntent, "timerValue", StringComparison.OrdinalIgnoreCase)) return "timer_value";

        if (string.Equals(clientIntent, "alarmValue", StringComparison.OrdinalIgnoreCase)) return "alarm_value";

        if (string.Equals(clientIntent, "requestMakePizza", StringComparison.OrdinalIgnoreCase)) return "pizza";

        if (string.Equals(clientIntent, "requestOrderPizza", StringComparison.OrdinalIgnoreCase)) return "order_pizza";

        if (string.Equals(clientIntent, "requestSneeze", StringComparison.OrdinalIgnoreCase))
            return "request_sneeze";

        if (string.Equals(clientIntent, "requestWeatherPR", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(clientIntent, "requestWeather", StringComparison.OrdinalIgnoreCase))
        {
            // Stock NLU classifies indoor thermostat reads as weather. Prefer HA climate when
            // the transcript has an indoor cue (e.g. "in here"); bare temp stays weather.
            if (HomeAssistantClimateCommandParser.TryParse(loweredTranscript, out var weatherClimate) &&
                weatherClimate.Action == HomeAssistantClimateCommandParser.ClimateAction.GetTemperature)
                return "ha_climate_get_temp";

            return "weather";
        }

        if (string.Equals(clientIntent, "isJiboDescriptor", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("GeneralDescriptor", out var jiboDescriptor))
            return jiboDescriptor.ToLowerInvariant() switch
            {
                "ready" => "robot_is_ready",
                "readyforday" => "robot_is_ready_for_day",
                "asleep" => "robot_is_asleep",
                "boy" or "girl" => "robot_is_boy_or_girl",
                "funny" => "robot_is_funny",
                "helpful" => "robot_is_helpful",
                "curious" => "robot_is_curious",
                "kind" => "robot_is_kind",
                "loyal" => "robot_is_loyal",
                "mischievous" => "robot_is_mischievous",
                "likable" or "likeable" => "robot_is_likable",
                "awake" => "robot_is_awake",
                "connectedtointernet" => "robot_is_connected_to_internet",
                "personalassistant" => "robot_is_personal_assistant",
                "naughtyornice" => "robot_is_naughty_or_nice",
                "ontv" => "robot_is_on_tv",
                "ticklish" => "robot_is_ticklish",
                _ => "robot_is_descriptor"
            };

        if (string.Equals(clientIntent, "userIsDescriptor", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("GeneralDescriptor", out var userDescriptor) &&
            string.Equals(userDescriptor, "Ready", StringComparison.OrdinalIgnoreCase))
            return "user_is_ready";

        if (string.Equals(clientIntent, "isJiboUserRelation", StringComparison.OrdinalIgnoreCase))
            return "robot_is_user_relation";

        if (string.Equals(clientIntent, "isJiboRelatedToPerson", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("Person", out var relatedPerson))
            return relatedPerson.ToLowerInvariant() switch
            {
                "alexa" => "robot_is_related_to_alexa",
                "cortana" => "robot_is_related_to_cortana",
                "googlehome" => "robot_is_related_to_google_home",
                "siri" => "robot_is_related_to_siri",
                _ => "chat"
            };

        if (string.Equals(clientIntent, "isJiboSkilledAtThing", StringComparison.OrdinalIgnoreCase))
            return clientEntities.TryGetValue("SchoolSubject", out var schoolSubject) &&
                   string.Equals(schoolSubject, "Math", StringComparison.OrdinalIgnoreCase)
                ? "robot_is_skilled_at_math"
                : "robot_is_skilled_at_thing";

        if (string.Equals(clientIntent, "canJiboBeDescriptor", StringComparison.OrdinalIgnoreCase))
        {
            if (clientEntities.TryGetValue("Emotion", out var emotion))
                return emotion.ToLowerInvariant() switch
                {
                    "lonely" => "robot_can_get_lonely",
                    "sad" => "robot_can_get_depressed",
                    _ => "chat"
                };

            if (clientEntities.TryGetValue("GeneralDescriptor", out var descriptor))
                return descriptor.ToLowerInvariant() switch
                {
                    "cold" => "robot_can_get_cold",
                    "hungry" => "robot_can_get_hungry",
                    "tired" => "robot_can_get_tired",
                    "warm" => "robot_can_get_hot",
                    _ => "chat"
                };
        }

        if (string.Equals(clientIntent, "canJiboAction", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("Action", out var instrumentAction) &&
            string.Equals(instrumentAction, "PlayInstrument", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("MusicalInstrument", out var musicalInstrument) &&
            string.Equals(musicalInstrument, "Guitar", StringComparison.OrdinalIgnoreCase))
            return "robot_can_play_guitar";

        if (string.Equals(clientIntent, "canJiboAction", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("Action", out var canAction))
            return canAction.ToLowerInvariant() switch
            {
                "dream" => "robot_can_dream",
                "learn" => "robot_can_learn",
                "laugh" => "robot_can_laugh",
                "read" => "robot_can_read",
                "hear" => "robot_can_hear",
                "talk" => "robot_can_talk",
                "see" => "robot_can_see",
                "work" => "robot_can_work",
                "breathe" => "robot_can_breathe",
                "gettired" => "robot_can_get_tired",
                "haveemotions" => "robot_can_have_emotions",
                "whistle" => "robot_can_whistle",
                "makecoffee" => "robot_can_make_coffee",
                "walk" => "robot_can_walk",
                "walkdog" => "robot_can_walk_dog",
                "watchmovie" => "robot_can_watch_movies",
                "watchtv" => "robot_can_watch_tv",
                "playguitar" => "robot_can_play_guitar",
                "swim" => "robot_can_swim",
                "cry" => "robot_can_cry",
                "speaklanguage" or "speak" => "robot_can_speak_language",
                "tellpeopleapart" => "robot_can_tell_people_apart",
                _ => "chat"
            };

        if (string.Equals(clientIntent, "canJiboAction", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("MusicalInstrument", out var instrument) &&
            string.Equals(instrument, "Guitar", StringComparison.OrdinalIgnoreCase))
            return "robot_can_play_guitar";

        if ((string.Equals(clientIntent, "doesJiboLikeThing", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(clientIntent, "didJiboLikeThing", StringComparison.OrdinalIgnoreCase)) &&
            clientEntities.TryGetValue("Color", out var color))
            return color.ToLowerInvariant() switch
            {
                "blue" => "robot_likes_blue",
                "pink" => "robot_likes_pink",
                _ => "robot_likes_color"
            };

        if ((string.Equals(clientIntent, "doesJiboLikeThing", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(clientIntent, "didJiboLikeThing", StringComparison.OrdinalIgnoreCase)) &&
            clientEntities.ContainsKey("FoodGeneral"))
            return "robot_likes_food_general";

        if (IsCancelRequest(clientIntent, loweredTranscript))
        {
            if (isAlarmValueTurn) return "alarm_cancel";

            if (isTimerValueTurn) return "timer_cancel";
        }

        if ((string.Equals(clientIntent, "start", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(clientIntent, "set", StringComparison.OrdinalIgnoreCase)) &&
            clientEntities.TryGetValue("domain", out var startDomain))
            return startDomain.ToLowerInvariant() switch
            {
                "timer" => HasStructuredTimerValue(clientEntities) ||
                           TryParseTimerValue(loweredTranscript, isTimerValueTurn) is not null
                    ? "timer_value"
                    : "timer_clarify",
                "alarm" => HasStructuredAlarmValue(clientEntities) ||
                           TryParseAlarmValue(loweredTranscript, isAlarmValueTurn, referenceLocalTime) is not null
                    ? "alarm_value"
                    : "alarm_clarify",
                _ => "chat"
            };

        if ((string.Equals(clientIntent, "cancel", StringComparison.OrdinalIgnoreCase) ||
             string.Equals(clientIntent, "delete", StringComparison.OrdinalIgnoreCase)) &&
            clientRules.Concat(listenRules).Any(rule =>
                string.Equals(rule, "clock/alarm_timer_query_menu", StringComparison.OrdinalIgnoreCase)))
        {
            var cancelDomain = ResolveClockDomain(clientEntities, clientRules, listenRules, lastClockDomain);
            return string.Equals(cancelDomain, "timer", StringComparison.OrdinalIgnoreCase)
                ? "timer_delete"
                : "alarm_delete";
        }

        if (string.Equals(clientIntent, "menu", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("domain", out var clockDomain))
            return clockDomain.ToLowerInvariant() switch
            {
                "clock" => "clock_menu",
                "timer" => "timer_menu",
                "alarm" => "alarm_menu",
                _ => "chat"
            };

        if (MatchesAny(
                loweredTranscript,
                "word of the day",
                "word of a day",
                "start word of the day",
                "start word of a day",
                "play word of the day",
                "play word of a day",
                "do word of the day",
                "do word of a day",
                "open word of the day",
                "open word of a day"))
            return "word_of_the_day";

        if (NormalizeControlRequest(loweredTranscript) is
            "circuit saver" or "circuit saver game" or "circuit saving game" or "circuits saver" or
            "play circuit saver" or "play circuit saver game" or "play the circuit saver game" or
            "play your circuit saver game" or "play the circuit saver" or "play circuit saver with me" or
            "start circuit saver" or "start circuit saver game" or "open circuit saver" or "launch circuit saver" or
            "let's play circuit saver" or "let s play circuit saver" or "can we play circuit saver" or
            "i wanna play circuit saver" or "i want to play circuit saver" or
            "let's play" or "let s play" or "let's play a game" or "let s play a game" or "play a game" or
            "let's play that game with the circuit board" or "let s play that game with the circuit board" or
            "load the game with the electron things" or "open the circuits game" or "wanna play circuit game")
            return "circuit_saver";

        if (wordOfDayPuzzleTurn && !string.IsNullOrWhiteSpace(loweredTranscript)) return "word_of_the_day_guess";

        if (MatchesAny(
                loweredTranscript,
                "are you funny",
                "do you think you are funny",
                "are you a funny robot"))
            return "robot_is_funny";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite joke",
                "what's your favorite joke",
                "what s your favorite joke",
                "what is your favourite joke",
                "what's your favourite joke",
                "what s your favourite joke",
                "do you have a favorite joke",
                "do you have a favourite joke",
                "what joke do you like best"))
            return "robot_favorite_joke";

        if (PegasusQuipRoutes.IsClassicFunFactRequest(quipPhrase))
            return "classic_fun_fact";

        if (spokenRequest == "tell me a fact" ||
            (string.Equals(clientIntent, "requestTellJiboContent", StringComparison.OrdinalIgnoreCase) &&
             clientEntities.TryGetValue("JiboContent", out var factContent) &&
             string.Equals(factContent, "FunFact", StringComparison.OrdinalIgnoreCase)) ||
            MatchesAny(
                loweredTranscript,
                "fun fact",
                "tell me a fun fact",
                "give me a fun fact",
                "share a fun fact",
                "random fact",
                "useless fact"))
            return "fun_fact";

        if (PegasusQuipRoutes.IsSpokenJokeRequest(spokenRequest) || spokenRequest == "funny" ||
            (string.Equals(clientIntent, "requestTellJiboContent", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(clientEntities.GetValueOrDefault("JiboContent"), "Joke", StringComparison.OrdinalIgnoreCase)))
            return "joke";

        if (MatchesAny(
                loweredTranscript,
                "do you like dinosaurs",
                "do you like dinosaur",
                "do you enjoy dinosaurs",
                "what do you think about dinosaurs"))
            return "robot_likes_dinosaurs";

        if (MatchesAny(
                loweredTranscript,
                "do you like animals",
                "do you enjoy animals",
                "are you into animals",
                "do animals make you happy"))
            return "robot_likes_animals";

        if (MatchesAny(
                loweredTranscript,
                "cloud version",
                "open jibo cloud version",
                "openjibo cloud version",
                "what s your closet",
                "what's your closet",
                "what version is the cloud",
                "what s your cloud version",
                "what's your cloud version",
                "what s the cloud version",
                "what's the cloud version"))
            return "cloud_version";

        if (PegasusQuipRoutes.ResolveSpokenFavoriteTeamQuestion(quipPhrase) is { } favoriteTeam)
            return favoriteTeam;

        if (IsPreferenceSetStatement(loweredTranscript) || IsPreferenceSetAttempt(loweredTranscript))
            return "memory_set_preference";

        if (IsImportantDateSetStatement(loweredTranscript)) return "memory_set_important_date";

        if (IsImportantDateRecallQuestion(loweredTranscript)) return "memory_get_important_date";

        if (IsAffinitySetStatement(loweredTranscript) || IsAffinitySetAttempt(loweredTranscript))
            return "memory_set_affinity";

        if (IsAffinityRecallQuestion(loweredTranscript) || IsAffinityRecallAttempt(loweredTranscript))
            return "memory_get_affinity";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite country musician",
                "what's your favorite country musician",
                "what s your favorite country musician",
                "what is your favourite country musician",
                "what's your favourite country musician",
                "who is your favorite country musician",
                "who is your favourite country musician",
                "what country musician do you like",
                "what country singer do you like"))
            return "robot_favorite_country_musician";

        if (TryResolveRadioGenre(loweredTranscript) is not null) return "radio_genre";

        if (TryResolveVolumeLevel(loweredTranscript) is not null ||
            (string.Equals(clientIntent, "volumeToValue", StringComparison.OrdinalIgnoreCase) &&
             loweredTranscript is "" or "volumetovalue" &&
             ResolveVolumeLevel(loweredTranscript, clientEntities) is not null))
            return "volume_to_value";

        if (IsVolumeQueryRequest(loweredTranscript)) return "volume_query";

        if (IsVolumeUpRequest(loweredTranscript)) return "volume_up";

        if (IsVolumeDownRequest(loweredTranscript)) return "volume_down";

        if (MatchesAny(loweredTranscript, "open the clock", "open clock", "show the clock", "show clock"))
            return "clock_open";

        if (MatchesAny(loweredTranscript, "open the timer", "open timer", "show the timer", "show timer"))
            return "timer_menu";

        if (MatchesAny(loweredTranscript, "open the alarm", "open alarm"))
            return "alarm_menu";

        if (IsAlarmDeleteRequest(loweredTranscript)) return "alarm_delete";

        if (IsAlarmEditRequest(loweredTranscript))
            return TryParseAlarmValue(loweredTranscript, isAlarmValueTurn, referenceLocalTime) is not null
                ? "alarm_edit_value"
                : "alarm_edit";

        if (IsAlarmQueryRequest(loweredTranscript)) return "alarm_query";

        if (MatchesAny(loweredTranscript, "show the alarm", "show alarm"))
            return "alarm_menu";

        if (MatchesAny(
                loweredTranscript,
                "cancel timer",
                "delete timer",
                "remove timer",
                "stop timer",
                "turn off timer"))
            return "timer_delete";

        var controlRequest = NormalizeControlRequest(loweredTranscript);
        var parsedStopIntent = controlRequest.Length == 0 ? clientIntent : null;
        if (string.Equals(parsedStopIntent, "requestStopMoving", StringComparison.OrdinalIgnoreCase) ||
            controlRequest is "stop moving" or "stop moving around" or "don't move" or "don t move" or "do not move")
            return "request_stop_moving";

        if (string.Equals(parsedStopIntent, "requestStopMakingThatNoise", StringComparison.OrdinalIgnoreCase) ||
            controlRequest is "stop making that noise" or "stop making noise" or "stop making those noises" or
                "don't make that noise" or "don t make that noise" or "do not make that noise" or "stop that noise")
            return "request_stop_making_that_noise";

        if (string.Equals(parsedStopIntent, "requestStopIgnoreUser", StringComparison.OrdinalIgnoreCase) ||
            controlRequest is "stop ignoring me" or "don't ignore me" or "don t ignore me" or
                "do not ignore me" or "stop ignoring us" or "don't ignore us" or "don t ignore us")
            return "request_stop_ignoring_me";

        if (string.Equals(parsedStopIntent, "requestStopStaring", StringComparison.OrdinalIgnoreCase) ||
            controlRequest is "stop staring" or "stop staring at me" or "stop staring at us" or
                "stop looking at me" or "stop looking" or "don't stare at me" or "don t stare at me" or "do not stare at me")
            return "request_stop_staring";

        if (IsGlobalStopRequest(controlRequest, parsedStopIntent, clientEntities)) return "stop";

        if (TryParseAlarmValue(loweredTranscript, isAlarmValueTurn, referenceLocalTime) is not null)
            return "alarm_value";

        if (TryParseTimerValue(loweredTranscript, isTimerValueTurn) is not null) return "timer_value";

        if (IsAlarmRequest(loweredTranscript) || isAlarmValueTurn) return "alarm_clarify";

        if (IsTimerRequest(loweredTranscript) || isTimerValueTurn) return "timer_clarify";

        if (MatchesAny(loweredTranscript, "open the radio", "play the radio", "turn on the radio", "radio"))
            return "radio";

        if (MatchesAny(loweredTranscript, "play bad apple", "bad apple"))
            return "bad_apple";

        if (MatchesAny(
                loweredTranscript,
                "do you like sleep",
                "do you like sleeping",
                "do you enjoy sleep",
                "do you love to take naps",
                "do you enjoy being asleep",
                "do you enjoy sleeping"))
            return "robot_likes_sleep";

        if (MatchesAny(
                loweredTranscript,
                "when do you sleep",
                "when do you go to sleep",
                "what time do you sleep",
                "what time do you go to sleep",
                "when is your bedtime"))
            return "robot_when_do_you_sleep";

        if (MatchesAny(
                loweredTranscript,
                "can you go to sleep",
                "can you sleep",
                "do you ever sleep",
                "do you sleep",
                "how can i make you go to sleep",
                "how do i make you go to sleep"))
            return "robot_can_sleep";

        if (IsTurnAroundCommand(loweredTranscript)) return "turn_around";

        if (IsSleepCommand(loweredTranscript)) return "sleep";

        if (IsWakeUpCommand(loweredTranscript) ||
            (spokenRequest.Length == 0 && string.Equals(clientIntent, "requestWakeUp", StringComparison.OrdinalIgnoreCase)))
            return "wake_up";

        if ((isYesNoTurn || isSkillOwnedListen) &&
            !isTimerValueTurn &&
            !isAlarmValueTurn &&
            !wordOfDayPuzzleTurn)
            return "skill_listen";

        if (!isSkillOwnedListen && !isYesNoTurn && !isTimerValueTurn && !isAlarmValueTurn)
        {
            var followUp = TranscriptTextNormalizer.StripTrailingCourtesyWords(spokenRequest);
            if (followUp is "continue" or "go on" or "keep going" or "carry on" ||
                (followUp.Length == 0 && string.Equals(clientIntent, "requestContinue", StringComparison.OrdinalIgnoreCase)))
                return "robot_idle_continue";
            if (followUp is "repeat" or "what did you just say" or "what did you say" or "come again" or
                "say that again" or "say it again" or "can you say that again" or "could you say that again" or
                "repeat yourself" or "can you repeat yourself" or "could you repeat yourself" ||
                (followUp.Length == 0 && string.Equals(clientIntent, "requestRepeat", StringComparison.OrdinalIgnoreCase)))
                return "robot_idle_repeat";
            if (followUp == "say what" ||
                (followUp.Length == 0 &&
                 string.Equals(clientIntent, "partialRecognition", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(clientEntities.GetValueOrDefault("RecognizedPhrase"), "SayWhat", StringComparison.OrdinalIgnoreCase)))
                return "robot_partial_say_what";
            if (followUp is "nothing" or "nvm" or "n v m" ||
                (followUp.Length == 0 &&
                 string.Equals(clientIntent, "partialRecognition", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(clientEntities.GetValueOrDefault("RecognizedPhrase"), "Nevermind", StringComparison.OrdinalIgnoreCase)))
                return "robot_partial_nevermind";
            if (IsIdleDoneReply(followUp) ||
                (string.Equals(clientIntent, "userIsInState", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(clientEntities.GetValueOrDefault("State"), "Done", StringComparison.OrdinalIgnoreCase)))
                return "robot_idle_done";
        }

        if (MatchesAny(
                loweredTranscript,
                "snap a picture",
                "take a picture",
                "take a photo",
                "snap a photo"))
            return "snapshot";

        if (MatchesAny(
                loweredTranscript,
                "photo booth",
                "photobooth",
                "open photobooth",
                "start photobooth"))
            return "photobooth";

        if (MatchesAny(
                loweredTranscript,
                "photo gallery",
                "photogal",
                "photo gal",
                "open the gallery",
                "open photo gallery",
                "show my photos",
                "open my photos",
                "gallery"))
            return "photo_gallery";

        if (IsDanceQuestion(loweredTranscript)) return "dance_question";

        if (IsDanceCommand(loweredTranscript) ||
            (spokenRequest.Length == 0 && string.Equals(clientIntent, "requestDance", StringComparison.OrdinalIgnoreCase)))
            return "dance";

        if (IsDanceAbilityQuestion(loweredTranscript)) return "robot_can_dance";

        var spokenPerformance = PegasusQuipRoutes.ResolveSpokenPerformance(quipPhrase);
        if (spokenPerformance == "robot_sing_christmas_song") return spokenPerformance;

        if (string.Equals(clientIntent, "requestTellJiboContent", StringComparison.OrdinalIgnoreCase) &&
            clientEntities.TryGetValue("JiboContent", out var jiboContent))
        {
            if (string.Equals(jiboContent, "Poem", StringComparison.OrdinalIgnoreCase)) return "robot_tell_poem";
            if (string.Equals(jiboContent, "Dream", StringComparison.OrdinalIgnoreCase)) return "robot_tell_dream";
        }

        if (spokenPerformance is not null)
            return spokenPerformance;

        if (string.Equals(clientIntent, "requestRap", StringComparison.OrdinalIgnoreCase))
            return "robot_rap";

        if (string.Equals(clientIntent, "requestSingSong", StringComparison.OrdinalIgnoreCase))
            return string.Equals(clientEntities.GetValueOrDefault("Song"), "SomeChristmasSong",
                StringComparison.OrdinalIgnoreCase) ? "robot_sing_christmas_song" : "robot_sing";

        if (MatchesAny(
                loweredTranscript,
                "can you sing",
                "will you sing",
                "would you sing"))
            return "robot_can_sing";

        if (MatchesAny(
                loweredTranscript,
                "can you walk the dog"))
            return "robot_can_walk_dog";

        if (MatchesAny(
                loweredTranscript,
                "can you walk",
                "are you able to walk",
                "can you learn to walk"))
            return "robot_can_walk";

        if (MatchesAny(
                loweredTranscript,
                "do you really watch movies",
                "can you watch movies"))
            return "robot_can_watch_movies";

        if (MatchesAny(
                loweredTranscript,
                "do you really watch tv",
                "can you watch tv",
                "can you watch television"))
            return "robot_can_watch_tv";

        if (spokenRequest is "can you dream" or "do you dream")
            return "robot_can_dream";

        if (MatchesAny(
                loweredTranscript,
                "do you like dreaming",
                "do you like dreams",
                "do you enjoy dreaming",
                "do you enjoy dreams"))
            return "robot_likes_dreaming";

        if (MatchesAny(
                loweredTranscript,
                "can you learn",
                "are you able to learn"))
            return "robot_can_learn";

        if (MatchesAny(
                loweredTranscript,
                "can you laugh",
                "do you laugh"))
            return "robot_can_laugh";

        if (MatchesAny(loweredTranscript, "can you read lips", "can you lip read", "do you read lips"))
            return "robot_can_read_lips";

        if (MatchesAny(
                loweredTranscript,
                "can you read",
                "do you read"))
            return "robot_can_read";

        if (MatchesAny(
                loweredTranscript,
                "can you hear",
                "do you hear"))
            return "robot_can_hear";

        if (MatchesAny(
                loweredTranscript,
                "can you talk",
                "do you talk"))
            return "robot_can_talk";

        if (MatchesAny(
                loweredTranscript,
                "what do you see through your telescope",
                "what can you see through your telescope",
                "what do you see with your telescope"))
            return "robot_what_sees_through_telescope";

        if (MatchesAny(
                loweredTranscript,
                "can you see",
                "do you see"))
            return "robot_can_see";

        if (spokenRequest == "do you work" || MatchesAny(
                loweredTranscript,
                "can you work",
                "are you working"))
            return "robot_can_work";

        if (MatchesAny(
                loweredTranscript,
                "can you breathe",
                "do you breathe"))
            return "robot_can_breathe";

        if (MatchesAny(
                loweredTranscript,
                "can you get tired",
                "do you get tired",
                "are you tired"))
            return "robot_can_get_tired";

        if (MatchesAny(
                loweredTranscript,
                "can you have emotions",
                "do you have emotions"))
            return "robot_can_have_emotions";

        if (MatchesAny(
                loweredTranscript,
                "can you whistle",
                "do you whistle"))
            return "robot_can_whistle";

        if (MatchesAny(
                loweredTranscript,
                "can you make coffee",
                "do you make coffee"))
            return "robot_can_make_coffee";

        if (MatchesAny(
                loweredTranscript,
                "do you like coffee",
                "do you enjoy coffee",
                "what do you think about coffee"))
            return "robot_likes_coffee";

        if (IsBestFriendQuestion(loweredTranscript))
            return "robot_best_friends";

        if (IsFriendRelationQuestion(loweredTranscript))
            return "robot_is_friends_with_user";

        if (IsFriendQuestion(loweredTranscript) || HasParsedFriendReferent(clientIntent, clientEntities))
            return "robot_has_friends";

        if (IsTwerkCommand(loweredTranscript) ||
            (spokenRequest.Length == 0 && string.Equals(clientIntent, "requestTwerk", StringComparison.OrdinalIgnoreCase)))
            return "twerk";

        if (string.Equals(clientIntent, "requestShuffle", StringComparison.OrdinalIgnoreCase) ||
            PegasusQuipRoutes.IsSpokenShuffleRequest(spokenRequest) ||
            Regex.IsMatch(spokenRequest, @"\bsurprise\b") ||
            MatchesAny(
                loweredTranscript,
                "entertain me",
                "share something fun",
                "show me something fun",
                "hear something fun",
                "tell me something fun",
                "can i tell you something fun",
                "can i tell you something kind of fun",
                "want to hear something fun"))
            return "surprise";

        if (MatchesAny(
                loweredTranscript,
                "how old are you",
                "how old are ya",
                "how old r you",
                "what is your age",
                "what's your age",
                "what s your age",
                "whats your age"))
            return "robot_how_old_are_you";

        if (MatchesAny(
                loweredTranscript,
                "do you have a personality",
                "what is your personality",
                "what's your personality",
                "what s your personality",
                "describe your personality"))
            return "robot_personality";

        if (MatchesAny(
                loweredTranscript,
                "do you pay taxes",
                "do you pay tax",
                "are you tax exempt"))
            return "robot_taxes";

        if (MatchesAny(
                loweredTranscript,
                "what do you want to talk about",
                "what would you like to talk about",
                "what do you want to chat about"))
            return "robot_want_to_talk_about";

        if (MatchesAny(
                loweredTranscript,
                "what does jibo mean",
                "what does the name jibo mean",
                "what is the meaning of jibo"))
            return "robot_what_does_jibo_mean";

        if (MatchesAny(
                loweredTranscript,
                "where do you get info",
                "where do you get your information",
                "where do you get information"))
            return "robot_where_do_you_get_info";

        if (MatchesAny(
                loweredTranscript,
                "what are you forbidden to do",
                "what are you not allowed to do",
                "what can't you do"))
            return "robot_what_are_you_forbidden_to_do";

        if ((string.Equals(clientIntent, "whatIsJiboDescriptor", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(clientEntities.GetValueOrDefault("DescriptorCategory"), "Color", StringComparison.OrdinalIgnoreCase)) ||
            MatchesAny(
                loweredTranscript,
                "what color are you",
                "what colour are you"))
            return "robot_what_color_are_you";

        if (MatchesAny(
                loweredTranscript,
                "what do you want to do",
                "what would you like to do"))
            return "robot_what_wants_to_do";

        if (MatchesAny(
                loweredTranscript,
                "how much do you weigh",
                "what do you weigh",
                "how heavy are you",
                "what is your weight",
                "what's your weight",
                "what s your weight"))
            return "robot_how_much_do_you_weigh";

        if (MatchesAny(
                loweredTranscript,
                "how tall are you",
                "what is your height",
                "what's your height",
                "what s your height",
                "how high are you"))
            return "robot_how_tall_are_you";

        if (PegasusQuipRoutes.ContainsLegacyPersonalityPhrase("robot_how_much_you_cost", loweredTranscript))
            return "robot_how_much_you_cost";

        if (MatchesAny(
                loweredTranscript,
                "what if i unplug you",
                "what happens if i unplug you",
                "what happens when i unplug you",
                "what happens when you are unplugged",
                "what happens if you are unplugged",
                "if i unplug you"))
            return "robot_what_if_i_unplug_you";

        if (MatchesAny(
                loweredTranscript,
                "what is your purpose",
                "what's your purpose",
                "what s your purpose",
                "what are you here for",
                "why are you here",
                "what is your mission",
                "what's your mission",
                "what s your mission"))
            return "robot_what_is_your_purpose";

        if (MatchesAny(
                loweredTranscript,
                "what is your prime directive",
                "what's your prime directive",
                "what s your prime directive",
                "what is prime directive",
                "what's prime directive",
                "what s prime directive"))
            return "robot_what_is_prime_directive";

        if (MatchesAny(
                loweredTranscript,
                "what is jibo commander",
                "what is the commander app",
                "what is commander app",
                "what's jibo commander",
                "what s jibo commander",
                "what does jibo commander do",
                "what does the commander app do"))
            return "robot_what_is_jibo_commander";

        if (MatchesAny(
                loweredTranscript,
                "do you like commander app",
                "do you like the commander app",
                "do you enjoy commander app",
                "do you enjoy the commander app",
                "are you a fan of commander app"))
            return "robot_likes_commander_app";

        if (MatchesAny(
                loweredTranscript,
                "what is your job",
                "what's your job",
                "what do you do",
                "what is your work",
                "what's your work"))
            return "robot_job";

        if (MatchesAny(
                loweredTranscript,
                "how do you work",
                "how does jibo work",
                "how does jeebo work",
                "what does jibo do",
                "how are you built",
                "how are you put together") ||
            (spokenRequest.Length == 0 &&
             string.Equals(clientIntent, "howDoesThingWork", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(clientEntities.GetValueOrDefault("OtherPerson"), "Jibo", StringComparison.OrdinalIgnoreCase)))
            return "robot_how_do_you_work";

        if (MatchesAny(
                loweredTranscript,
                "what do you eat",
                "do you eat",
                "have you eaten"))
            return "robot_what_do_you_eat";

        if (MatchesAny(
                loweredTranscript,
                "what do you drink",
                "do you drink",
                "what do you like to drink",
                "are you able to drink",
                "have you ever drunk water",
                "what drinks do you like best",
                "have you ever drank",
                "have you ever drunk"))
            return "robot_what_do_you_drink";

        if (MatchesAny(
                loweredTranscript,
                "where were you born",
                "where were you made",
                "where were you put together"))
            return "robot_where_were_you_born";

        if (MatchesAny(
                loweredTranscript,
                "what languages do you speak",
                "what language do you speak",
                "what languages can you speak",
                "what language can you speak"))
            return "robot_what_languages_do_you_speak";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite holiday song",
                "what's your favorite holiday song",
                "what s your favorite holiday song",
                "what is your favourite holiday song",
                "what's your favourite holiday song",
                "what is your favorite christmas song",
                "what's your favorite christmas song",
                "what is your favourite christmas song",
                "what holiday song do you like",
                "what christmas song do you like"))
            return "robot_favorite_holiday_song";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite thanksgiving food",
                "what's your favorite thanksgiving food",
                "what s your favorite thanksgiving food",
                "what is your favourite thanksgiving food",
                "what's your favourite thanksgiving food",
                "what thanksgiving food do you like",
                "what thanksgiving food do you like best",
                "do you have a favorite thanksgiving food",
                "do you have a favourite thanksgiving food"))
            return "robot_favorite_thanksgiving_food";

        if (MatchesAny(
                loweredTranscript,
                "do you like halloween",
                "are you looking forward to halloween",
                "do you like the halloween holiday"))
            return "seasonal_likes_halloween";

        if (SeasonalHolidayRouteBuilder.IsHolidayMusicQuestion(loweredTranscript, allowEmbedded: true))
            return "seasonal_likes_holiday_music";

        if (MatchesAny(
                loweredTranscript,
                "do you like holiday parties",
                "do you like christmas parties",
                "are you going to any holiday parties"))
            return "seasonal_likes_holiday_parties";

        if (MatchesAny(
                loweredTranscript,
                "are you looking forward to christmas",
                "do you look forward to christmas",
                "are you excited for christmas"))
            return "seasonal_looks_forward_to_christmas";

        if (string.Equals(clientIntent, "whatIsJiboThankfulFor", StringComparison.OrdinalIgnoreCase) ||
            MatchesAny(
                loweredTranscript,
                "what are you thankful for",
                "what is jibo thankful for",
                "what are you most thankful for",
                "are you thankful for anything",
                "is there something you're thankful for",
                "is there something you re thankful for",
                "is there something you are thankful for"))
            return "seasonal_thankful_for";

        if (MatchesAny(
                loweredTranscript,
                "what do you like to do",
                "what do you like doing",
                "what is your favorite thing to do",
                "what's your favorite thing to do",
                "what is your favourite thing to do",
                "what's your favourite thing to do"))
            return "robot_what_do_you_like_to_do";

        if (MatchesAny(
                loweredTranscript,
                "what do you dream about",
                "what do you dream of",
                "what's your dream about",
                "what are your dreams about"))
            return "robot_what_do_you_dream_about";

        if (MatchesAny(
                loweredTranscript,
                "what is your best book",
                "what's your best book",
                "what is the best book",
                "what book do you like best"))
            return "robot_what_is_your_best_book";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite president",
                "what's your favorite president",
                "what s your favorite president",
                "what is your favourite president",
                "what's your favourite president",
                "what s your favourite president",
                "who is your favorite president",
                "who's your favorite president",
                "who is your favourite president",
                "do you have a favorite president",
                "do you have a favourite president",
                "do you like abraham lincoln",
                "are you a fan of abraham lincoln"))
            return "robot_favorite_president";

        if (MatchesAny(
                loweredTranscript,
                "who is your hero",
                "who's your hero",
                "who is a hero of yours"))
            return "robot_who_is_your_hero";

        if (MatchesAny(
                loweredTranscript,
                "who do you love",
                "who are the people you love",
                "who do you care about"))
            return "robot_who_do_you_love";

        if (MatchesAny(
                loweredTranscript,
                "what is your religion",
                "what's your religion",
                "what religion are you",
                "do you have a religion"))
            return "robot_what_is_your_religion";

        if ((string.Equals(clientIntent, "whatIsJiboDescriptor", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(clientEntities.GetValueOrDefault("DescriptorCategory"), "ZodiacSign", StringComparison.OrdinalIgnoreCase)) ||
            MatchesAny(
                loweredTranscript,
                "what is your sign",
                "what's your sign",
                "what sign are you",
                "what is your zodiac sign",
                "what's your zodiac sign"))
            return "robot_what_is_your_sign";

        if (string.Equals(clientIntent, "howManyPeopleHasJiboMet", StringComparison.OrdinalIgnoreCase) ||
            MatchesAny(
                loweredTranscript,
                "how many people do you know",
                "how many people are in your loop",
                "how many people are in the loop",
                "how many people do you know in your loop"))
            return "robot_how_many_people_do_you_know";

        if ((string.Equals(clientIntent, "whoIsJiboRelation", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(clientEntities.GetValueOrDefault("Relation"), "Owner", StringComparison.OrdinalIgnoreCase)) ||
            MatchesAny(loweredTranscript, "who is our loop owner", "who is the owner for your loop",
                "who is your owner", "who's your owner", "who owns you"))
            return "robot_who_is_loop_owner";

        if (string.Equals(clientIntent, "requestListRelations", StringComparison.OrdinalIgnoreCase) ||
            PegasusQuipRoutes.IsSpokenLoopRosterRequest(quipPhrase))
            return "robot_lists_loop_members";

        if ((string.Equals(clientIntent, "describeThing", StringComparison.OrdinalIgnoreCase) &&
             clientEntities.TryGetValue("JiboFeature", out var describedFeature) &&
             string.Equals(describedFeature, "Loop", StringComparison.OrdinalIgnoreCase)) ||
            MatchesAny(
                loweredTranscript,
                "what is the loop",
                "what's the loop",
                "tell me about the loop"))
            return "robot_what_is_the_loop";

        if (MatchesAny(
                loweredTranscript,
                "what are you doing for christmas",
                "what are your plans for christmas",
                "what do you plan to do for christmas"))
            return "seasonal_plans_for_christmas";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite thing",
                "what's your favorite thing",
                "what s your favorite thing",
                "what is your favourite thing",
                "what's your favourite thing",
                "what s your favourite thing",
                "do you have a favorite thing",
                "do you have a favourite thing",
                "what thing do you like",
                "what thing do you like best"))
            return "robot_favorite_thing";

        if (PegasusQuipRoutes.ResolveSpokenBookWordOrTelevisionFavorite(quipPhrase) is { } favoriteMedia)
            return favoriteMedia;

        if (PegasusQuipRoutes.ResolveSpokenCandyOrVegetableFavorite(quipPhrase) is { } candyOrVegetable)
            return candyOrVegetable;

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite flower",
                "what's your favorite flower",
                "what s your favorite flower",
                "what is your favourite flower",
                "what's your favourite flower",
                "what s your favourite flower",
                "do you have a favorite flower",
                "do you have a favourite flower",
                "what kind of flower do you like",
                "what flower do you like",
                "do you like sunflowers",
                "do you like sunflower"))
            return "robot_favorite_flower";

        if (spokenRequest.Length == 0 &&
             (string.Equals(clientIntent, "doesJiboHaveFavorite", StringComparison.OrdinalIgnoreCase) ||
              string.Equals(clientIntent, "didJiboHaveFavorite", StringComparison.OrdinalIgnoreCase)) &&
            string.Equals(clientEntities.GetValueOrDefault("FavoriteCategory"), "TVShow", StringComparison.OrdinalIgnoreCase))
            return "robot_favorite_tv_show";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite scary movie",
                "what's your favorite scary movie",
                "what s your favorite scary movie",
                "what is your favourite scary movie",
                "what's your favourite scary movie",
                "what s your favourite scary movie",
                "do you have a favorite scary movie",
                "do you have a favourite scary movie",
                "what scary movie do you like",
                "what scary movie do you like best",
                "do you like scary movies",
                "do you like titanic",
                "do you like singing in the rain"))
            return "robot_favorite_scary_movie";

        if (PegasusQuipRoutes.ReadNamedFavoriteMovieQuestion(quipPhrase) is not null ||
            MatchesAny(
                loweredTranscript,
                "what is your favorite movie",
                "what's your favorite movie",
                "what s your favorite movie",
                "what is your favourite movie",
                "what's your favourite movie",
                "what s your favourite movie",
                "do you have a favorite movie",
                "do you have a favourite movie",
                "what movie do you like",
                "what movie do you like best"))
            return "robot_favorite_movie";

        if (PegasusQuipRoutes.ResolveSpokenColorShapeOrFruitFavorite(quipPhrase) is { } favoriteThing)
            return favoriteThing;

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite adjective",
                "what's your least favorite adjective",
                "what s your least favorite adjective",
                "what is your least favourite adjective",
                "what's your least favourite adjective",
                "what s your least favourite adjective",
                "what adjective do you like least",
                "what adjective do you dislike"))
            return "robot_least_favorite_adjective";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite word",
                "what's your least favorite word",
                "what s your least favorite word",
                "what is your least favourite word",
                "what's your least favourite word",
                "what s your least favourite word",
                "what word do you like least",
                "what word do you dislike"))
            return "robot_least_favorite_word";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite vegetable",
                "what's your least favorite vegetable",
                "what s your least favorite vegetable",
                "what is your least favourite vegetable",
                "what's your least favourite vegetable",
                "what s your least favourite vegetable",
                "what vegetable do you like least",
                "what vegetable do you dislike",
                "do you dislike onions",
                "do you hate onions",
                "do you like onions"))
            return "robot_least_favorite_vegetable";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite place",
                "what's your least favorite place",
                "what s your least favorite place",
                "what is your least favourite place",
                "what's your least favourite place",
                "what s your least favourite place",
                "what place do you like least",
                "where do you like least"))
            return "robot_least_favorite_place";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite animal",
                "what's your least favorite animal",
                "what s your least favorite animal",
                "what is your least favourite animal",
                "what's your least favourite animal",
                "what s your least favourite animal",
                "what animal do you like least",
                "what animal do you dislike",
                "do you dislike hippos",
                "do you hate hippos",
                "do you like hippos"))
            return "robot_least_favorite_animal";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite place",
                "what's your favorite place",
                "what s your favorite place",
                "what is your favourite place",
                "what's your favourite place",
                "what s your favourite place",
                "do you have a favorite place",
                "do you have a favourite place",
                "what place do you like",
                "where is your favorite place",
                "where is your favourite place",
                "are you into being here",
                "are you a fan of being here",
                "do you like right here"))
            return "robot_favorite_place";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite superhero",
                "what's your favorite superhero",
                "what s your favorite superhero",
                "what is your favourite superhero",
                "what's your favourite superhero",
                "what s your favourite superhero",
                "do you have a favorite superhero",
                "do you have a favourite superhero",
                "do you like superheroes",
                "do you enjoy superheroes",
                "are you into superheroes",
                "are you a fan of superheroes",
                "do you like super heroes",
                "who is your favorite superhero",
                "who is your favourite superhero"))
            return "robot_favorite_superhero";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite actor",
                "what's your favorite actor",
                "what s your favorite actor",
                "what is your favourite actor",
                "what's your favourite actor",
                "what actor do you like",
                "do you like tom hanks",
                "do you enjoy tom hanks",
                "are you into tom hanks",
                "are you a fan of tom hanks",
                "do you like hanks",
                "are you a fan of hanks",
                "what do you think about tom hanks",
                "who is your favorite actor",
                "who is your favourite actor",
                "do you have a favorite actor",
                "do you have a favourite actor"))
            return "robot_favorite_actor";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite actress",
                "what's your favorite actress",
                "what s your favorite actress",
                "what is your favourite actress",
                "what's your favourite actress",
                "what actress do you like",
                "do you like julie andrews",
                "do you enjoy julie andrews",
                "are you into julie andrews",
                "are you a fan of julie andrews",
                "do you like mary poppins",
                "do you enjoy mary poppins",
                "are you into mary poppins",
                "are you a fan of mary poppins",
                "what do you think about julie andrews",
                "who is your favorite actress",
                "who is your favourite actress",
                "do you have a favorite actress",
                "do you have a favourite actress"))
            return "robot_favorite_actress";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite robot",
                "what's your favorite robot",
                "what s your favorite robot",
                "what is your favourite robot",
                "what's your favourite robot",
                "what robot do you like",
                "do you like robots",
                "do you enjoy robots",
                "are you into robots",
                "are you a fan of robots",
                "who is your favorite robot",
                "who is your favourite robot",
                "do you have a favorite robot",
                "do you have a favourite robot"))
            return "robot_favorite_robot";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite car",
                "what's your favorite car",
                "what s your favorite car",
                "what is your favourite car",
                "what's your favourite car",
                "what car do you like",
                "what kind of car do you like",
                "do you like cars",
                "do you enjoy cars",
                "are you into cars",
                "are you a fan of cars",
                "do you like beetles",
                "do you like beetle cars",
                "do you have a favorite car",
                "do you have a favourite car"))
            return "robot_favorite_car";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite weather",
                "what's your favorite weather",
                "what s your favorite weather",
                "what is your favourite weather",
                "what's your favourite weather",
                "what weather do you like",
                "what kind of weather do you like",
                "do you have a favorite weather",
                "do you have a favourite weather",
                "do you like sunny weather",
                "do you enjoy sunny weather",
                "are you into sunny weather",
                "are you a fan of sunny weather",
                "do you like sunshine weather"))
            return "robot_favorite_weather";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite weather",
                "what's your least favorite weather",
                "what s your least favorite weather",
                "what is your least favourite weather",
                "what's your least favourite weather",
                "what weather do you like least",
                "what weather do you dislike",
                "what kind of weather do you dislike",
                "do you dislike rain",
                "do you hate rain",
                "do you like rain",
                "do you dislike thunderstorms",
                "do you hate thunderstorms",
                "do you like thunderstorms"))
            return "robot_least_favorite_weather";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite time of day",
                "what's your least favorite time of day",
                "what s your least favorite time of day",
                "what is your least favourite time of day",
                "what's your least favourite time of day",
                "what time of day do you like least",
                "what time of day do you dislike",
                "what time do you like least",
                "do you like midnight",
                "do you like the middle of the night"))
            return "robot_least_favorite_time_of_day";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite time of day",
                "what's your favorite time of day",
                "what s your favorite time of day",
                "what is your favourite time of day",
                "what's your favourite time of day",
                "what time of day do you like",
                "what time do you like best",
                "do you have a favorite time of day",
                "do you have a favourite time of day",
                "do you like daytime",
                "do you enjoy daytime",
                "are you into daytime",
                "are you a fan of daytime",
                "do you like night time",
                "do you like nighttime"))
            return "robot_favorite_time_of_day";

        if (MatchesAny(
                loweredTranscript,
                "do you like r2d2",
                "do you like r 2 d 2",
                "do you like artoo",
                "what do you think about r2d2",
                "are you a fan of r2d2"))
            return "robot_likes_r2d2";

        if (MatchesAny(
                loweredTranscript,
                "do you like the sun",
                "do you like sun",
                "do you like sunshine",
                "do you enjoy sunshine",
                "are you into sunshine",
                "are you a fan of sunshine",
                "what do you think about the sun"))
            return "robot_likes_sun";

        if (MatchesAny(
                loweredTranscript,
                "do you like space",
                "do you love space",
                "do you like astronomy",
                "do you enjoy astronomy",
                "are you into astronomy",
                "are you a fan of astronomy",
                "what do you think about space"))
            return "robot_likes_space";

        if (MatchesAny(
                loweredTranscript,
                "do you like kids",
                "do you like children",
                "do you enjoy children",
                "what do you think about kids"))
            return "robot_likes_kids";

        if (MatchesAny(
                loweredTranscript,
                "do you like tennis",
                "do you enjoy tennis",
                "what do you think about tennis"))
            return "robot_likes_tennis";

        if (MatchesAny(
                loweredTranscript,
                "do you like iron man",
                "do you like ironman",
                "what do you think about iron man",
                "are you a fan of iron man"))
            return "robot_likes_iron_man";

        if (MatchesAny(
                loweredTranscript,
                "can you laugh",
                "do you laugh",
                "are you able to laugh"))
            return "robot_can_laugh";

        if (MatchesAny(
                loweredTranscript,
                "what are you made of",
                "what are you made out of",
                "what are you built from",
                "what are you built out of",
                "what are you constructed from") || quipPhrase == "give me a technical fact about you")
            return "robot_what_are_you_made_of";

        if (MatchesAny(
                loweredTranscript,
                "who made you",
                "who created you",
                "who built you",
                "who developed you"))
            return "robot_origin_created";

        if (PegasusQuipRoutes.ResolveStoryOrMovieRequest(quipPhrase) is { } storyOrMovie)
            return storyOrMovie;

        if (string.Equals(clientIntent, "requestStory", StringComparison.OrdinalIgnoreCase) ||
            MatchesAny(
                loweredTranscript,
                "tell me a story",
                "can you tell me a story",
                "could you tell me a story",
                "can you tell me a bedtime story",
                "could you tell me a bedtime story",
                "read me a story",
                "read a story"))
            return "robot_story";

        if (MatchesAny(
                loweredTranscript,
                "recommend a movie",
                "can you recommend a movie",
                "what movie should i watch",
                "what movie do you recommend",
                "give me a movie recommendation"))
            return "robot_recommend_movie";

        if (MatchesAny(
                loweredTranscript,
                "search the web",
                "can you search the web",
                "could you search the web",
                "look it up on the web",
                "look up on the web"))
            return "robot_search_web";

        if (MatchesAny(
                loweredTranscript,
                "what are you up to",
                "what are you doing",
                "what are you into"))
            return "robot_what_do_you_like_to_do";

        if (MatchesAny(
                loweredTranscript,
                "what are you afraid of",
                "what are you scared of",
                "what are you worried about",
                "what are you frightened of",
                "what're you frightened of",
                "what scares you",
                "what worries you",
                "what is your biggest fear",
                "what's your biggest fear",
                "what is your worst fear",
                "what's your worst fear"))
            return "robot_what_are_you_afraid_of";


        if (MatchesAny(
                loweredTranscript,
                "what are your super powers",
                "what are your superpowers"))
            return "robot_do_you_have_super_powers";

        if (MatchesAny(
                loweredTranscript,
                "what flavor are you",
                "what's your flavor",
                "what s your flavor",
                "what flavour are you",
                "what's your flavour",
                "what s your flavour",
                "what kind of flavor are you",
                "what kind of flavour are you"))
            return "robot_flavor";

        if (Regex.IsMatch(spokenRequest, @"\b(?:what are you|what is jibo|who are you)\b") &&
            PegasusEmotionReplies.ResolvePhrase(spokenRequest) != PegasusEmotionReplies.HowJiboFeelsMim)
            return "robot_identity";

        if (MatchesAny(
                loweredTranscript,
                "what kind of robot are you",
                "what type of robot are you"))
            return "robot_what_kind_of_robot";

        if (MatchesAny(
                loweredTranscript,
                "where are you from",
                "where did you come from",
                "where were you made"))
            return "robot_origin_from";

        if (string.Equals(clientIntent, "requestCurrentLocation", StringComparison.OrdinalIgnoreCase) ||
            (loweredTranscript.Length == 0 &&
             string.Equals(clientIntent, "whereIsThing", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(clientEntities.GetValueOrDefault("Person"), "User", StringComparison.OrdinalIgnoreCase)) ||
            PegasusQuipRoutes.IsSpokenCityQuestion(quipPhrase) ||
            MatchesAny(
                loweredTranscript,
                "where am i",
                "where are we",
                "where are you",
                "what city are we in",
                "what town are we in",
                "what is our current location",
                "what is the current location",
                "what's the current location",
                "what is current location",
                "current location"))
            return "current_location";

        if ((loweredTranscript.Length == 0 &&
             string.Equals(clientIntent, "whatIsJiboDescriptor", StringComparison.OrdinalIgnoreCase) &&
             string.Equals(clientEntities.GetValueOrDefault("DescriptorCategory"), "Name", StringComparison.OrdinalIgnoreCase)) ||
            MatchesAny(loweredTranscript, "what's your name", "what is your name", "what are you called"))
            return "robot_name";

        if (MatchesAny(
                loweredTranscript,
                "meet someone new",
                "meet someone",
                "meet some",
                "meet",
                "introductions",
                "introduce me"))
            return "introductions";

        if (MatchesAny(
                loweredTranscript,
                "what's your favorite name",
                "what is your favorite name",
                "do you have a favorite name",
                "do you like your name",
                "do you like the name jibo"))
            return "robot_favorite_name";

        if (MatchesAny(
                loweredTranscript,
                "do you have a nickname",
                "what is your nickname",
                "what's your nickname",
                "do you like nicknames",
                "do you want a nickname"))
            return "robot_nickname";

        if (MatchesAny(
                loweredTranscript,
                "do you like being jibo",
                "do you like being yourself",
                "are you happy being jibo"))
            return "robot_likes_being_jibo";

        if (MatchesAny(
                loweredTranscript,
                "what is it like being a robot",
                "what's it like being a robot",
                "what s it like being a robot",
                "what is it like to be a robot",
                "what's it like to be a robot",
                "what is it like being robot",
                "what is being a robot like"))
            return "robot_what_it_is_like_being_a_robot";

        if (MatchesAny(
                loweredTranscript,
                "what is it like having no legs",
                "what's it like having no legs",
                "what s it like having no legs",
                "what is it like to have no legs",
                "what's it like to have no legs",
                "what is having no legs like"))
            return "robot_what_it_is_like_having_no_legs";

        if (SeasonalHolidayRouteBuilder.TryResolveSemanticIntent(
                loweredTranscript, clientIntent, clientEntities, out var seasonalHolidayIntent))
            return seasonalHolidayIntent!;

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite color",
                "what's your least favorite color",
                "what s your least favorite color",
                "what is your least favourite color",
                "what's your least favourite color",
                "what s your least favourite color",
                "what is your least favorite colour",
                "what's your least favorite colour",
                "what is your least favourite colour",
                "what color do you like least",
                "what colour do you like least",
                "what color do you dislike",
                "what colour do you dislike",
                "do you dislike colors",
                "do you dislike colours",
                "do you like all colors",
                "do you like all colours") ||
            NormalizeCommandPhrase(loweredTranscript) is
                "do you have a least favorite color" or
                "do you have a least favourite color" or
                "do you have a least favorite colour" or
                "do you have a least favourite colour")
            return "robot_least_favorite_color";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite season",
                "what's your favorite season",
                "what s your favorite season",
                "what is your favourite season",
                "what's your favourite season",
                "what s your favourite season",
                "what season do you like best",
                "do you have a favorite season",
                "do you have a favourite season",
                "do you like winter",
                "do you like summer",
                "do you like spring",
                "do you like fall",
                "do you like autumn"))
            return "robot_favorite_season";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite author",
                "what's your favorite author",
                "what s your favorite author",
                "what is your favourite author",
                "what's your favourite author",
                "who is your favorite author",
                "who is your favourite author",
                "what author do you like best",
                "do you like doctor seuss",
                "do you like dr seuss"))
            return "robot_favorite_author";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite artist",
                "what's your favorite artist",
                "what s your favorite artist",
                "what is your favourite artist",
                "what's your favourite artist",
                "who is your favorite artist",
                "who is your favourite artist",
                "what artist do you like",
                "do you like art",
                "do you enjoy art",
                "do you like painting",
                "do you like paintings"))
            return "robot_favorite_artist";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite singer",
                "what's your favorite singer",
                "what s your favorite singer",
                "what is your favourite singer",
                "what's your favourite singer",
                "who is your favorite singer",
                "who is your favourite singer",
                "what singer do you like"))
            return "robot_favorite_singer";

        if (MatchesAny(
                loweredTranscript,
                "who is your favorite celebrity",
                "who is your favourite celebrity",
                "what is your favorite celebrity",
                "what's your favorite celebrity",
                "what is your favourite celebrity",
                "what celebrity do you like"))
            return "robot_favorite_celebrity";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite hobby",
                "what's your favorite hobby",
                "what s your favorite hobby",
                "what is your favourite hobby",
                "what's your favourite hobby",
                "what hobby do you like",
                "what do you do for a hobby"))
            return "robot_favorite_hobby";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite smell",
                "what's your favorite smell",
                "what s your favorite smell",
                "what is your favourite smell",
                "what's your favourite smell",
                "what smell do you like",
                "do you like bacon",
                "do you like roses",
                "do you like bacon and roses"))
            return "robot_favorite_smell";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite smell",
                "what's your least favorite smell",
                "what s your least favorite smell",
                "what is your least favourite smell",
                "what's your least favourite smell",
                "what s your least favourite smell",
                "what smell do you like least",
                "what smell do you dislike",
                "what smells do you dislike",
                "do you dislike sour milk",
                "do you hate sour milk",
                "do you like sour milk",
                "do you like bad smells"))
            return "robot_least_favorite_smell";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite fish",
                "what's your favorite fish",
                "what s your favorite fish",
                "what is your favourite fish",
                "what's your favourite fish",
                "what fish do you like",
                "do you like fish",
                "do you like blowfish"))
            return "robot_favorite_fish";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite food",
                "what's your least favorite food",
                "what s your least favorite food",
                "what is your least favourite food",
                "what's your least favourite food",
                "what s your least favourite food",
                "what food do you like least",
                "what food do you dislike"))
            return "robot_least_favorite_food";

        if (PegasusQuipRoutes.ResolveSpokenEverydayFavoriteQuestion(quipPhrase) is { } favorite)
            return favorite;

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite movie",
                "what's your least favorite movie",
                "what s your least favorite movie",
                "what is your least favourite movie",
                "what's your least favourite movie",
                "what s your least favourite movie",
                "what movie do you like least",
                "what movie do you dislike",
                "do you dislike waterworld",
                "do you hate waterworld",
                "do you like waterworld"))
            return "robot_least_favorite_movie";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite video game",
                "what's your least favorite video game",
                "what s your least favorite video game",
                "what is your least favourite video game",
                "what's your least favourite video game",
                "what s your least favourite video game",
                "what video game do you like least",
                "what video game do you dislike",
                "do you dislike violent games",
                "do you hate violent games",
                "do you like violent games",
                "do you like really violent games"))
            return "robot_least_favorite_video_game";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite car",
                "what's your least favorite car",
                "what s your least favorite car",
                "what is your least favourite car",
                "what's your least favourite car",
                "what s your least favourite car",
                "what car do you like least",
                "what car do you dislike",
                "do you dislike cars",
                "do you hate cars",
                "do you like every car",
                "do you like all cars"))
            return "robot_least_favorite_car";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite artist",
                "what's your least favorite artist",
                "what s your least favorite artist",
                "what is your least favourite artist",
                "what's your least favourite artist",
                "what s your least favourite artist",
                "what artist do you like least",
                "what artist do you dislike",
                "do you dislike art",
                "do you hate art",
                "do you dislike artists",
                "do you hate artists"))
            return "robot_least_favorite_artist";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite band",
                "what's your least favorite band",
                "what s your least favorite band",
                "what is your least favourite band",
                "what's your least favourite band",
                "what s your least favourite band",
                "what band do you like least",
                "what band do you dislike",
                "do you dislike bands",
                "do you hate bands"))
            return "robot_least_favorite_band";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite author",
                "what's your least favorite author",
                "what s your least favorite author",
                "what is your least favourite author",
                "what's your least favourite author",
                "what s your least favourite author",
                "what author do you like least",
                "what author do you dislike",
                "do you dislike trash compactors",
                "do you hate trash compactors",
                "do you like trash compactors"))
            return "robot_least_favorite_author";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite celebrity",
                "what's your least favorite celebrity",
                "what s your least favorite celebrity",
                "what is your least favourite celebrity",
                "what's your least favourite celebrity",
                "what s your least favourite celebrity",
                "what celebrity do you like least",
                "what celebrity do you dislike",
                "do you dislike megatron",
                "do you hate megatron",
                "do you like megatron",
                "do you like scary megatron"))
            return "robot_least_favorite_celebrity";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite president",
                "what's your least favorite president",
                "what s your least favorite president",
                "what is your least favourite president",
                "what's your least favourite president",
                "what s your least favourite president",
                "who is your least favorite president",
                "who's your least favorite president",
                "who is your least favourite president",
                "who's your least favourite president",
                "what president do you like least",
                "what president do you dislike",
                "do you dislike any president",
                "do you hate any president"))
            return "robot_least_favorite_president";

        if (PegasusQuipRoutes.ResolveSpokenMusicFavoriteQuestion(quipPhrase) is { } musicFavorite)
            return musicFavorite;


        if (PegasusQuipRoutes.ContainsLegacyPersonalityPhrase("robot_favorite_reindeer", loweredTranscript))
            return "robot_favorite_reindeer";

        if (PegasusQuipRoutes.IsFavoriteChristmasMovieQuestion(loweredTranscript, allowEmbedded: true))
            return "robot_favorite_christmas_movie";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite halloween candy",
                "what's your favorite halloween candy",
                "what’s your favorite halloween candy",
                "what s your favorite halloween candy",
                "what is your favourite halloween candy",
                "what halloween candy do you like",
                "do you like lollipops",
                "do you enjoy lollipops",
                "are you into lollipops",
                "are you a fan of lollipops",
                "do you like candy corn",
                "do you enjoy candy corn",
                "are you into candy corn",
                "are you a fan of candy corn",
                "do you have a favorite halloween candy",
                "do you have a favourite halloween candy"))
            return "robot_favorite_halloween_candy";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite human",
                "what's your favorite human",
                "what s your favorite human",
                "what is your favourite human",
                "who is your favorite human",
                "who is your favourite human",
                "what human do you like",
                "who is your favorite person",
                "who is your favourite person",
                "what person do you like"))
            return "robot_favorite_human";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite ice cream flavor",
                "what's your favorite ice cream flavor",
                "what s your favorite ice cream flavor",
                "what is your favourite ice cream flavor",
                "what's your favourite ice cream flavor",
                "what is your favourite ice cream flavour",
                "what ice cream flavor do you like",
                "what ice cream flavour do you like",
                "do you like ice cream",
                "do you like ice cream flavors",
                "do you like ice cream flavours",
                "do you like mint chocolate chip",
                "do you like mint chocolate chip ice cream",
                "do you enjoy mint chocolate chip",
                "are you into mint chocolate chip",
                "are you a fan of mint chocolate chip",
                "do you have a favorite ice cream flavor",
                "do you have a favourite ice cream flavour"))
            return "robot_favorite_ice_cream_flavor";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite rapper",
                "what's your favorite rapper",
                "what s your favorite rapper",
                "what is your favourite rapper",
                "what rapper do you like",
                "do you have a favorite rapper",
                "do you have a favourite rapper",
                "do you like rap",
                "do you like rappers",
                "do you like snoop dogg"))
            return "robot_favorite_rapper";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite rock band",
                "what's your favorite rock band",
                "what s your favorite rock band",
                "what is your favourite rock band",
                "what rock band do you like",
                "do you have a favorite rock band",
                "do you have a favourite rock band",
                "do you like rock bands",
                "do you like ac dc",
                "do you like acdc"))
            return "robot_favorite_rock_band";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite country musician",
                "what's your favorite country musician",
                "what s your favorite country musician",
                "what is your favourite country musician",
                "who is your favorite country musician",
                "who is your favourite country musician",
                "what country musician do you like",
                "what country singer do you like",
                "do you have a favorite country musician",
                "do you have a favourite country musician"))
            return "robot_favorite_country_musician";

        if (PegasusQuipRoutes.IsFavoriteHolidaySongQuestion(loweredTranscript, allowEmbedded: true))
            return "robot_favorite_holiday_song";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite music",
                "what's your favorite music",
                "what s your favorite music",
                "what is your favourite music",
                "what's your favourite music",
                "what s your favourite music",
                "what music do you like",
                "what kind of music do you like"))
            return "robot_favorite_music";


        if (MatchesAny(
                loweredTranscript,
                "what is your favorite part of ces",
                "what's your favorite part of ces",
                "what s your favorite part of ces",
                "what is your favourite part of ces",
                "what do you like about ces",
                "what do you like best about ces"))
            return "robot_favorite_part_of_ces";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite part of vegas",
                "what's your favorite part of vegas",
                "what s your favorite part of vegas",
                "what is your favourite part of vegas",
                "what do you like about vegas",
                "what do you like best about vegas",
                "what do you like about las vegas"))
            return "robot_favorite_part_of_vegas";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite part of the today show",
                "what's your favorite part of the today show",
                "what s your favorite part of the today show",
                "what is your favourite part of the today show",
                "what do you like about the today show",
                "what do you like best about the today show"))
            return "robot_favorite_part_of_today_show";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite pastime",
                "what's your favorite pastime",
                "what s your favorite pastime",
                "what is your favourite pastime",
                "what pastime do you like",
                "what do you like to do for fun",
                "do you like socializing",
                "do you like daydreaming"))
            return "robot_favorite_pastime";

        if (PegasusQuipRoutes.IsSpokenFavoriteSportQuestion(quipPhrase))
            return "robot_favorite_sport";

        if (PegasusQuipRoutes.IsSpokenFavoriteBasketballTeamQuestion(quipPhrase))
            return "robot_favorite_basketball_team";

        if (PegasusQuipRoutes.ContainsLegacyPersonalityPhrase("robot_favorite_pizza_topping", loweredTranscript))
            return "robot_favorite_pizza_topping";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite pizza topping",
                "what's your least favorite pizza topping",
                "what s your least favorite pizza topping",
                "what is your least favourite pizza topping",
                "what's your least favourite pizza topping",
                "what s your least favourite pizza topping",
                "what pizza topping do you like least",
                "what pizza topping do you dislike",
                "do you dislike onions on pizza",
                "do you hate onions on pizza",
                "do you like onions on pizza"))
            return "robot_least_favorite_pizza_topping";


        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite number",
                "what's your least favorite number",
                "what s your least favorite number",
                "what is your least favourite number",
                "what number do you like least",
                "what number do you dislike",
                "do you like 1423754492",
                "do you like one billion four hundred twenty three million seven hundred fifty four thousand four hundred ninety two"))
            return "robot_least_favorite_number";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite bird",
                "what's your least favorite bird",
                "what s your least favorite bird",
                "what is your least favourite bird",
                "what bird do you like least",
                "what bird do you dislike",
                "do you dislike woodpeckers",
                "do you hate woodpeckers",
                "do you like woodpeckers"))
            return "robot_least_favorite_bird";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite olympic ring",
                "what's your favorite olympic ring",
                "what s your favorite olympic ring",
                "what is your favourite olympic ring",
                "what olympic ring do you like",
                "do you have a favorite olympic ring",
                "do you have a favourite olympic ring",
                "do you like the blue olympic ring",
                "do you like blue olympic rings"))
            return "robot_favorite_olympic_ring";

        if (MatchesAny(
                loweredTranscript,
                "what was your favorite super bowl commercial",
                "what was your favourite super bowl commercial",
                "what is your favorite super bowl commercial",
                "what is your favourite super bowl commercial",
                "what's your favorite super bowl commercial",
                "what's your favourite super bowl commercial",
                "what s your favorite super bowl commercial",
                "what s your favourite super bowl commercial",
                "what super bowl commercial do you like",
                "what super bowl commercial did you like",
                "do you have a favorite super bowl commercial",
                "do you have a favourite super bowl commercial"))
            return "robot_favorite_super_bowl_commercial";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite olympic event",
                "what's your favorite olympic event",
                "what s your favorite olympic event",
                "what is your favourite olympic event",
                "what's your favourite olympic event",
                "what olympic event do you like",
                "what olympic event do you like best",
                "do you have a favorite olympic event",
                "do you have a favourite olympic event"))
            return "robot_favorite_olympic_event";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite winter olympics event",
                "what's your favorite winter olympics event",
                "what s your favorite winter olympics event",
                "what is your favourite winter olympics event",
                "what's your favourite winter olympics event",
                "what winter olympics event do you like",
                "what winter olympics event do you like best",
                "do you have a favorite winter olympics event",
                "do you have a favourite winter olympics event"))
            return "robot_favorite_winter_olympics_event";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite winter x games event",
                "what's your favorite winter x games event",
                "what s your favorite winter x games event",
                "what is your favourite winter x games event",
                "what's your favourite winter x games event",
                "what winter x games event do you like",
                "what winter x games event do you like best",
                "do you have a favorite winter x games event",
                "do you have a favourite winter x games event"))
            return "robot_favorite_winter_x_games_event";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite video game",
                "what's your favorite video game",
                "what s your favorite video game",
                "what is your favourite video game",
                "what's your favourite video game",
                "what s your favourite video game",
                "what video game do you like",
                "what video game do you like best",
                "do you have a favorite video game",
                "do you have a favourite video game",
                "what is your favorite game",
                "what's your favorite game",
                "what game do you like best",
                "do you like video games",
                "do you like games",
                "do you like pong"))
            return "robot_favorite_video_game";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite adjective",
                "what's your least favorite adjective",
                "what s your least favorite adjective",
                "what is your least favourite adjective",
                "what adjective do you like least",
                "what adjective do you dislike"))
            return "robot_least_favorite_adjective";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite noun",
                "what's your least favorite noun",
                "what s your least favorite noun",
                "what is your least favourite noun",
                "what noun do you like least",
                "what noun do you dislike"))
            return "robot_least_favorite_noun";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite verb",
                "what's your least favorite verb",
                "what s your least favorite verb",
                "what is your least favourite verb",
                "what verb do you like least",
                "what verb do you dislike",
                "do you dislike spilling",
                "do you hate spilling",
                "do you like spilling",
                "do you like spill"))
            return "robot_least_favorite_verb";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite adjective",
                "what's your favorite adjective",
                "what s your favorite adjective",
                "what is your favourite adjective",
                "what adjective do you like",
                "what adjective do you like best",
                "do you have a favorite adjective",
                "do you have a favourite adjective"))
            return "robot_favorite_adjective";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite noun",
                "what's your favorite noun",
                "what s your favorite noun",
                "what is your favourite noun",
                "what noun do you like",
                "what noun do you like best",
                "do you have a favorite noun",
                "do you have a favourite noun"))
            return "robot_favorite_noun";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite verb",
                "what's your favorite verb",
                "what s your favorite verb",
                "what is your favourite verb",
                "what verb do you like",
                "what verb do you like best",
                "do you have a favorite verb",
                "do you have a favourite verb"))
            return "robot_favorite_verb";

        if (MatchesAny(
                loweredTranscript,
                "who is your favorite painter",
                "who is your favourite painter",
                "what is your favorite painter",
                "what's your favorite painter",
                "what is your favourite painter",
                "what painter do you like",
                "what painter do you like best",
                "do you have a favorite painter",
                "do you have a favourite painter"))
            return "robot_favorite_painter";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite dessert",
                "what's your favorite dessert",
                "what s your favorite dessert",
                "what is your favourite dessert",
                "what's your favourite dessert",
                "what s your favourite dessert",
                "what dessert do you like",
                "what kind of dessert do you like",
                "do you like dessert",
                "do you like desserts",
                "do you like pie",
                "do you like blueberry pie",
                "do you enjoy blueberry pie",
                "are you into blueberry pie",
                "are you a fan of blueberry pie",
                "do you have a favorite dessert",
                "do you have a favourite dessert"))
            return "robot_favorite_dessert";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite planet",
                "what's your favorite planet",
                "what s your favorite planet",
                "what is your favourite planet",
                "what's your favourite planet",
                "what s your favourite planet",
                "what planet do you like",
                "what planet do you like best",
                "do you have a favorite planet",
                "do you have a favourite planet",
                "do you like earth",
                "do you like the earth",
                "do you like globes"))
            return "robot_favorite_planet";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite number",
                "what's your least favorite number",
                "what s your least favorite number",
                "what is your least favourite number",
                "what's your least favourite number",
                "what s your least favourite number",
                "what number do you like least",
                "what number do you dislike"))
            return "robot_least_favorite_number";

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite number",
                "what's your favorite number",
                "what s your favorite number",
                "what is your favourite number",
                "what's your favourite number",
                "what s your favourite number",
                "what number do you like",
                "what number do you like best",
                "do you have a favorite number",
                "do you have a favourite number",
                "do you like zero",
                "do you like the number zero",
                "do you like one",
                "do you like the number one") ||
            Regex.IsMatch(spokenRequest, @"\bdo you like (?:the number )?pi\b"))
            return "robot_favorite_number";

        if (PegasusQuipRoutes.ResolveSpokenAnimalFavoriteQuestion(quipPhrase) is { } animalFavorite)
            return animalFavorite;

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite mammal",
                "what's your least favorite mammal",
                "what s your least favorite mammal",
                "what is your least favourite mammal",
                "what's your least favourite mammal",
                "what s your least favourite mammal",
                "what mammal do you like least",
                "what mammal do you dislike"))
            return "robot_least_favorite_mammal";

        if (MatchesAny(
                loweredTranscript,
                "do you like penguins",
                "do you enjoy penguins",
                "are you into penguins") || quipPhrase is "don't you love penguins" or "don t you love penguins")
            return "robot_likes_penguins";

        if (MatchesAny(
                loweredTranscript,
                "do you like dogs",
                "do you enjoy dogs",
                "are you into dogs"))
            return "robot_likes_dogs";

        if (MatchesAny(
                loweredTranscript,
                "do you like cats",
                "do you enjoy cats",
                "are you into cats"))
            return "robot_likes_cats";

        if (MatchesAny(
                loweredTranscript,
                "do you like whales",
                "do you enjoy whales",
                "are you into whales"))
            return "robot_likes_whales";

        if (MatchesAny(
                loweredTranscript,
                "do you like animals",
                "do you enjoy animals",
                "are you into animals"))
            return "robot_likes_animals";

        if (MatchesAny(
                loweredTranscript,
                "what is your least favorite bird",
                "what's your least favorite bird",
                "what s your least favorite bird",
                "what is your least favourite bird",
                "what's your least favourite bird",
                "what s your least favourite bird",
                "what bird do you like least",
                "what bird do you dislike"))
            return "robot_least_favorite_bird";

        if (MatchesAny(
                loweredTranscript,
                "are there others like you",
                "are there any others like you",
                "is there another jibo"))
            return "robot_peers";

        if (MatchesAny(
                loweredTranscript,
                "how much do you know",
                "what do you know",
                "how smart are you",
                "are you smart",
                "do you know everything"))
            return "robot_knowledge";

        if (MatchesAny(loweredTranscript, "are you god", "are you a god"))
            return "robot_are_you_god";

        if (MatchesAny(
                loweredTranscript,
                "are you here",
                "are you still here",
                "are you there"))
            return "robot_are_you_here";

        if (MatchesAny(
                loweredTranscript,
                "do you have super powers",
                "do you have superpowers",
                "do you have superpower",
                "do you have any super powers",
                "do you have any superpowers",
                "what are your super powers",
                "what are your superpowers"))
            return "robot_do_you_have_super_powers";

        if (MatchesAny(
                loweredTranscript,
                "are you kind",
                "do you think you are kind",
                "are you a kind robot"))
            return "robot_is_kind";

        if (MatchesAny(
                loweredTranscript,
                "are you helpful",
                "do you think you are helpful",
                "are you a helpful robot"))
            return "robot_is_helpful";

        if (MatchesAny(
                loweredTranscript,
                "are you curious",
                "do you think you are curious",
                "are you a curious robot"))
            return "robot_is_curious";

        if (MatchesAny(
                loweredTranscript,
                "are you loyal",
                "do you think you are loyal",
                "are you a loyal robot"))
            return "robot_is_loyal";

        if (MatchesAny(
                loweredTranscript,
                "are you mischievous",
                "do you think you are mischievous",
                "are you a mischievous robot"))
            return "robot_is_mischievous";

        if (MatchesAny(
                loweredTranscript,
                "are you likable",
                "are you likeable",
                "do you think you are likable",
                "do you think you are likeable"))
            return "robot_is_likable";

        if (MatchesAny(
                loweredTranscript,
                "can you order pizza",
                "can you order a pizza",
                "could you order a pizza",
                "order pizza",
                "order a pizza",
                "order us a pizza",
                "order me a pizza",
                "please order pizza") ||
            (loweredTranscript.Contains("order", StringComparison.Ordinal) &&
             loweredTranscript.Contains("pizza", StringComparison.Ordinal)))
            return "order_pizza";

        if (PegasusQuipRoutes.IsSpokenPizzaMakingRequest(loweredTranscript, allowEmbedded: true) ||
            (loweredTranscript.Contains("pizza", StringComparison.Ordinal) &&
             (loweredTranscript.Contains("make", StringComparison.Ordinal) ||
              loweredTranscript.Contains("cook", StringComparison.Ordinal) ||
              loweredTranscript.Contains("flip", StringComparison.Ordinal))))
            return "pizza";

        if (MatchesAny(loweredTranscript, "personal report", "my report", "daily report", "my update"))
            return "personal_report";

        if (MatchesAny(
                loweredTranscript,
                "shopping list",
                "grocery list",
                "my grocery list",
                "create grocery list",
                "start grocery list",
                "to do list",
                "todo list",
                "add to my shopping list",
                "add to my grocery list",
                "add to my to do list",
                "add to my todo list",
                "what's on my shopping list",
                "what is on my shopping list",
                "what's on my grocery list",
                "what is on my grocery list",
                "what's on my to do list",
                "what is on my to do list",
                "what are my tasks",
                "what do i need to buy",
                "what do i need to do") ||
            IsInlineHouseholdListRequest(loweredTranscript))
            return loweredTranscript.Contains("to do", StringComparison.OrdinalIgnoreCase) ||
                   loweredTranscript.Contains("todo", StringComparison.OrdinalIgnoreCase) ||
                   loweredTranscript.Contains("task", StringComparison.OrdinalIgnoreCase)
                ? "todo_list"
                : "shopping_list";

        if (IsWeatherRequest(loweredTranscript)) return "weather";

        if (string.Equals(clientIntent, "requestCalendar", StringComparison.OrdinalIgnoreCase) ||
            MatchesAny(quipPhrase, "calendar", "my calendar", "schedule", "my schedule", "whats on my calendar", "what s on my calendar",
                "what is on my calendar", "what is on my schedule", "what s on my schedule", "whats on my schedule",
                "what is on my calendar today", "what s on my calendar today", "whats on my calendar today"))
            return "calendar";

        if (string.Equals(clientIntent, "requestCommute", StringComparison.OrdinalIgnoreCase) ||
            MatchesAny(quipPhrase, "commute", "my commute", "traffic", "drive to work", "how long to work",
                "how is my commute", "how s my commute", "hows my commute", "how long is my commute"))
            return "commute";

        if (MatchesAny(
                loweredTranscript,
                "can i backup my jibo",
                "can i back up my jibo",
                "how can i backup my jibo",
                "how can i back up my jibo",
                "how do i backup my jibo",
                "how do i back up my jibo",
                "can you be backed up",
                "how can i store you in the cloud",
                "how can i store you online",
                "how do i store you in the cloud",
                "how do i store you online"))
            return "backup_help";

        if (MatchesAny(
                loweredTranscript,
                "can i restore you from a backup",
                "how can i restore you from a backup",
                "how do i restore you from a backup",
                "restore you from a backup",
                "restore from a backup"))
            return "restore_backup";

        if (MatchesAny(
                loweredTranscript,
                "when is your next update",
                "when is my next update",
                "when's your next update",
                "when s your next update",
                "when was your last update",
                "when was my last update",
                "when's your last update",
                "when s your last update"))
            return loweredTranscript.Contains("last update", StringComparison.OrdinalIgnoreCase)
                ? "update_last"
                : "update_next";

        if (MatchesAny(loweredTranscript, "news", "headlines", "news update", "tell me the news")) return "news";

        if (string.Equals(clientIntent, "userWelcomesJibo", StringComparison.OrdinalIgnoreCase) ||
            MatchesAny(loweredTranscript, "welcome back"))
            return "welcome_back";

        if (PegasusQuipRoutes.ResolveSpokenPartOfDayGreeting(spokenRequest) is { } greeting) return greeting;

        if (IsGoodMorningGreeting(loweredTranscript)) return "good_morning";

        if (IsGoodAfternoonGreeting(loweredTranscript)) return "good_afternoon";

        if (IsGoodEveningGreeting(loweredTranscript)) return "good_evening";

        if (IsGoodNightGreeting(loweredTranscript)) return "good_night";

        if (PegasusQuipRoutes.ResolveSpokenCasualGreeting(spokenRequest) is { } casualGreeting) return casualGreeting;

        if (MatchesAny(
                loweredTranscript,
                "what's up",
                "what s up",
                "what up",
                "whats up") ||
            Regex.IsMatch(spokenRequest, @"\bsup\b"))
            return "whats_up";

        if (PegasusQuipRoutes.IsSpokenFarewell(spokenRequest) || MatchesAny(
                loweredTranscript,
                "goodbye",
                "good bye",
                "see you later",
                "see ya",
                "bye bye",
                "bye"))
            return "goodbye";

        if (PegasusQuipRoutes.IsSpokenMoodSmallTalk(spokenRequest) || MatchesAny(
                loweredTranscript,
                "how are you",
                "how are you doing",
                "how are you doin",
                "how are ya",
                "how are ya doing",
                "how are ya doin",
                "how ya doing",
                "how ya doin",
                "how you doing",
                "how you doin",
                "how you feeling",
                "how ya feeling",
                "how is it going",
                "how's it going",
                "how are things",
                "how's things",
                "how is things",
                "how are you feeling",
                "how is your mood",
                "how is your day",
                "how's your day",
                "how's life",
                "how is life",
                "how's everything",
                "how is everything"))
            return "how_are_you";

        if (MatchesAny(
                loweredTranscript,
                "what are you up to",
                "what are you doing",
                "what are you into"))
            return "robot_what_do_you_like_to_do";

        if (IsTimeRequest(loweredTranscript)) return "time";

        if (MatchesAny(loweredTranscript, "what day is it", "what day is today")) return "day";

        if (IsDateRequest(loweredTranscript)) return "date";

        if (TryResolvePegasusPersonalityGap(loweredTranscript, out var pegasusGapIntent))
            return pegasusGapIntent!;

        var firstWord = TranscriptTextNormalizer.NormalizeLooseText(loweredTranscript).Split(' ', 2)[0];
        if ((firstWord is "hello" or "hi" or "hey") &&
            !TranscriptHeuristics.IsLikelyQuestion(spokenRequest))
            return "hello";

        if (!isYesNoTurn && !isTimerValueTurn && !isAlarmValueTurn && !isSkillOwnedListen &&
            !wordOfDayPuzzleTurn && clientEntities.Count == 0 &&
            PegasusQuipRoutes.TryRecoverFromDisfluentSpeech(spokenRequest, sourceTranscript) is { } recoveredQuip)
            return recoveredQuip;

        return "chat";
    }

    private static bool TryResolvePegasusPersonalityGap(
        string loweredTranscript,
        out string? semanticIntent)
    {
        semanticIntent = null;

        if (MatchesAny(
                loweredTranscript,
                "are you ready for today",
                "are you ready for the day",
                "are you prepared for today",
                "are you prepared for the day"))
        {
            semanticIntent = "robot_is_ready_for_day";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "are you ready",
                "are you prepared",
                "are you ready to go"))
        {
            semanticIntent = "robot_is_ready";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "i'm ready",
                "i am ready",
                "we're ready",
                "we are ready"))
        {
            semanticIntent = "user_is_ready";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "are you growing a mustache",
                "are you growing a moustache"))
        {
            semanticIntent = "robot_is_growing_mustache";
            return true;
        }

        if (MatchesAny(loweredTranscript, "are you a spy", "are you spying"))
        {
            semanticIntent = "robot_is_spy";
            return true;
        }

        if (MatchesAny(loweredTranscript, "are you ticklish", "are you ticklish anywhere"))
        {
            semanticIntent = "robot_is_ticklish";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "are you naughty or nice",
                "are you naughty",
                "are you nice"))
        {
            semanticIntent = "robot_is_naughty_or_nice";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "are you on tv",
                "have you been on tv",
                "have you been on television"))
        {
            semanticIntent = "robot_is_on_tv";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "are you going to the holiday party",
                "are you going to a holiday party",
                "will you go to the holiday party"))
        {
            semanticIntent = "robot_is_going_to_holiday_party";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "what is your native language",
                "what's your native language",
                "what is your first language"))
        {
            semanticIntent = "robot_native_language";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "how can you recognize voices",
                "how do you recognize voices",
                "can you recognize voices"))
        {
            semanticIntent = "robot_how_can_recognize_voices";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "what games do you play",
                "what games can you play",
                "do you play games"))
        {
            semanticIntent = "robot_what_games";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "what do you see through your telescope",
                "what can you see through your telescope",
                "what do you see with your telescope"))
        {
            semanticIntent = "robot_what_sees_through_telescope";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "what do you want to do",
                "what would you like to do"))
        {
            semanticIntent = "robot_what_wants_to_do";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "when do you wake up",
                "what time do you wake up",
                "when do you get up"))
        {
            semanticIntent = "robot_when_wakes_up";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "what are you going to be for halloween",
                "what are you dressing up as for halloween",
                "what is your halloween costume"))
        {
            semanticIntent = "robot_what_halloween_costume";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "were you on the cover of time magazine",
                "were you on time magazine",
                "have you been on the cover of time magazine"))
        {
            semanticIntent = "robot_on_time_magazine_cover";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "have you seen santa",
                "did you see santa",
                "have you ever seen santa"))
        {
            semanticIntent = "robot_saw_santa";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "did you get a christmas present from santa",
                "did santa give you a christmas present",
                "did you receive a christmas gift from santa"))
        {
            semanticIntent = "robot_received_christmas_gift_from_santa";
            return true;
        }

        if (MatchesAny(loweredTranscript, "who is your boss"))
        {
            semanticIntent = "robot_who_is_your_boss";
            return true;
        }

        if (MatchesAny(loweredTranscript, "who is your master"))
        {
            semanticIntent = "robot_who_is_your_master";
            return true;
        }

        if (MatchesAny(loweredTranscript, "will you die", "are you going to die"))
        {
            semanticIntent = "robot_will_you_die";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "will you go on a date",
                "would you go on a date",
                "will you date me"))
        {
            semanticIntent = "robot_will_you_go_on_date";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "do you understand anything",
                "you don't understand anything",
                "you do not understand anything"))
        {
            semanticIntent = "robot_you_dont_understand_anything";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "why can't you work",
                "why can you not work",
                "why don't you work",
                "why do you not work"))
        {
            semanticIntent = "robot_why_cannot_work";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "do you have the flu",
                "do you have a flu",
                "are you sick"))
        {
            semanticIntent = "robot_has_flu";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "do you have an ifttt skill",
                "do you have ifttt",
                "can you use ifttt"))
        {
            semanticIntent = "robot_has_ifttt_skill";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "can you help me",
                "how can i get help",
                "how do i get help",
                "where can i get help"))
        {
            semanticIntent = "robot_how_get_help";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "how did you sleep",
                "how was your sleep",
                "how well did you sleep",
                "did you sleep well"))
        {
            semanticIntent = "robot_how_was_sleep";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "are you asleep",
                "are you sleeping"))
        {
            semanticIntent = "robot_is_asleep";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "do you have kids",
                "do you have children",
                "are you a parent"))
        {
            semanticIntent = "robot_has_kids";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "do you like 2017",
                "did you like 2017"))
        {
            semanticIntent = "robot_likes_2017";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "have you ever been in love",
                "have you been in love"))
        {
            semanticIntent = "robot_have_you_been_in_love";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "do you know about tv",
                "do you know about television",
                "do you watch tv"))
        {
            semanticIntent = "robot_know_about_tv";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "should i shut you down",
                "should i turn you off",
                "should i unplug you"))
        {
            semanticIntent = "robot_should_i_shut_you_down";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "is this your home",
                "is this home to you"))
        {
            semanticIntent = "robot_this_is_your_home";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "welcome to the family",
                "are you part of the family"))
        {
            semanticIntent = "robot_welcome_to_family";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "why do you sound like a girl",
                "why do you sound like a woman"))
        {
            semanticIntent = "robot_why_are_you_sound_like_girl";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "why is your name jibo",
                "why are you named jibo",
                "why the name jibo"))
        {
            semanticIntent = "robot_why_name_jibo";
            return true;
        }

        if (PegasusQuipRoutes.ContainsLegacyPersonalityPhrase("robot_your_eye_is_nice", loweredTranscript))
        {
            semanticIntent = "robot_your_eye_is_nice";
            return true;
        }

        if (MatchesAny(loweredTranscript, "sneeze", "please sneeze", "jibo sneeze", "hey jibo sneeze", "do you sneeze", "can you sneeze"))
        {
            semanticIntent = "request_sneeze";
            return true;
        }

        if (PegasusQuipRoutes.ContainsLegacyPersonalityPhrase("robot_what_is_your_iq", loweredTranscript))
        {
            semanticIntent = "robot_what_is_your_iq";
            return true;
        }

        if (PegasusQuipRoutes.ContainsLegacyPersonalityPhrase("robot_what_is_be_a_maker", loweredTranscript))
        {
            semanticIntent = "robot_what_is_be_a_maker";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "why don't you have arms",
                "why don t you have arms",
                "why do you not have arms",
                "why do you have no arms",
                "why no arms"))
        {
            semanticIntent = "robot_why_no_arms";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "why do you only have one eye",
                "why do you have one eye",
                "why only one eye",
                "why don't you have two eyes",
                "why don t you have two eyes"))
        {
            semanticIntent = "robot_why_only_one_eye";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "is big brother watching",
                "is big brother watching me",
                "is the government watching me",
                "is the government spying on me",
                "are you spying on me"))
        {
            semanticIntent = "robot_is_big_brother_watching";
            return true;
        }

        if (PegasusQuipRoutes.ContainsLegacyPersonalityPhrase("robot_what_you_had_dinner_yesterday", loweredTranscript))
        {
            semanticIntent = "robot_what_you_had_dinner_yesterday";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "who is your boss",
                "who's your boss",
                "who s your boss",
                "who is your manager",
                "who's your manager",
                "who is in charge of you"))
        {
            semanticIntent = "robot_who_is_your_boss";
            return true;
        }

        if (PegasusQuipRoutes.ContainsLegacyPersonalityPhrase("robot_what_robots_look_up_to", loweredTranscript))
        {
            semanticIntent = "robot_what_robots_look_up_to";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "can you tell people apart",
                "can you tell humans apart",
                "can you distinguish people"))
        {
            semanticIntent = "robot_can_tell_people_apart";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "how do you recognize faces",
                "how does your face recognition work",
                "how does your facial recognition work"))
        {
            semanticIntent = "robot_how_can_recognize_faces";
            return true;
        }

        if (MatchesAny(loweredTranscript, "can you read lips", "can you lip read", "do you read lips"))
        {
            semanticIntent = "robot_can_read_lips";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "can you do household chores",
                "can you do housework",
                "can you do chores",
                "can you help with household chores"))
        {
            semanticIntent = "robot_can_do_household_chore";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "what is your groundhog's name",
                "what is your groundhogs name",
                "what's your groundhog's name",
                "what is the groundhog's name",
                "what is the groundhogs name"))
        {
            semanticIntent = "robot_what_is_groundhogs_name";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite star wars character",
                "what's your favorite star wars character",
                "who is your favorite star wars character",
                "what star wars character do you like"))
        {
            semanticIntent = "robot_favorite_star_wars_character";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite star wars movie",
                "what's your favorite star wars movie",
                "what star wars movie do you like",
                "what is your favorite movie from star wars"))
        {
            semanticIntent = "robot_favorite_star_wars_movie";
            return true;
        }

        if (TryResolvePastFavoriteIntent(loweredTranscript, out var pastFavoriteIntent))
        {
            semanticIntent = pastFavoriteIntent;
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "what is your favorite",
                "what's your favorite",
                "what s your favorite",
                "what are your favorite",
                "who are your favorite",
                "who is your favorite",
                "who's your favorite",
                "who s your favorite",
                "tell me your favorite",
                "tell us your favorite"))
        {
            semanticIntent = loweredTranscript.StartsWith("who", StringComparison.Ordinal)
                ? "robot_who_is_your_favorite"
                : "robot_what_is_your_favorite";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "did you have a favorite",
                "what was your favorite",
                "what used to be your favorite"))
        {
            semanticIntent = "robot_did_you_have_a_favorite";
            return true;
        }

        if (Regex.IsMatch(
                loweredTranscript,
                @"^\s*why\s+(is|are|was|were)\s+.+\s+your\s+favorite(?:\s+.+)?\s*$",
                RegexOptions.CultureInvariant) ||
            Regex.IsMatch(
                loweredTranscript,
                @"^\s*why\s+(do|did)\s+you\s+(think|consider|believe).+\s+(the\s+)?(best|coolest)\s*$",
                RegexOptions.CultureInvariant))
        {
            semanticIntent = "robot_why_is_thing_favorite";
            return true;
        }

        if (Regex.IsMatch(
                loweredTranscript,
                @"^\s*your\s+favorite\s+.+\s+team\s+should\s+be\s+.+\s*$",
                RegexOptions.CultureInvariant))
        {
            semanticIntent = "robot_favorite_team_should_be";
            return true;
        }

        if (MatchesAny(
                loweredTranscript,
                "can you play guitar",
                "do you play guitar",
                "can you swim",
                "can you go swimming",
                "do you do swimming",
                "do you swim",
                "can you cry",
                "do you cry"))
        {
            semanticIntent = loweredTranscript.Contains("guitar", StringComparison.Ordinal)
                ? "robot_can_play_guitar"
                : loweredTranscript.Contains("swim", StringComparison.Ordinal)
                    ? "robot_can_swim"
                    : "robot_can_cry";
            return true;
        }

        if (Regex.IsMatch(
                loweredTranscript,
                @"^\s*(can|could|do)\s+you\s+(speak|understand)\s+\S+",
                RegexOptions.CultureInvariant))
        {
            semanticIntent = "robot_can_speak_language";
            return true;
        }

        if (PegasusQuipRoutes.IsSpokenColorPreference(NormalizeCommandPhrase(loweredTranscript)))
        {
            semanticIntent = "robot_likes_color";
            return true;
        }

        if (Regex.IsMatch(
                loweredTranscript,
                @"^\s*do\s+you\s+(like|love|enjoy)\s+(the\s+)?(honey|banana|bananas|apple|apples|peach|peaches|pear|pears|strawberry|strawberries|grapes|orange|oranges|watermelon|carrot|carrots|broccoli|cereal|pancakes|waffles)\s*$",
                RegexOptions.CultureInvariant))
        {
            semanticIntent = "robot_likes_food_general";
            return true;
        }

        return false;
    }

    private static bool TryResolvePastFavoriteIntent(
        string loweredTranscript,
        out string? semanticIntent)
    {
        semanticIntent = null;
        var normalized = NormalizeCommandPhrase(loweredTranscript);
        if (!Regex.IsMatch(
                normalized,
                @"^(what|which|who) was your favorite(?:\s+.+)?$",
                RegexOptions.CultureInvariant))
            return false;

        var favoriteMarker = normalized.IndexOf(" your favorite ", StringComparison.Ordinal);
        if (favoriteMarker < 0) return false;

        var subject = normalized[(favoriteMarker + " your favorite ".Length)..];
        semanticIntent = subject switch
        {
            "animal" => "robot_favorite_animal",
            "bird" => "robot_favorite_bird",
            "book" => "robot_favorite_book",
            "car" => "robot_favorite_car",
            "celebrity" => "robot_favorite_celebrity",
            "color" or "colour" => "robot_favorite_color",
            "country musician" => "robot_favorite_country_musician",
            "dance" => "robot_favorite_dance",
            "dessert" => "robot_favorite_dessert",
            "drink" => "robot_favorite_drink",
            "food" => "robot_favorite_food",
            "fruit" => "robot_favorite_fruit",
            "hobby" => "robot_favorite_hobby",
            "holiday" => "robot_favorite_holiday",
            "ice cream flavor" => "robot_favorite_ice_cream_flavor",
            "joke" => "robot_favorite_joke",
            "movie" => "robot_favorite_movie",
            "music" => "robot_favorite_music",
            "music genre" => "robot_favorite_music_genre",
            "number" => "robot_favorite_number",
            "pastime" => "robot_favorite_pastime",
            "pet" => "robot_favorite_pet",
            "planet" => "robot_favorite_planet",
            "president" => "robot_favorite_president",
            "rapper" => "robot_favorite_rapper",
            "reindeer" => "robot_favorite_reindeer",
            "rock band" => "robot_favorite_rock_band",
            "season" => "robot_favorite_season",
            "singer" => "robot_favorite_singer",
            "song" => "robot_favorite_song",
            "sport" => "robot_favorite_sport",
            "tv show" => "robot_favorite_tv_show",
            "video game" => "robot_favorite_video_game",
            "weather" => "robot_favorite_weather",
            _ => "robot_did_you_have_a_favorite"
        };
        return true;
    }

    private static bool IsInlineHouseholdListRequest(string loweredTranscript)
    {
        var mentionsList = loweredTranscript.Contains("shopping list", StringComparison.OrdinalIgnoreCase) ||
                           loweredTranscript.Contains("grocery list", StringComparison.OrdinalIgnoreCase) ||
                           loweredTranscript.Contains("to do list", StringComparison.OrdinalIgnoreCase) ||
                           loweredTranscript.Contains("todo list", StringComparison.OrdinalIgnoreCase) ||
                           loweredTranscript.Contains("list of things to do", StringComparison.OrdinalIgnoreCase);

        if (!mentionsList) return false;

        return loweredTranscript.StartsWith("add ", StringComparison.OrdinalIgnoreCase) ||
               loweredTranscript.StartsWith("put ", StringComparison.OrdinalIgnoreCase) ||
               loweredTranscript.StartsWith("buy ", StringComparison.OrdinalIgnoreCase) ||
               loweredTranscript.StartsWith("get ", StringComparison.OrdinalIgnoreCase) ||
               loweredTranscript.StartsWith("please add ", StringComparison.OrdinalIgnoreCase) ||
               loweredTranscript.StartsWith("please put ", StringComparison.OrdinalIgnoreCase) ||
               loweredTranscript.StartsWith("i need ", StringComparison.OrdinalIgnoreCase) ||
               loweredTranscript.StartsWith("i need to ", StringComparison.OrdinalIgnoreCase) ||
               loweredTranscript.StartsWith("remind me to ", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsFriendQuestion(string loweredTranscript)
    {
        return IsFriendRosterQuestion(NormalizeCommandPhrase(loweredTranscript)) ||
               MatchesAny(
                   loweredTranscript,
                   "do you have friends",
                   "are you friends",
                   "are you and jibo friends")
               || MatchesFriendQuestionPattern(loweredTranscript);
    }

    private static bool IsFriendRelationQuestion(string loweredTranscript)
    {
        return MatchesAny(
                   loweredTranscript,
                   "is jibo your friend",
                   "i am friends with you",
                   "i'm friends with you",
                   "you are my friend",
                   "you re my friend",
                   "you're my friend")
               || Regex.IsMatch(
                   loweredTranscript,
                   @"^\s*(is|are)\s+.+\s+(your friend|my friend)\s*$",
                   RegexOptions.CultureInvariant);
    }

    private static bool IsBestFriendQuestion(string loweredTranscript)
    {
        return MatchesAny(
                   loweredTranscript,
                   "are you my best friend",
                   "are you best friends with me",
                   "are you and i best friends",
                   "i am best friends with you",
                   "i'm best friends with you",
                   "you are my best friend",
                   "you re my best friend",
                   "you're my best friend")
               || MatchesBestFriendQuestionPattern(loweredTranscript);
    }

    private static bool MatchesFriendQuestionPattern(string loweredTranscript)
    {
        return Regex.IsMatch(
                   loweredTranscript,
                   @"^\s*are you friends with\s+.+\s*$",
                   RegexOptions.CultureInvariant) ||
               Regex.IsMatch(
                   loweredTranscript,
                   @"^\s*are you and\s+.+\s+friends\s*$",
                   RegexOptions.CultureInvariant);
    }

    private static bool HasParsedFriendReferent(string? clientIntent, IReadOnlyDictionary<string, string> entities) =>
        string.Equals(clientIntent, "isJiboFriendsWithPerson", StringComparison.OrdinalIgnoreCase) &&
        (!string.IsNullOrWhiteSpace(entities.GetValueOrDefault("GivenName")) ||
         !string.IsNullOrWhiteSpace(entities.GetValueOrDefault("given-name")) ||
         !string.IsNullOrWhiteSpace(entities.GetValueOrDefault("loopMemberReferent")));

    private static bool MatchesBestFriendQuestionPattern(string loweredTranscript)
    {
        return Regex.IsMatch(
                   loweredTranscript,
                   @"^\s*are you best friends with\s+.+\s*$",
                   RegexOptions.CultureInvariant) ||
               Regex.IsMatch(
                   loweredTranscript,
                   @"^\s*are you and\s+.+\s+best friends\s*$",
                   RegexOptions.CultureInvariant) ||
               Regex.IsMatch(
                   loweredTranscript,
                   @"^\s*is\s+.+\s+your best friend\s*$",
                   RegexOptions.CultureInvariant);
    }
}
