using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Domain.Models;
using Jibo.Runtime.Abstractions;
using Microsoft.Extensions.Logging;

namespace Jibo.Cloud.Application.Services;

public sealed partial class JiboInteractionService
{
    private static readonly string[] DefaultAgeReplies =
    [
        "I'm ${jibo.age}.",
        "At the moment I'm ${jibo.age.days.supplemented} old, but who's counting.",
        "I'm ${jibo.age.minutes.supplemented} old, but who's counting.",
        "For now I'm ${jibo.age.days.supplemented} old.",
        "Right now I'm ${jibo.age}.",
        "I am exactly ${jibo.age} old today. That's right. Today is my birthday.",
        "Funny you should ask! Today's my birthday. I was first powered up ${jibo.age} ago today. Seems like just yesterday.",
        "I'm exactly ${jibo.age} old. Today is my birthday! Happy Birthday Jibo, if I do say so myself.",
        "At the moment I'm ${jibo.age.days.supplemented} old",
        "I was first powered up on ${jibo.birthdate}, which makes me ${jibo.age.days.supplemented} old. I'm ${jibo.zodiac.supplemented}.",
        "My power went on for the first time ${jibo.age.days.supplemented} ago. But who's counting.",
        "I am ${jibo.age.days.supplemented} old, first powered up on ${jibo.birthdate}. Seems like just yesterday.",
        "I was powered on for the first time today, so that makes me less than one day old. Wow I'm young.",
        "Since I was powered on for the first time today, I am not even one day old yet. That's how Jibo ages work."
    ];

    private JiboInteractionDecision BuildRobotAgeDecision(
        TurnContext turn,
        JiboExperienceCatalog catalog,
        DateTimeOffset? referenceLocalTime,
        string intentName)
    {
        var birthdate = ResolveRobotBirthdate(turn);
        var referenceMoment = referenceLocalTime ?? DateTimeOffset.UtcNow;
        var authored = BuildPerformanceDecision(catalog, intentName, string.Empty, "JBO_HowOldAreYou",
            referenceMoment, birthdate);
        if (!string.IsNullOrWhiteSpace(authored.ReplyText))
            return authored with { SkillName = "chitchat-skill" };

        var referenceDate = DateOnly.FromDateTime(referenceMoment.Date);
        var isBirthday = IsRobotBirthday(referenceDate, birthdate);
        var ageYears = ComputeAgeYears(referenceDate, birthdate);
        var ageDays = Math.Max(0, referenceDate.DayNumber - birthdate.DayNumber);

        var ageReplies = catalog.AgeReplies.Count == 0 ? DefaultAgeReplies : catalog.AgeReplies;
        var eligibleReplies = FilterAgeReplies(ageReplies, isBirthday, ageYears, ageDays);
        var preferredSnippets = isBirthday
            ? new[] { "today is my birthday", "today's my birthday", "first powered up", "less than one day" }
            : new[] { "who's counting", "first powered up on", "at the moment", "for now" };
        var selected = SelectLegacyReply(eligibleReplies, preferredSnippets);

        var reply = RenderAgeTemplate(selected, referenceLocalTime, birthdate);
        if (!string.IsNullOrWhiteSpace(reply))
            return new JiboInteractionDecision(
                intentName,
                reply,
                SkillName: "chitchat-skill",
                ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());

        var ageDescription = DescribePersonaAge(referenceDate, birthdate);
        reply = $"I count {FormatBirthdateWords(birthdate)} as my birthday, so I am {ageDescription}.";

        return new JiboInteractionDecision(
            intentName,
            reply,
            SkillName: "chitchat-skill",
            ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
    }

    private static IReadOnlyList<string> FilterAgeReplies(
        IReadOnlyList<string> replies,
        bool isBirthday,
        int ageYears,
        int ageDays)
    {
        static bool IsBirthdayLine(string reply)
        {
            return reply.Contains("birthday", StringComparison.OrdinalIgnoreCase) ||
                   reply.Contains("ago today", StringComparison.OrdinalIgnoreCase) ||
                   reply.Contains("less than one day", StringComparison.OrdinalIgnoreCase) ||
                   reply.Contains("not even one day", StringComparison.OrdinalIgnoreCase);
        }

        static bool IsFirstDayLine(string reply)
        {
            return reply.Contains("less than one day", StringComparison.OrdinalIgnoreCase) ||
                   reply.Contains("not even one day", StringComparison.OrdinalIgnoreCase);
        }

        var filtered = replies
            .Where(reply =>
            {
                var birthdayLine = IsBirthdayLine(reply);
                if (isBirthday)
                {
                    if (!birthdayLine) return false;
                    if (ageYears == 0 && ageDays <= 1) return IsFirstDayLine(reply);
                    if (ageDays > 1) return !IsFirstDayLine(reply);
                    return true;
                }

                return !birthdayLine;
            })
            .ToArray();

        return filtered.Length > 0 ? filtered : replies.Where(reply => !IsBirthdayLine(reply)).ToArray();
    }

    private JiboInteractionDecision BuildRobotBirthdayDecision(
        TurnContext turn, JiboExperienceCatalog catalog, DateTimeOffset? referenceLocalTime)
    {
        var birthdate = ResolveRobotBirthdate(turn);
        return BuildPerformanceDecision(catalog, "robot_birthday", $"My birthday is {FormatBirthdateWords(birthdate)}.",
            "JBO_WhenIsJiboBirthday", referenceLocalTime, birthdate);
    }

    internal static string RenderAgeTemplate(
        string template,
        DateTimeOffset? referenceLocalTime,
        DateOnly birthdate)
    {
        if (string.IsNullOrWhiteSpace(template)) return string.Empty;

        var referenceMoment = referenceLocalTime ?? DateTimeOffset.UtcNow;
        var referenceDate = DateOnly.FromDateTime(referenceMoment.Date);
        var ageYears = ComputeAgeYears(referenceDate, birthdate);
        var ageDays = Math.Max(0, referenceDate.DayNumber - birthdate.DayNumber);
        var birthMoment = new DateTimeOffset(
            DateTime.SpecifyKind(birthdate.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc));
        var ageMinutes = Math.Max(0, (int)Math.Round((referenceMoment.UtcDateTime - birthMoment.UtcDateTime).TotalMinutes));
        var yearsSupplemented = FormatAgeUnit(ageYears, "year");
        var daysSupplemented = FormatAgeUnit(ageDays, "day");
        var minutesSupplemented = FormatAgeUnit(ageMinutes, "minute");
        var zodiacLabel = DescribeZodiacSign(birthdate);

        return template
            .Replace("${jibo.age.minutes.supplemented}", minutesSupplemented, StringComparison.Ordinal)
            .Replace("${jibo.age.days.supplemented}", daysSupplemented, StringComparison.Ordinal)
            .Replace("${jibo.age.years.supplemented}", yearsSupplemented, StringComparison.Ordinal)
            .Replace("${jibo.age.supplemented}", yearsSupplemented, StringComparison.Ordinal)
            .Replace("${jibo.birthdate}", FormatBirthdateWords(birthdate), StringComparison.Ordinal)
            .Replace("${jiboNLBirthdate}", FormatBirthdateWords(birthdate), StringComparison.Ordinal)
            .Replace("${jibo.birthday}", FormatBirthdateWords(birthdate), StringComparison.Ordinal)
            .Replace("${jibo.zodiac.supplemented}", zodiacLabel, StringComparison.Ordinal)
            .Replace("${jibo.age.value}", ageYears.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("${jibo.age} old", yearsSupplemented + " old", StringComparison.Ordinal)
            .Replace("${jibo.age} ago", yearsSupplemented + " ago", StringComparison.Ordinal)
            .Replace("${jibo.age}", ageYears.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private static JiboInteractionDecision BuildTriggerIgnoredDecision()
    {
        return new JiboInteractionDecision(
            "trigger_ignored",
            string.Empty,
            "chitchat-skill",
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["skillId"] = "chitchat-skill",
                ["cloudResponseMode"] = "completion_only"
            });
    }

    private JiboInteractionDecision BuildReactiveGreetingDecision(
        TurnContext turn,
        JiboExperienceCatalog catalog,
        string greetingIntent,
        DateTimeOffset? referenceLocalTime,
        bool recordPresence = true)
    {
        var presence = ResolveGreetingPresenceProfile(turn);
        var displayName = ResolvePreferredGreetingName(turn, presence);

        if (JiboPartOfDayExtensions.TryGetClaimedPartOfDay(greetingIntent, out var claimed))
        {
            var localTime = referenceLocalTime ?? DateTimeOffset.UtcNow;
            var actual = JiboPartOfDayExtensions.GetPartOfDay(localTime);
            if (!JiboPartOfDayExtensions.MatchesClaim(actual, claimed))
            {
                var correction = PartOfDayCorrectionReplyBuilder.BuildSelection(
                    catalog,
                    randomizer,
                    claimed,
                    displayName,
                    referenceLocalTime);
                const string correctionRoute = "PartOfDayCorrection";
                if (recordPresence)
                    RecordGreetingPresence(turn, presence, correctionRoute, greetingIntent, displayName, false);
                return new JiboInteractionDecision(
                    greetingIntent,
                    correction.ReplyText,
                    SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(correction, "PartOfDayCorrection"),
                    ContextUpdates: LegacyMimDecisionMetadata.ApplyEmotion(
                        BuildGreetingContextUpdates(correctionRoute, presence.PrimaryPersonId, false),
                        correction.Emotion));
            }
        }

        var selection = LegacyMimGreetingReplyBuilder.BuildReactiveGreeting(
            catalog,
            randomizer,
            greetingIntent,
            displayName,
            referenceLocalTime);
        const string route = "ReactiveGreeting";
        if (recordPresence)
            RecordGreetingPresence(turn, presence, route, greetingIntent, displayName, false);
        return new JiboInteractionDecision(
            greetingIntent,
            selection.ReplyText,
            SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(selection, "ReactiveGreeting"),
            ContextUpdates: LegacyMimDecisionMetadata.ApplyEmotion(
                BuildGreetingContextUpdates(route, presence.PrimaryPersonId, false),
                selection.Emotion));
    }

    private JiboInteractionDecision BuildWhatsUpDecision(
        TurnContext turn,
        JiboExperienceCatalog catalog,
        DateTimeOffset? referenceLocalTime)
    {
        var presence = ResolveGreetingPresenceProfile(turn);
        var displayName = ResolvePreferredGreetingName(turn, presence);
        var selection = LegacyMimGreetingReplyBuilder.BuildWhatsUp(
            catalog,
            randomizer,
            displayName,
            referenceLocalTime);

        return new JiboInteractionDecision(
            "whats_up",
            selection.ReplyText,
            SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(selection, "WhatsUpResp"),
            ContextUpdates: LegacyMimDecisionMetadata.ApplyEmotion(
                BuildGreetingContextUpdates("WhatsUp", presence.PrimaryPersonId, false),
                selection.Emotion));
    }

    private JiboInteractionDecision BuildGoodbyeDecision(
        TurnContext turn,
        JiboExperienceCatalog catalog,
        DateTimeOffset? referenceLocalTime)
    {
        var presence = ResolveGreetingPresenceProfile(turn);
        var displayName = ResolvePreferredGreetingName(turn, presence);
        IReadOnlyList<string>? activeHolidays = null;
        if (referenceLocalTime is { Month: 12, Day: >= 18 and <= 24 } localTime)
        {
            var christmas = new DateOnly(localTime.Year, 12, 25);
            var loopId = ReadTenantAttribute(turn, "loopId") ?? "openjibo-default-loop";
            if (cloudStateStore is not null)
                activeHolidays = JiboHolidayGreeting.GetTodaysHolidayNames(cloudStateStore.GetHolidays(loopId), christmas);
        }

        var selection = LegacyMimGreetingReplyBuilder.BuildGoodbye(
            catalog,
            randomizer,
            displayName,
            referenceLocalTime,
            activeHolidays);

        return new JiboInteractionDecision(
            "goodbye",
            selection.ReplyText,
            SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(selection, "GoodbyeRespCM"),
            ContextUpdates: LegacyMimDecisionMetadata.ApplyEmotion(
                BuildGreetingContextUpdates("Goodbye", presence.PrimaryPersonId, false),
                selection.Emotion));
    }

    private JiboInteractionDecision BuildProactiveGreetingDecision(
        TurnContext turn,
        GreetingPresenceProfile presence,
        DateTimeOffset? referenceLocalTime)
    {
        var displayName = ResolvePreferredGreetingName(turn, presence);
        var today = DateOnly.FromDateTime((referenceLocalTime ?? DateTimeOffset.UtcNow).Date);
        var birthday = ResolveBirthdayGreeting(turn, presence, today);
        var birthdayRecorded = birthday is not null &&
            RecordGreetingPresence(turn, presence, birthday.Route, birthday.IntentName, displayName, true, today);
        var specialGreeting = birthdayRecorded ? birthday : ResolveHolidayGreeting(turn, today);
        var route = specialGreeting?.Route ?? "ProactiveGreeting";
        var intentName = specialGreeting?.IntentName ?? "proactive_greeting";
        var replyText = specialGreeting is null
            ? BuildProactiveGreetingReply(turn, presence, displayName, referenceLocalTime)
            : string.IsNullOrWhiteSpace(displayName)
                ? $"{specialGreeting.Prefix}. I am glad to see you."
                : $"{specialGreeting.Prefix}, {displayName}. It is nice to celebrate with you.";
        if (!birthdayRecorded)
            RecordGreetingPresence(turn, presence, route, intentName, displayName, true);
        return new JiboInteractionDecision(
            intentName,
            replyText,
            ContextUpdates: BuildGreetingContextUpdates(route, presence.PrimaryPersonId, true));
    }

    private string? ResolvePreferredGreetingName(TurnContext turn, GreetingPresenceProfile presence)
    {
        var rememberedName = personalMemoryStore.GetName(ResolveTenantScope(turn, presence.PrimaryPersonId));
        if (!string.IsNullOrWhiteSpace(rememberedName)) return ToDisplayName(rememberedName);

        var tenantRememberedName = personalMemoryStore.GetName(ResolveTenantScope(turn));
        if (!string.IsNullOrWhiteSpace(tenantRememberedName)) return ToDisplayName(tenantRememberedName);

        var primaryPersonId = presence.PrimaryPersonId;
        if (CanUseLoopFirstNameFallback(presence) &&
            !string.IsNullOrWhiteSpace(primaryPersonId) &&
            presence.LoopUserFirstNames.TryGetValue(primaryPersonId, out var firstName) &&
            !string.IsNullOrWhiteSpace(firstName))
            return ToDisplayName(firstName);

        return null;
    }

    private static bool CanUseLoopFirstNameFallback(GreetingPresenceProfile presence)
    {
        if (string.IsNullOrWhiteSpace(presence.PrimaryPersonId)) return false;
        return presence.PeoplePresentIds.Count <= 1;
    }

    private static string ToDisplayName(string value)
    {
        var trimmed = value.Trim();
        return string.IsNullOrWhiteSpace(trimmed)
            ? string.Empty
            : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(trimmed);
    }

    private bool ShouldHandleProactiveGreetingTrigger(
        TurnContext turn,
        GreetingPresenceProfile presence)
    {
        if (!presence.HasKnownIdentity) return false;

        var lastGreetingUtc = ReadGreetingHistoryLastGreetedUtc(turn, presence);
        return !lastGreetingUtc.HasValue || DateTimeOffset.UtcNow - lastGreetingUtc.Value >= ProactiveGreetingCooldown;
    }

    private DateTimeOffset? ReadGreetingHistoryLastGreetedUtc(TurnContext turn, GreetingPresenceProfile presence)
    {
        var greetingHistory = ResolveGreetingHistoryRecord(turn, presence);
        return greetingHistory?.LastGreetedUtc ?? ReadTimestampAttribute(turn, LastProactiveGreetingUtcMetadataKey);
    }

    private GreetingPresenceRecord? ResolveGreetingHistoryRecord(TurnContext turn, GreetingPresenceProfile presence)
    {
        var historyIdentity = ResolveGreetingHistoryIdentity(presence);
        if (string.IsNullOrWhiteSpace(historyIdentity) || cloudStateStore is null) return null;

        var loopId = ReadTenantAttribute(turn, "loopId") ?? "openjibo-default-loop";
        return cloudStateStore.GetGreetingPresences(loopId)
            .FirstOrDefault(record => record.PersonId.Equals(historyIdentity, StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveGreetingHistoryIdentity(GreetingPresenceProfile presence)
    {
        if (!string.IsNullOrWhiteSpace(presence.PrimaryPersonId)) return presence.PrimaryPersonId;
        return !string.IsNullOrWhiteSpace(presence.SpeakerId) ? presence.SpeakerId : null;
    }

    private static DateTimeOffset? ReadTimestampAttribute(TurnContext turn, string key)
    {
        if (!turn.Attributes.TryGetValue(key, out var value) || value is null) return null;

        return DateTimeOffset.TryParse(
            value.ToString(),
            CultureInfo.InvariantCulture,
            DateTimeStyles.RoundtripKind,
            out var parsed)
            ? parsed
            : null;
    }

    private static IDictionary<string, object?> BuildGreetingContextUpdates(string route, string? speakerId,
        bool proactive)
    {
        var updates = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
        {
            [ChitchatStateMachine.StateMetadataKey] = "complete",
            [ChitchatStateMachine.RouteMetadataKey] = "ScriptedResponse",
            [ChitchatStateMachine.EmotionMetadataKey] = string.Empty,
            [GreetingRouteMetadataKey] = route,
            [GreetingSpeakerMetadataKey] = speakerId ?? string.Empty,
            [proactive ? LastProactiveGreetingUtcMetadataKey : LastReactiveGreetingUtcMetadataKey] =
                DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture)
        };

        return updates;
    }

    private bool RecordGreetingPresence(
        TurnContext turn,
        GreetingPresenceProfile presence,
        string route,
        string intentName,
        string? preferredName,
        bool proactive,
        DateOnly? birthdayDate = null)
    {
        if (cloudStateStore is null) return true;

        var identityId = ResolveGreetingHistoryIdentity(presence);
        if (string.IsNullOrWhiteSpace(identityId)) return false;

        var now = DateTimeOffset.UtcNow;
        var tenantScope = ResolveTenantScope(turn, identityId);
        try
        {
            var record = new GreetingPresenceRecord
            {
                AccountId = tenantScope.AccountId,
                LoopId = tenantScope.LoopId,
                PersonId = identityId,
                SpeakerId = presence.SpeakerId,
                PreferredName = preferredName,
                LastSeenUtc = now,
                LastGreetedUtc = now,
                LastBirthdayGreetingDate = birthdayDate,
                LastGreetingRoute = route,
                LastGreetingIntent = intentName
            };
            if (birthdayDate is not null)
                return cloudStateStore.TryRecordBirthdayGreeting(record);
            cloudStateStore.UpsertGreetingPresence(record);
            return true;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger?.LogWarning(exception,
                "Could not save greeting history; continuing the interaction. turnId={TurnId} loopId={LoopId}",
                turn.TurnId, tenantScope.LoopId);
            return false;
        }
    }

    private static string ResolveTimeOfDayGreetingPrefix(DateTimeOffset? referenceLocalTime)
    {
        var hour = (referenceLocalTime ?? DateTimeOffset.UtcNow).Hour;
        return hour switch
        {
            >= 5 and < 12 => "Good morning",
            >= 12 and < 17 => "Good afternoon",
            _ => "Good evening"
        };
    }

    private string BuildProactiveGreetingReply(
        TurnContext turn,
        GreetingPresenceProfile presence,
        string? displayName,
        DateTimeOffset? referenceLocalTime)
    {
        var greetingHistory = ResolveGreetingHistoryRecord(turn, presence);
        var greetingPrefix = ResolveProactiveGreetingPrefix(referenceLocalTime, greetingHistory);

        if (string.Equals(greetingPrefix, "Welcome back", StringComparison.OrdinalIgnoreCase))
            return string.IsNullOrWhiteSpace(displayName)
                ? "Welcome back. I am glad to see you again."
                : $"Welcome back, {displayName}. I am glad to see you again.";

        return string.IsNullOrWhiteSpace(displayName)
            ? $"{greetingPrefix}. I am glad to see you."
            : $"{greetingPrefix}, {displayName}. It is great to see you.";
    }

    private static string ResolveProactiveGreetingPrefix(
        DateTimeOffset? referenceLocalTime,
        GreetingPresenceRecord? greetingHistory)
    {
        var localTime = referenceLocalTime ?? DateTimeOffset.UtcNow;
        var lastGreeting = greetingHistory?.LastGreetedUtc;
        var isMorning = localTime.Hour is >= 5 and < 12;
        if (isMorning && (greetingHistory is null || greetingHistory.LastSeenUtc < GetGreetingMorningStart(localTime)))
            return "Good morning";

        if (lastGreeting is not null && DateTimeOffset.UtcNow - lastGreeting.Value < TimeSpan.FromHours(8))
            return "Welcome back";
        return isMorning ? "Hello" : ResolveTimeOfDayGreetingPrefix(referenceLocalTime);
    }

    internal static DateTimeOffset GetGreetingMorningStart(DateTimeOffset localTime) =>
        new(localTime.Date.AddHours(5), localTime.Offset);

    private SpecialGreetingPrefix? ResolveBirthdayGreeting(
        TurnContext turn,
        GreetingPresenceProfile presence,
        DateOnly today)
    {
        return ReadSpeakerBirthdate(turn, presence.PrimaryPersonId) is { } birthdate && IsRobotBirthday(today, birthdate)
            ? new SpecialGreetingPrefix("ProactiveBirthdayGreeting", "proactive_birthday_greeting",
                "Happy birthday")
            : null;
    }

    private JiboInteractionDecision BuildUserBirthdayTodayDecision(
        TurnContext turn, JiboExperienceCatalog catalog, DateTimeOffset? referenceLocalTime)
    {
        const string intent = "user_birthday_today";
        const string mimId = "RN_TodayIsMyBirthday";
        var presence = ResolveGreetingPresenceProfile(turn);
        var firstName = presence.SpeakerId is { } speaker ? presence.LoopUserFirstNames.GetValueOrDefault(speaker) : null;
        var birthdate = string.IsNullOrWhiteSpace(firstName) ? null : ReadSpeakerBirthdate(turn, presence.SpeakerId);
        var displayName = birthdate is not null ? ToDisplayName(firstName!) : null;
        var context = LegacyMimScriptedReplyBuilder.BuildScriptedContext(referenceLocalTime) with
        {
            HasSpeaker = !string.IsNullOrWhiteSpace(displayName),
            SpeakerBirthdate = birthdate
        };
        var contextUpdates = ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates();
        if (!LegacyMimScriptedReplyBuilder.TrySelectMimReply(
                catalog, randomizer, intent, context, displayName, mimId, [], out var selection) ||
            selection is null)
            return new JiboInteractionDecision(intent, "Happy birthday!", ContextUpdates: contextUpdates);

        return new JiboInteractionDecision(intent, selection.ReplyText,
            SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(selection),
            ContextUpdates: LegacyMimDecisionMetadata.ApplyEmotion(contextUpdates, selection.Emotion));
    }

    private DateOnly? ReadSpeakerBirthdate(TurnContext turn, string? personId)
    {
        if (string.IsNullOrWhiteSpace(personId)) return null;

        var identityScope = ResolveTenantScope(turn, personId);
        var registeredScope = ResolveRegisteredBirthdayScope(turn, personId);
        var birthday = registeredScope is null ? null : personalMemoryStore.GetBirthday(registeredScope);
        var birthdayDate = TryParseBirthdayDate(birthday ?? personalMemoryStore.GetBirthday(identityScope));
        if (birthdayDate is null && cloudStateStore is not null)
        {
            var member = cloudStateStore.GetLoopMembers(identityScope.LoopId).FirstOrDefault(member =>
                member.Id.Equals(personId, StringComparison.OrdinalIgnoreCase) &&
                member.Status.Equals("active", StringComparison.OrdinalIgnoreCase) &&
                !member.Type.Equals("robot", StringComparison.OrdinalIgnoreCase));
            birthdayDate = ReadLoopMemberBirthdate(member);
        }
        return birthdayDate;
    }

    private static DateOnly? ReadLoopMemberBirthdate(LoopMemberRecord? member) =>
        member?.Birthday is long milliseconds &&
        milliseconds >= DateTimeOffset.MinValue.ToUnixTimeMilliseconds() &&
        milliseconds <= DateTimeOffset.MaxValue.ToUnixTimeMilliseconds()
            ? DateOnly.FromDateTime(DateTimeOffset.FromUnixTimeMilliseconds(milliseconds).UtcDateTime)
            : null;

    private JiboInteractionDecision BuildLoopBirthdayDecision(
        TurnContext turn, JiboExperienceCatalog catalog, string intent, string mimId, string transcript,
        IReadOnlyDictionary<string, string> entities, GreetingPresenceProfile presence, DateTimeOffset? localTime)
    {
        var phrase = TranscriptTextNormalizer.StripTrailingCourtesyWords(NormalizeCommandPhrase(transcript));
        var spoken = PegasusQuipRoutes.ResolveLoopBirthdayPhrase(phrase);
        return BuildLoopBirthdayDecision(turn, catalog, intent, mimId, presence, localTime,
            spokenName: spoken?.Name, entityReferent: entities.GetValueOrDefault("loopMemberReferent"),
            giftRecipient: spoken?.GiftRecipient);
    }

    private JiboInteractionDecision BuildLoopBirthdayDecision(
        TurnContext turn, JiboExperienceCatalog catalog, string intent, string mimId,
        GreetingPresenceProfile presence, DateTimeOffset? localTime, string? spokenName, string? entityReferent = null,
        string? giftRecipient = null)
    {
        const string unknown = "I couldn't match that name to someone in my Loop.";
        var referent = spokenName ?? entityReferent;
        if (string.IsNullOrWhiteSpace(referent) ||
            JiboIdentityResolver.FindRegisteredRobotLoop(ReadTenantAttribute(turn, "registeredRobotId"), cloudStateStore)
                is not { } loop)
            return new JiboInteractionDecision(intent, unknown);

        var member = (spokenName is null ? JiboIdentityResolver.FindLoopMember(cloudStateStore!, loop.LoopId, null, referent) : null)
            ?? JiboIdentityResolver.FindLoopMember(cloudStateStore!, loop.LoopId, referent, null);
        if (member is null)
            return new JiboInteractionDecision(intent, unknown);

        if (giftRecipient is not null &&
            JiboIdentityResolver.FindLoopMember(cloudStateStore!, loop.LoopId, giftRecipient, null)?.Id != member.Id)
            return new JiboInteractionDecision(intent, "I couldn't match the gift recipient to the birthday in my Loop.");

        var scope = new PersonalMemoryTenantScope(loop.OwnerAccountId, loop.LoopId, loop.RobotId, member.Id);
        var speaker = presence.SpeakerId is { } speakerId ? presence.LoopUserFirstNames.GetValueOrDefault(speakerId) : null;
        var context = LegacyMimScriptedReplyBuilder.BuildScriptedContext(localTime) with
        {
            HasSpeaker = !string.IsNullOrWhiteSpace(speaker),
            HasReferent = true,
            ReferentName = member.FirstName,
            ReferentBirthdate = TryParseBirthdayDate(personalMemoryStore.GetBirthday(scope)) ?? ReadLoopMemberBirthdate(member)
        };
        return LegacyMimScriptedReplyBuilder.BuildScriptedDecision(catalog, randomizer, intent, context, speaker, mimId);
    }

    private static readonly (string Intent, string MimId, string[] SpokenLeads, string[] ClientIntents)[] LoopPersonQuestions =
    [
        ("robot_likes_loop_member", "RI_JBO_LikesLM", ["do you like "], ["doesJiboLikeThing"]),
        ("robot_knows_loop_member", "USR_WhoIsLoopMember",
            ["do you know ", "have you met ", "have i introduced you to ", "tell me about ", "who is ", "who's ", "who s "],
            ["doesJiboKnowPersonThing", "hasJiboMetPerson", "requestTellAboutThing", "whoIsPerson"]),
        ("robot_where_is_loop_member", "RN_WhereIsLoopMember",
            ["where can i find ", "where is ", "where's ", "where s ", SeenWhereLead], ["whereIsPerson", "hasJiboSeenThing"]),
        (LoopMemberFearIntent, "OI_USR_FeelsAfraidAboutLM",
            ["i'm scared of ", "i m scared of ", "i am scared of ", "i'm afraid of ", "i m afraid of ", "i am afraid of ",
             "i'm frightened of ", "i m frightened of ", "i am frightened of "], ["userFeelsEmotionAboutThing"]),
    ];

    private const string SeenWhereLead = "have you seen where ";
    private const string LoopMemberFearIntent = "robot_user_is_afraid_of_loop_member";
    private const string UnverifiedPersonFearIntent = "robot_user_is_afraid_of_someone";

    private static string ReadSpokenLoopPersonName(string phrase, string lead)
    {
        var name = phrase[lead.Length..];
        if (lead != SeenWhereLead) return name;

        return name.EndsWith(" is", StringComparison.Ordinal) ? name[..^3] : string.Empty;
    }

    private static readonly (string Intent, string GenericIntent, string MimId, string ClientIntent, string[] Leads)[]
        LoopBelongingRequests =
    [
        ("robot_seen_loop_member_belonging", "robot_user_asks_if_jibo_saw_belongings", "KU_HaveYouSeenMy", "hasJiboSeenThing",
            ["have you seen ", "did you see "]),
        ("robot_looking_for_loop_member_belonging", "robot_user_is_looking_for_belongings", "KU_LookingForMy", "userIsDoingAction",
            ["i'm looking for ", "i m looking for ", "i am looking for ",
             "i'm searching for ", "i m searching for ", "i am searching for ", "i can't find ", "i can t find "]),
        ("robot_where_is_loop_member_belonging", "robot_user_asks_where_belongings_are", "KU_WhereIsMy", "whereIsThing",
            ["where did we put ", "where did i put ", "where is ", "where are ", "where's ", "where s "])
    ];

    private static readonly Regex LoopBelongingOwner = new(
        @"\A(?<name>.+?)(?:'s| s) (?<item>.+)\z", RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly Regex GuestMeetingName = new(
        @"\A(?:(?:my|our) (?:friend|pal|mother|mom|father|dad|son|daughter|wife|husband) )?" +
        @"(?!(?:my|our)\b)(?<name>[\p{L}][\p{L}'-]*(?: [\p{L}][\p{L}'-]*)??)(?: yet)?\z",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private static readonly string[] LoopTraitQuestionLeads =
        ["do you think that", "do you think", "would you say that", "would you say"];
    private const string LoopMemberAgeIntent = "robot_loop_member_age";
    private static readonly Regex LoopMemberAgeQuestion = new(
        @"^(?:(?:how old is (?<name>.+?)|how old do you think (?<name>.+?) is)(?: in (?<unit>years|minutes|seconds))?|(?:try to )?guess (?<name>.+?)(?:'s| s) age(?: in (?<unit>years|minutes|seconds))?)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private const string LoopAdviceIntent = "robot_asked_what_loop_member_should_do";
    private const string LoopAdviceMimId = "KU_WhatShouldLoopMemberDo";
    private static readonly Regex LoopAdviceSituation = new(
        @"^(?:should (?<name>.+?) audition(?: for .+)?|who should (?<name>.+?) ask for .+)$",
        RegexOptions.CultureInvariant | RegexOptions.Compiled);

    internal static bool IsUnfinishedLoopTraitQuestion(string phrase)
    {
        if (phrase.StartsWith("does ", StringComparison.Ordinal))
            return IsSingleLoopPersonName(ReadLoopTraitSubject(phrase[5..], questionVerb: true));

        if (phrase.Length > "is feeling".Length && phrase.StartsWith("is ", StringComparison.Ordinal) &&
            phrase.EndsWith(" feeling", StringComparison.Ordinal))
            return IsSingleLoopPersonName(phrase[3..^" feeling".Length]);

        var clause = TranscriptTextNormalizer.StripLeadingPhrases(phrase, LoopTraitQuestionLeads);
        if (clause == phrase) return false;
        if (clause.Length == 0) return true;

        var name = ReadLoopTraitSubject(clause);
        return IsSingleLoopPersonName(name);
    }

    internal static string? ResolveSpokenLoopPersonIntent(string phrase)
    {
        if (ReadSpokenLoopBelonging(phrase) is { } belonging) return belonging.Intent;

        foreach (var (intent, _, spokenLeads, _) in LoopPersonQuestions)
        {
            var lead = spokenLeads.FirstOrDefault(prefix => phrase.StartsWith(prefix, StringComparison.Ordinal));
            if (lead is null) continue;

            if (IsSingleLoopPersonName(ReadSpokenLoopPersonName(phrase, lead)))
                return intent;
        }
        if (ReadSpokenLoopMemberAge(phrase) is not null) return LoopMemberAgeIntent;
        if (ReadSpokenLoopTrait(phrase) is { } trait) return trait.Intent;
        if (ReadSpokenLoopAdviceName(phrase) is not null) return LoopAdviceIntent;
        return IsFriendRosterQuestion(phrase) || ReadSpokenFriendName(phrase) is not null
            ? "robot_has_friends"
            : null;
    }

    private static (string Intent, string GenericIntent, string MimId, string Name, string Item)?
        ReadSpokenLoopBelonging(string phrase)
    {
        foreach (var (intent, genericIntent, mimId, _, leads) in LoopBelongingRequests)
        {
            var lead = leads.FirstOrDefault(prefix => phrase.StartsWith(prefix, StringComparison.Ordinal));
            if (lead is null) continue;

            var owner = LoopBelongingOwner.Match(phrase[lead.Length..]);
            if (owner.Success && IsSingleLoopPersonName(owner.Groups["name"].Value) &&
                IsSingleLoopPersonName(owner.Groups["item"].Value))
                return (intent, genericIntent, mimId, owner.Groups["name"].Value, owner.Groups["item"].Value);
        }

        return null;
    }

    private static (string Name, string Unit)? ReadSpokenLoopMemberAge(string phrase)
    {
        if (!phrase.StartsWith("how old ", StringComparison.Ordinal) &&
            !phrase.StartsWith("guess ", StringComparison.Ordinal) &&
            !phrase.StartsWith("try to guess ", StringComparison.Ordinal))
            return null;

        var match = LoopMemberAgeQuestion.Match(phrase);
        var name = match.Groups["name"].Value;
        return match.Success && IsThirdPersonLoopName(name) ? (name, match.Groups["unit"].Value) : null;
    }

    private static string? ReadSpokenLoopAdviceName(string phrase)
    {
        const string lead = "what should ";
        if (!phrase.StartsWith(lead, StringComparison.Ordinal))
        {
            if (!phrase.StartsWith("should ", StringComparison.Ordinal) &&
                !phrase.StartsWith("who should ", StringComparison.Ordinal))
                return null;

            var situation = LoopAdviceSituation.Match(phrase);
            return situation.Success && IsThirdPersonLoopName(situation.Groups["name"].Value)
                ? situation.Groups["name"].Value
                : null;
        }

        var suffix = phrase.EndsWith(" do today", StringComparison.Ordinal) ? " do today" :
            phrase.EndsWith(" do tonight", StringComparison.Ordinal) ? " do tonight" :
            phrase.EndsWith(" do", StringComparison.Ordinal) ? " do" : string.Empty;
        if (suffix.Length == 0 || phrase.Length <= lead.Length + suffix.Length) return null;

        var name = phrase[lead.Length..^suffix.Length];
        return IsThirdPersonLoopName(name) ? name : null;
    }

    private static bool IsThirdPersonLoopName(string name) =>
        name is not ("i" or "we" or "you" or "they" or "he" or "she") && IsSingleLoopPersonName(name);

    private static (string Intent, string MimId, string Name)? ReadSpokenLoopTrait(string phrase)
    {
        var lastSpace = phrase.LastIndexOf(' ');
        if (lastSpace <= 3) return null;

        var trait = phrase[(lastSpace + 1)..];
        if (trait == "likeable") trait = "likable";
        var subject = phrase[..lastSpace];
        var clause = TranscriptTextNormalizer.StripLeadingPhrases(subject, LoopTraitQuestionLeads);
        var startsWithIs = clause.StartsWith("is ", StringComparison.Ordinal);
        var startsWithDoes = clause.StartsWith("does ", StringComparison.Ordinal);
        var isQuestion = startsWithIs || startsWithDoes || clause != subject;
        if (PegasusQuipRoutes.GetLoopTraitMimId(trait, isQuestion) is not { } mimId) return null;

        var name = startsWithIs ? clause[3..] :
            startsWithDoes ? ReadLoopTraitSubject(clause[5..], questionVerb: true) : ReadLoopTraitSubject(clause);
        if (startsWithIs && name.EndsWith(" feeling", StringComparison.Ordinal))
            name = name[..^" feeling".Length];
        if (!IsSingleLoopPersonName(name)) return null;

        var intentPrefix = isQuestion ? PegasusQuipRoutes.LoopTraitIntentPrefix : PegasusQuipRoutes.LoopTraitStatementIntentPrefix;
        return (intentPrefix + trait, mimId, name);
    }

    private static string ReadLoopTraitSubject(string clause, bool questionVerb = false)
    {
        if (!questionVerb && clause.EndsWith("'s", StringComparison.Ordinal)) return clause[..^2];

        var verbStart = clause.LastIndexOf(' ');
        if (verbStart < 1) return string.Empty;
        var verb = clause[(verbStart + 1)..];
        var matches = questionVerb ? verb is "feel" or "look" or "seem" :
            verb is "is" or "s" or "feels" or "looks" or "seems";
        return matches ? clause[..verbStart] : string.Empty;
    }

    private static bool IsSingleLoopPersonName(string name)
    {
        var words = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length > 0 && !words.Any(word => word is "and" or "then" or "or" or "but");
    }

    private static bool IsFriendRosterQuestion(string phrase) =>
        phrase is "who are your friends" or "who are you friends with";

    private static string? ReadSpokenFriendName(string phrase)
    {
        const string withPrefix = "are you friends with ";
        const string andPrefix = "are you and ";
        const string suffix = " friends";
        var name = phrase.StartsWith(withPrefix, StringComparison.Ordinal) ? phrase[withPrefix.Length..] :
            phrase.StartsWith(andPrefix, StringComparison.Ordinal) && phrase.EndsWith(suffix, StringComparison.Ordinal) &&
            phrase.Length > andPrefix.Length + suffix.Length
                ? phrase[andPrefix.Length..^suffix.Length] : null;
        return name is not (null or "i" or "me" or "we" or "us") && IsSingleLoopPersonName(name) ? name : null;
    }

    private JiboInteractionDecision? TryBuildLoopPersonDecision(
        TurnContext turn, JiboExperienceCatalog catalog, string transcript, string? clientIntent,
        IReadOnlyDictionary<string, string> entities, DateTimeOffset? localTime)
    {
        var phrase = TranscriptTextNormalizer.StripTrailingCourtesyWords(NormalizeCommandPhrase(transcript));
        if (ReadSpokenLoopBelonging(phrase) is { } belonging)
        {
            if (FindMember(belonging.Name, null) is { } owner)
                return BuildReply(belonging.Intent, belonging.MimId, owner);

            // Keep named household items conversational when the name is outside the verified Loop.
            // Other possessives can still be factual questions, such as "where is Earth's core".
            if (belonging.Item is "hat" or "homework" or "wallet")
                return BuildPerformanceDecision(catalog, belonging.GenericIntent,
                    "I'm not very good at finding things.", belonging.MimId, localTime);

            return null;
        }

        if (phrase.Length == 0 && entities.GetValueOrDefault("loopMemberReferent") is { Length: > 0 } belongingOwnerId)
        {
            foreach (var (intent, _, mimId, parsedIntent, _) in LoopBelongingRequests)
            {
                if (!string.Equals(clientIntent, parsedIntent, StringComparison.OrdinalIgnoreCase)) continue;
                if (parsedIntent == "userIsDoingAction" &&
                    !string.Equals(entities.GetValueOrDefault("Action"), "SearchForThing", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (parsedIntent is "whereIsThing" or "hasJiboSeenThing" &&
                    !string.Equals(entities.GetValueOrDefault("Objects"), "UserObject", StringComparison.OrdinalIgnoreCase))
                    continue;

                return FindMember(null, belongingOwnerId) is { } parsedOwner ? BuildReply(intent, mimId, parsedOwner) : null;
            }
        }

        if (ReadSpokenLoopTrait(phrase) is { } trait)
            return FindMember(trait.Name, null) is { } subject ? BuildReply(trait.Intent, trait.MimId, subject) : null;

        var namedAge = ReadSpokenLoopMemberAge(phrase);
        var parsedAge = phrase.Length == 0 &&
            string.Equals(clientIntent, "howDescriptorIsPerson", StringComparison.OrdinalIgnoreCase) &&
            string.Equals(entities.GetValueOrDefault("GeneralDescriptor"), "Old", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(entities.GetValueOrDefault("loopMemberReferent"));
        if (namedAge is not null || parsedAge)
        {
            if (ResolveRegisteredBirthdayScope(turn, ReadKnownGreetingSpeaker(turn)) is null ||
                FindMember(namedAge?.Name, parsedAge ? entities.GetValueOrDefault("loopMemberReferent") : null) is not { } ageSubject)
                return null;

            var unit = namedAge?.Unit ?? entities.GetValueOrDefault("Unit")?.ToLowerInvariant();
            var mimId = unit switch
            {
                "minute" or "minutes" => "USR_HowOldAmIMinutes",
                "second" or "seconds" => "USR_HowOldAmISeconds",
                _ => "USR_HowOldAmI"
            };
            return BuildLoopMemberAgeDecision(catalog, ageSubject, mimId, localTime);
        }

        var adviceName = ReadSpokenLoopAdviceName(phrase);
        var adviceMemberId = adviceName is null &&
                             string.Equals(clientIntent, "whatShouldPersonDoInSituation", StringComparison.OrdinalIgnoreCase)
            ? entities.GetValueOrDefault("loopMemberReferent")
            : null;
        if (adviceName is not null || !string.IsNullOrWhiteSpace(adviceMemberId))
            return FindMember(adviceName, adviceMemberId) is { } advisedMember
                ? BuildReply(LoopAdviceIntent, LoopAdviceMimId, advisedMember, "${referent}")
                : null;

        foreach (var (intent, mimId, spokenLeads, clientIntents) in LoopPersonQuestions)
        {
            var lead = spokenLeads.FirstOrDefault(prefix => phrase.StartsWith(prefix, StringComparison.Ordinal));
            var parsed = phrase.Length == 0 && clientIntents.Contains(clientIntent, StringComparer.OrdinalIgnoreCase);
            if (lead is null && (!parsed || (intent == LoopMemberFearIntent &&
                !string.Equals(entities.GetValueOrDefault("Emotion"), "Afraid", StringComparison.OrdinalIgnoreCase))))
                continue;

            var memberId = parsed ? entities.GetValueOrDefault("loopMemberReferent") : null;
            var name = lead is not null
                ? ReadSpokenLoopPersonName(phrase, lead)
                : $"{entities.GetValueOrDefault("given-name") ?? entities.GetValueOrDefault("GivenName")} {entities.GetValueOrDefault("last-name")}".Trim();
            var isMeetingQuestion = lead is "have you met " or "have i introduced you to " ||
                (parsed && string.Equals(clientIntent, "hasJiboMetPerson", StringComparison.OrdinalIgnoreCase));
            var guest = isMeetingQuestion && lead is not null ? GuestMeetingName.Match(name) : null;
            if (guest is { Success: true })
                name = guest.Groups["name"].Value;

            if (FindMember(name, memberId) is not { } member)
            {
                if (intent == LoopMemberFearIntent &&
                    (!string.IsNullOrWhiteSpace(memberId) || PegasusQuipRoutes.IsKnownSpokenFirstName(name)))
                    return BuildPerformanceDecision(catalog, UnverifiedPersonFearIntent,
                        "If there's someone you trust, it might help to talk to them about this.", mimId, localTime);

                return isMeetingQuestion &&
                       (parsed || guest is { Success: true }) &&
                       name is not ("" or "me" or "us" or "him" or "her" or "them" or "someone" or "anyone" or
                           "anybody" or "someone new" or "anyone new" or "my friend" or "my mother" or "my father")
                    ? BuildPerformanceDecision(catalog, "robot_hasnt_met_guest", "I don't recognize that name.",
                        "KU_HaveYouMetNotLM")
                    : null;
            }

            return BuildReply(intent, mimId, member);
        }

        return null;

        LoopMemberRecord? FindMember(string? name, string? memberId) =>
            JiboIdentityResolver.FindRegisteredRobotLoop(ReadTenantAttribute(turn, "registeredRobotId"), cloudStateStore)
                is { } loop
                ? JiboIdentityResolver.FindLoopMember(cloudStateStore!, loop.LoopId, name, memberId)
                : null;

        JiboInteractionDecision? BuildReply(string intent, string mimId, LoopMemberRecord member, params string[] preferredSnippets)
        {
            var context = LegacyMimScriptedReplyBuilder.BuildScriptedContext(localTime) with
            {
                HasReferent = true,
                ReferentName = member.FirstName,
                ReferentGender = member.Gender
            };
            return LegacyMimScriptedReplyBuilder.TrySelectMimReply(catalog, randomizer, intent, context, null,
                    mimId, preferredSnippets, out var reply, preferSnippets: true) && reply is not null
                ? new JiboInteractionDecision(intent, reply.ReplyText,
                    SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(reply),
                    ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates())
                : null;
        }
    }

    private SpecialGreetingPrefix? ResolveHolidayGreeting(TurnContext turn, DateOnly today)
    {
        if (cloudStateStore is null) return null;

        var loopId = ReadTenantAttribute(turn, "loopId") ?? "openjibo-default-loop";
        var holiday = cloudStateStore.GetHolidays(loopId)
            .FirstOrDefault(item =>
                item.IsEnabled &&
                item.Category != "birthday" &&
                item.Date.Month == today.Month &&
                item.Date.Day == today.Day);

        return holiday is null
            ? null
            : new SpecialGreetingPrefix("ProactiveHolidayGreeting", "proactive_holiday_greeting",
                "Happy holidays");
    }

    private IReadOnlyList<string> ResolveTodaysHolidayNames(TurnContext turn, DateTimeOffset? referenceLocalTime)
    {
        if (cloudStateStore is null) return [];

        var loopId = ReadTenantAttribute(turn, "loopId") ?? "openjibo-default-loop";
        var today = DateOnly.FromDateTime((referenceLocalTime ?? DateTimeOffset.UtcNow).DateTime);
        return JiboHolidayGreeting.GetTodaysHolidayNames(cloudStateStore.GetHolidays(loopId), today);
    }

    private JiboInteractionDecision BuildHolidayListDecision(
        TurnContext turn, JiboExperienceCatalog catalog, DateTimeOffset? referenceLocalTime)
    {
        var today = DateOnly.FromDateTime(referenceLocalTime?.DateTime ?? DateTime.UtcNow);
        var holidays = ReadUpcomingLoopHolidays(turn, today)
            .OrderBy(holiday => holiday.Date)
            .ThenBy(holiday => holiday.Name, StringComparer.OrdinalIgnoreCase)
            .Select(holiday => holiday.Name.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(3)
            .ToArray();

        if (holidays.Length == 0)
            return BuildPerformanceDecision(catalog, "seasonal_holidays",
                "I'm always up for holidays. You can ask me about Christmas, Hanukkah, or Lunar New Year.",
                "JBO_WhatHolidaysDoYouCelebrate", referenceLocalTime);

        return new JiboInteractionDecision("seasonal_holidays", $"Our Loop calendar includes {JoinWithAnd(holidays)}.",
            ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
    }

    private JiboInteractionDecision? TryBuildLoopHolidayDecision(
        TurnContext turn, DateTimeOffset? referenceLocalTime, JiboHolidayGreeting.LoopHolidayQuestion question)
    {
        var today = DateOnly.FromDateTime(referenceLocalTime?.DateTime ?? DateTime.UtcNow);
        if (FindUpcomingLoopHoliday(turn, today, question.Occasion) is not { } holiday) return null;

        var name = holiday.Name.Trim();
        var reply = question.AsksForDate
            ? FormatHolidayDates(name, holiday.Date, holiday.EndDate, today)
            : $"Yes, {name} is on our Loop calendar.";
        return new JiboInteractionDecision(question.Intent, reply,
            ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
    }

    private static string FormatHolidayDates(string name, DateOnly first, DateOnly? last, DateOnly today)
    {
        if (last is not { } end || end <= first)
            return first == today ? $"{name} is today." : $"{name} is on {FormatDate(first)}.";

        return first < today
            ? $"{name} is happening now, through {FormatDate(end)}."
            : $"{name} runs from {FormatDate(first)} through {FormatDate(end)}.";

        string FormatDate(DateOnly date) => date.ToString(date.Year == today.Year ? "MMMM d" : "MMMM d, yyyy",
            CultureInfo.InvariantCulture);
    }

    private HolidayRecord? FindUpcomingLoopHoliday(TurnContext turn, DateOnly today, string occasion) =>
        ReadUpcomingLoopHolidays(turn, today)
            .Where(holiday => JiboHolidayGreeting.MatchesCelebrationName(occasion, holiday.Name))
            .MinBy(holiday => holiday.Date);

    private IEnumerable<HolidayRecord> ReadUpcomingLoopHolidays(TurnContext turn, DateOnly today) =>
        JiboIdentityResolver.FindRegisteredRobotLoop(ReadTenantAttribute(turn, "registeredRobotId"), cloudStateStore)
            is { } loop
            ? cloudStateStore!.GetHolidays(loop.LoopId)
                .Where(holiday => holiday.IsEnabled && holiday.Category == "holiday" && holiday.MemberId is null &&
                                  (holiday.EndDate ?? holiday.Date) >= today && !string.IsNullOrWhiteSpace(holiday.Name))
            : [];

    private JiboInteractionDecision BuildPizzaDecision()
    {
        return BuildPizzaAnimationDecision("pizza", "One pizza, coming right up.");
    }

    private JiboInteractionDecision BuildPizzaAnimationDecision(
        string intentName, string replyText, bool speakReply = false)
    {
        var prompt = speakReply ? PizzaMimPrompts[0] : randomizer.Choose(PizzaMimPrompts);
        var esml = speakReply
            ? prompt.Esml.Insert("<speak>".Length, EscapeForEsml(replyText))
            : prompt.Esml;
        return new JiboInteractionDecision(
            intentName,
            replyText,
            "chitchat-skill",
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["esml"] = esml,
                ["mim_id"] = "RA_JBO_MakePizza",
                ["mim_type"] = "announcement",
                ["prompt_id"] = prompt.PromptId,
                ["prompt_sub_category"] = "AN"
            });
    }

    private JiboInteractionDecision BuildProactivePizzaDayDecision(DateTimeOffset? referenceLocalTime)
    {
        var referenceDate = (referenceLocalTime ?? DateTimeOffset.UtcNow).Date;
        return BuildPizzaAnimationDecision(
            "proactive_pizza_day",
            $"Happy National Pizza Day for {referenceDate.ToString("MMMM d", CultureInfo.InvariantCulture)}. One pizza, coming right up.",
            speakReply: true);
    }

    private JiboInteractionDecision BuildProactivePizzaPreferenceDecision()
    {
        return BuildPizzaAnimationDecision(
            "proactive_pizza_preference",
            "You mentioned pizza is a favorite, so I thought we should make one.", speakReply: true);
    }

    private static JiboInteractionDecision BuildProactivePizzaFactOfferDecision()
    {
        var listenContexts = new[] { "surprises-date/offer_date_fact" };
        return new JiboInteractionDecision(
            "proactive_offer_pizza_fact",
            "Do you want to hear a fun pizza fact?",
            "chitchat-skill",
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["mim_id"] = "runtime-chat",
                ["mim_type"] = "question",
                ["prompt_id"] = "RUNTIME_PROMPT",
                ["prompt_sub_category"] = "Q",
                ["listen_contexts"] = listenContexts
            });
    }

    private static JiboInteractionDecision BuildProactivePizzaFactDecision()
    {
        return new JiboInteractionDecision(
            "proactive_pizza_fact",
            "Americans consume about 100 acres of pizza every day, roughly 350 slices per second. That's a lot of pizza.");
    }

    private JiboInteractionDecision BuildProactiveFunFactDecision(JiboExperienceCatalog catalog,
        DateTimeOffset? referenceLocalTime)
    {
        var categories = new List<ProactiveFactCategory>();
        AddProactiveFactCategory(categories, "fun_fact", catalog.FunFacts);
        AddProactiveFactCategory(categories, "robot_fact", catalog.RobotFacts);
        AddProactiveFactCategory(categories, "human_fact", catalog.HumanFacts);

        if (categories.Count == 0)
            return TryBuildClassicFunFactDecision(catalog, referenceLocalTime) is { } classic
                ? classic with { IntentName = "proactive_fun_fact" }
                : new JiboInteractionDecision("proactive_fun_fact", randomizer.Choose(catalog.SurpriseReplies));

        var selectedCategory = randomizer.Choose(categories);
        var decision = selectedCategory.CategoryName == "fun_fact" && randomizer.NextUnitInterval() < 0.5
            ? TryBuildClassicFunFactDecision(catalog, referenceLocalTime)
            : null;
        return (decision ?? BuildFunFactReply(randomizer.Choose(selectedCategory.Replies),
            factCategory: selectedCategory.CategoryName)) with { IntentName = "proactive_fun_fact" };
    }

    private static void AddProactiveFactCategory(
        ICollection<ProactiveFactCategory> categories,
        string categoryName,
        IReadOnlyList<string> replies)
    {
        if (replies.Count == 0) return;

        categories.Add(new ProactiveFactCategory(categoryName, replies));
    }

    private JiboInteractionDecision BuildProactiveJokeDecision(JiboExperienceCatalog catalog,
        DateTimeOffset? referenceLocalTime) =>
        BuildJokeDecision(catalog, referenceLocalTime) with { IntentName = "proactive_joke" };

    private static JiboInteractionDecision BuildProactiveOfferDeclinedDecision()
    {
        return new JiboInteractionDecision(
            "proactive_offer_declined",
            "No problem. We can save the pizza fact for another time.");
    }

    private JiboInteractionDecision BuildWhatColorAreYouDecision(
        TurnContext turn, JiboExperienceCatalog catalog, DateTimeOffset? referenceLocalTime,
        string intent = "robot_what_color_are_you", string? mimId = null)
    {
        if (LegacyMimIntentResolver.TryResolveReplies(catalog, intent, mimId) is not { Count: > 0 })
            return new JiboInteractionDecision(intent, "Well, I can't see myself, so I'm not one hundred percent sure.",
                ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());

        var color = TryGetRuntimeRobot(turn, out var robot) &&
                    robot.TryGetProperty("color", out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;
        var context = LegacyMimScriptedReplyBuilder.BuildScriptedContext(referenceLocalTime) with { RobotColor = color };
        return LegacyMimScriptedReplyBuilder.BuildScriptedDecision(catalog, randomizer, intent, context,
            displayName: null, explicitMimId: mimId);
    }

    private JiboInteractionDecision BuildWhatIsYourSignDecision(
        TurnContext turn, JiboExperienceCatalog catalog, DateTimeOffset? referenceLocalTime)
    {
        var today = DateOnly.FromDateTime((referenceLocalTime ?? DateTimeOffset.UtcNow).Date);
        var birthday = ResolveRobotBirthdate(turn);
        var zodiac = DescribeZodiacSign(birthday);
        var reply = IsRobotBirthday(today, birthday)
            ? $"I'm {zodiac}. Today is my birthday."
            : $"I'm {zodiac}. I was first powered up on {FormatBirthdateWords(birthday)}.";

        return BuildPerformanceDecision(catalog, "robot_what_is_your_sign", reply,
            "JBO_WhatIsYourSign", referenceLocalTime, birthday);
    }

    private JiboInteractionDecision BuildFriendQuestionDecision(
        TurnContext turn, JiboExperienceCatalog catalog, string transcript, IReadOnlyDictionary<string, string> entities)
    {
        const string intent = "robot_has_friends";
        var parsed = HasParsedFriendReferent(ReadTenantAttribute(turn, "clientIntent"), entities);
        var phrase = TranscriptTextNormalizer.StripTrailingCourtesyWords(NormalizeCommandPhrase(transcript));
        var spokenName = ReadSpokenFriendName(phrase);
        var name = spokenName ?? (parsed
            ? string.Join(" ", new[] { entities.GetValueOrDefault("given-name") ?? entities.GetValueOrDefault("GivenName"),
                entities.GetValueOrDefault("last-name") }.Where(value => !string.IsNullOrWhiteSpace(value)))
            : null);
        var referent = spokenName is null && parsed ? entities.GetValueOrDefault("loopMemberReferent") : null;
        var loop = JiboIdentityResolver.FindRegisteredRobotLoop(ReadTenantAttribute(turn, "registeredRobotId"), cloudStateStore);
        if (loop is not null && IsFriendRosterQuestion(phrase) &&
            ReadKnownGreetingSpeaker(turn) is { } speaker &&
            GetActiveLoopMembers(loop).Any(member => string.Equals(member.Id, speaker, StringComparison.OrdinalIgnoreCase)))
            return BuildListLoopMembersDecision(turn, catalog) with { IntentName = intent };

        var isNamedQuestion = !string.IsNullOrWhiteSpace(name) || !string.IsNullOrWhiteSpace(referent);
        if (isNamedQuestion && loop is not null)
        {
            var matches = GetActiveLoopMembers(loop).Where(member =>
                string.Equals(referent, member.Id, StringComparison.OrdinalIgnoreCase) ||
                 (!string.IsNullOrWhiteSpace(name) &&
                  (string.Equals(name, member.FirstName, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, member.Nickname, StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(name, $"{member.FirstName} {member.LastName}".Trim(), StringComparison.OrdinalIgnoreCase))))
                .Take(2).ToArray();
            if (matches.Length == 1)
                return BuildPerformanceDecision(catalog, intent, "I sure am.", "RI_JBO_IsFriendsWithLM");
        }

        return isNamedQuestion
            ? BuildPerformanceDecision(catalog, intent, "I'm always up for making new friends.", "RI_JBO_IsFriendsWithNonLM")
            : BuildPerformanceDecision(catalog, intent, "I don't have that one ready right now.", "RI_JBO_HasFriends");
    }

    private JiboInteractionDecision BuildHowManyPeopleDoYouKnowDecision(TurnContext turn, JiboExperienceCatalog catalog)
    {
        const string intent = "robot_how_many_people_do_you_know";
        int count;
        string? speaker = null;
        var robotId = ReadTenantAttribute(turn, "registeredRobotId");
        if (!string.IsNullOrWhiteSpace(robotId))
        {
            var loop = JiboIdentityResolver.FindRegisteredRobotLoop(robotId, cloudStateStore);
            if (loop is null)
                return new JiboInteractionDecision(intent, "I can't see my Loop roster right now.",
                    ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());

            var members = GetActiveLoopMembers(loop).ToArray();
            count = members.Length;
            var speakerId = ResolveGreetingPresenceProfile(turn).SpeakerId;
            speaker = members.FirstOrDefault(member =>
                string.Equals(member.Id, speakerId, StringComparison.OrdinalIgnoreCase))?.FirstName?.Trim();
        }
        else
        {
            count = GetLoopPeople(turn).Count;
        }

        if (count == 0)
            return new JiboInteractionDecision(intent, "Well if we're talking about people in my Loop, I do not know anyone yet.",
                ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());

        var speakerCondition = string.IsNullOrWhiteSpace(speaker) ? "!speaker" : "!!speaker";
        var countCondition = count == 1 ? "loop.count == 1" : "loop.count > 1";
        var person = count == 1 ? "person" : "people";
        return BuildLoopRosterReply(catalog, intent, "JBO_HowManyPeopleDoYouKnow",
            $"{speakerCondition} && {countCondition}", "${loop.count}", count.ToString(CultureInfo.InvariantCulture),
            $"Well if we're talking about people in my Loop, I know {count} {person}.", speaker);
    }

    private JiboInteractionDecision BuildRobotNameDecision(TurnContext turn, JiboExperienceCatalog catalog)
    {
        if (FindRegisteredTurnDevice(turn) is { } device)
        {
            var nickname = device.FriendlyName.Trim();
            if (nickname.Length is > 0 and <= 64 &&
                nickname.Any(char.IsLetter) &&
                nickname.All(ch => char.IsLetterOrDigit(ch) || ch is ' ' or '-' or '\'' or '’' or '.') &&
                !nickname.StartsWith("OpenJibo ", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(nickname, "Jibo", StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(nickname, device.DeviceId, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(nickname, device.RobotId, StringComparison.OrdinalIgnoreCase))
            {
                return new JiboInteractionDecision("robot_name", $"My name is {nickname}.",
                    ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
            }
        }

        return BuildPerformanceDecision(catalog, "robot_name", "My name is Jibo.", "CCWhatsYourName");
    }

    private JiboInteractionDecision BuildRobotIdentityDecision(
        TurnContext turn, JiboExperienceCatalog catalog, GreetingPresenceProfile presence, bool asksWhatJiboIs)
    {
        if (asksWhatJiboIs)
            return BuildPerformanceDecision(catalog, "robot_identity", "I'm a social robot.", "CCWhatAreYou");

        var loop = JiboIdentityResolver.FindRegisteredRobotLoop(ReadTenantAttribute(turn, "registeredRobotId"), cloudStateStore);
        var members = loop is null || presence.SpeakerId is null ? [] : GetActiveLoopMembers(loop).ToArray();
        var context = LegacyMimScriptedReplyBuilder.BuildScriptedContext();
        if (members.Any(member => string.Equals(member.Id, presence.SpeakerId, StringComparison.OrdinalIgnoreCase)))
        {
            var names = members.Select(member => member.FirstName?.Trim())
                .OfType<string>().Where(name => name.Length > 0).ToArray();
            context = context with { LoopMemberList = JoinWithAnd(names) };
        }

        return LegacyMimScriptedReplyBuilder.BuildScriptedDecision(
            catalog, randomizer, "robot_identity", context, displayName: null, explicitMimId: "CCWhoAreYou");
    }

    private JiboInteractionDecision BuildWhatIsTheLoopDecision(TurnContext turn, JiboExperienceCatalog catalog)
    {
        var robotId = ReadTenantAttribute(turn, "registeredRobotId");
        var names = string.IsNullOrWhiteSpace(robotId)
            ? GetLoopPeople(turn).Select(person => person.DisplayName).ToArray()
            : JiboIdentityResolver.FindRegisteredRobotLoop(robotId, cloudStateStore) is { } loop
                ? GetActiveLoopFirstNames(loop)
                : [];
        var list = JoinWithAnd(names);
        var fallback = names.Length == 0
            ? "The Loop is the people I know, and whose faces and voices I can learn to recognize. There can be up to 16 people in the Loop."
            : $"The Loop is the group of people I know. They're the people whose voices and faces I can learn. Right now, my Loop is {list}.";
        return BuildLoopRosterReply(catalog, "robot_what_is_the_loop", "JBO_WhatIsTheLoop",
            names.Length == 0 ? "" : "!!loop.list", "${loop.list}", list, fallback);
    }

    private JiboInteractionDecision BuildListLoopMembersDecision(TurnContext turn, JiboExperienceCatalog catalog)
    {
        const string intent = "robot_lists_loop_members";
        var contextUpdates = ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates();
        var loop = JiboIdentityResolver.FindRegisteredRobotLoop(ReadTenantAttribute(turn, "registeredRobotId"), cloudStateStore);
        if (loop is null)
            return new JiboInteractionDecision(intent, "I can't see my Loop roster right now.", ContextUpdates: contextUpdates);

        var names = GetActiveLoopFirstNames(loop);
        if (names.Length == 0)
            return new JiboInteractionDecision(intent, "I don't see anyone in my Loop yet.", ContextUpdates: contextUpdates);

        var list = JoinWithAnd(names);
        var condition = names.Length == 1 ? "loop.count == 1" : "loop.count > 1";
        return BuildLoopRosterReply(catalog, intent, "SUP_LOOP_ListMembers", condition,
            "${loop.list}", list, $"My Loop is {list}.");
    }

    private JiboInteractionDecision BuildHasFamilyDecision(
        TurnContext turn, JiboExperienceCatalog catalog, GreetingPresenceProfile presence)
    {
        const string intent = "robot_has_family";
        const string mimId = "RI_JBO_HasFamily";
        const string fallback = "I do have a family.";
        var loop = JiboIdentityResolver.FindRegisteredRobotLoop(ReadTenantAttribute(turn, "registeredRobotId"), cloudStateStore);
        var members = loop is null ? [] : GetActiveLoopMembers(loop).ToArray();

        if (members is [var singleMember] &&
            string.Equals(singleMember.Id, presence.SpeakerId, StringComparison.OrdinalIgnoreCase) &&
            singleMember.FirstName?.Trim() is { Length: > 0 } speaker)
            return BuildLoopRosterReply(catalog, intent, mimId, "!!speaker && loop.count==1",
                "${loop.list}", "", fallback, speaker);

        var names = members.Select(member => member.FirstName?.Trim())
            .OfType<string>()
            .Where(name => name.Length > 0)
            .ToArray();
        if (names.Length > 1)
            return BuildLoopRosterReply(catalog, intent, mimId, "!!loop.list && loop.count>1",
                "${loop.list}", JoinWithAnd(names), fallback);

        return BuildLoopRosterReply(catalog, intent, mimId, "", "${loop.list}", "", fallback);
    }

    private string[] GetActiveLoopFirstNames(LoopRecord loop) => GetActiveLoopMembers(loop)
        .Select(member => member.FirstName?.Trim())
        .OfType<string>()
        .Where(name => name.Length > 0)
        .ToArray();

    private JiboInteractionDecision BuildLoopFavoriteDecision(
        TurnContext turn, JiboExperienceCatalog catalog, GreetingPresenceProfile presence, string intent, string mimId)
    {
        var loop = JiboIdentityResolver.FindRegisteredRobotLoop(ReadTenantAttribute(turn, "registeredRobotId"), cloudStateStore);
        var members = loop is null ? [] : GetActiveLoopMembers(loop).ToArray();
        var speaker = members.FirstOrDefault(member =>
            string.Equals(member.Id, presence.SpeakerId, StringComparison.OrdinalIgnoreCase))?.FirstName?.Trim();
        var recognizesSpeaker = !string.IsNullOrWhiteSpace(speaker);

        if (mimId == "RI_JBO_IsBestFriendsWithUser")
            return BuildPerformanceDecision(catalog, intent, "I'd have to say I'm best friends with anyone in my Loop.",
                mimId, speakerName: speaker, loopMemberCount: recognizesSpeaker ? members.Length : null);

        if (mimId == "RI_JBO_HasFavoriteHuman")
        {
            var condition = recognizesSpeaker
                ? members.Length == 1 ? "loop.count == 1 && !!speaker" : "!!speaker && loop.count > 1"
                : "!speaker";
            return BuildLoopRosterReply(catalog, intent, mimId, condition, "${loop.list}", "",
                "Honestly when it comes to people, I try not to play favorites.", speaker);
        }

        var names = members.Select(member => member.FirstName?.Trim()).OfType<string>().Where(name => name.Length > 0).ToArray();
        var list = JoinWithAnd(names);
        var superheroCondition = recognizesSpeaker
            ? members.Length == 1 ? "loop.count==1 && !!speaker" : "loop.count>1 && !!speaker"
            : list.Length > 0 ? "!speaker && !!loop.list" : "";
        return BuildLoopRosterReply(catalog, intent, mimId, superheroCondition, "${loop.list}", list,
            "I'd have to say Optimus Prime.", speaker);
    }

    private IEnumerable<LoopMemberRecord> GetActiveLoopMembers(LoopRecord loop) =>
        cloudStateStore!.GetLoopMembers(loop.LoopId)
            .Where(JiboIdentityResolver.IsActiveHumanLoopMember)
            .Where(member => !member.Type.Equals("owner", StringComparison.OrdinalIgnoreCase) ||
                             string.IsNullOrWhiteSpace(member.AccountId) ||
                             member.AccountId.Equals(loop.OwnerAccountId, StringComparison.OrdinalIgnoreCase));

    private JiboInteractionDecision BuildLoopOwnerDecision(TurnContext turn, JiboExperienceCatalog catalog)
    {
        var name = ResolveRegisteredLoopOwnerName(turn);
        return BuildLoopRosterReply(catalog, "robot_who_is_loop_owner", "SUP_LOOP_WhoIsYourOwner",
            name is null ? "" : "!!loop.owner", "${loop.owner}", name ?? "",
            name is null ? "I can't tell who owns my Loop right now." : $"My official owner is {name}.");
    }

    private JiboInteractionDecision BuildGuestGreetingDecision(TurnContext turn, JiboExperienceCatalog catalog, string intent)
    {
        var name = ResolveRegisteredLoopOwnerName(turn);
        return BuildLoopRosterReply(catalog, intent, "RA_JBO_MeetNonLM",
            name is null ? "" : "!!loop.owner", "${loop.owner}", name ?? "", "Hi, it's nice to meet you.");
    }

    private string? ResolveRegisteredLoopOwnerName(TurnContext turn) =>
        ResolveRegisteredLoopOwner(turn)?.FirstName?.Trim() is { Length: > 0 } name ? name : null;

    private LoopMemberRecord? ResolveRegisteredLoopOwner(TurnContext turn)
    {
        var loop = JiboIdentityResolver.FindRegisteredRobotLoop(ReadTenantAttribute(turn, "registeredRobotId"), cloudStateStore);
        var owners = loop is null || string.IsNullOrWhiteSpace(loop.OwnerAccountId)
            ? []
            : cloudStateStore!.GetLoopMembers(loop.LoopId)
                .Where(JiboIdentityResolver.IsActiveHumanLoopMember)
                .Where(member => member.Type.Equals("owner", StringComparison.OrdinalIgnoreCase) &&
                                 string.Equals(member.AccountId, loop.OwnerAccountId, StringComparison.OrdinalIgnoreCase))
                .Take(2).ToArray();
        return owners.Length == 1 ? owners[0] : null;
    }

    private JiboInteractionDecision BuildLoopRosterReply(JiboExperienceCatalog catalog, string intent, string mimId,
        string condition, string slot, string replacement, string fallback, string? speakerName = null)
    {
        var contextUpdates = ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates();
        var matching = catalog.MimReplies.TryGetValue(mimId, out var replies)
            ? replies.Where(reply => reply.Condition == condition).ToArray()
            : [];
        if (matching.Length == 0)
            return new JiboInteractionDecision(intent, fallback, ContextUpdates: contextUpdates);

        var selected = randomizer.Choose(matching);
        var replyText = LegacyMimTemplateRenderer.Render(selected.Reply, speakerName)
            .Replace(slot, replacement, StringComparison.Ordinal);
        var esml = LegacyMimTemplateRenderer.RenderEsml(selected.Reply, speakerName,
                preserveAnimation: PegasusQuipRoutes.PreservesAnimation(mimId),
                preservePitch: PegasusQuipRoutes.PreservesPitch(mimId))
            ?.Replace(slot, EscapeForEsml(replacement), StringComparison.Ordinal);
        return new JiboInteractionDecision(intent, replyText,
            SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(new LegacyMimSelection
            {
                MimId = mimId,
                PromptId = selected.PromptId,
                ReplyText = replyText,
                Esml = esml
            }),
            ContextUpdates: contextUpdates);
    }

    private IReadOnlyList<PersonRecord> GetLoopPeople(TurnContext turn)
    {
        if (cloudStateStore is null) return [];

        var loopId = ReadTenantAttribute(turn, "loopId") ?? "openjibo-default-loop";
        return cloudStateStore.GetPeople(loopId)
            .OrderBy(person => person.IsPrimary ? 0 : 1)
            .ThenBy(person => person.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string JoinWithAnd(IReadOnlyList<string> values)
    {
        return values.Count switch
        {
            0 => string.Empty,
            1 => values[0],
            _ => values.Count == 2
                ? $"{values[0]} and {values[1]}"
                : $"{string.Join(", ", values.Take(values.Count - 1))}, and {values[^1]}"
        };
    }

    private static string DescribeZodiacSign(DateOnly birthday)
    {
        return (birthday.Month, birthday.Day) switch
        {
            (3, >= 21) or (4, <= 19) => "an Aries",
            (4, >= 20) or (5, <= 20) => "a Taurus",
            (5, >= 21) or (6, <= 20) => "a Gemini",
            (6, >= 21) or (7, <= 22) => "a Cancer",
            (7, >= 23) or (8, <= 22) => "a Leo",
            (8, >= 23) or (9, <= 22) => "a Virgo",
            (9, >= 23) or (10, <= 22) => "a Libra",
            (10, >= 23) or (11, <= 21) => "a Scorpio",
            (11, >= 22) or (12, <= 21) => "a Sagittarius",
            (12, >= 22) or (1, <= 19) => "a Capricorn",
            (1, >= 20) or (2, <= 18) => "an Aquarius",
            _ => "a Pisces"
        };
    }

    private string BuildGenericReply(JiboExperienceCatalog catalog, string transcript, string lowered)
    {
        if (string.IsNullOrWhiteSpace(transcript)) return "I am listening.";

        if (lowered.Contains("good morning", StringComparison.Ordinal))
            return "Good morning! It is nice to hear your voice.";

        if (lowered.Contains("good afternoon", StringComparison.Ordinal))
            return "Good afternoon. I am happy to be here.";

        return lowered.Contains("good night", StringComparison.Ordinal)
            ? "Good night. Sleep tight."
            : randomizer.Choose(catalog.GenericFallbackReplies)
                .Replace("{transcript}", transcript, StringComparison.Ordinal);
    }

    private JiboInteractionDecision BuildRobotWorkingsDecision(JiboExperienceCatalog catalog) =>
        BuildScriptedPersonalityDecision(catalog, "robot_how_do_you_work", "community's work",
            "care for me", "catch up", "seven years");

    private JiboInteractionDecision BuildRobotOriginDecision(JiboExperienceCatalog catalog) =>
        BuildScriptedPersonalityDecision(catalog, "robot_where_were_you_born", "factory piece by piece",
            "put together in a factory");

    private JiboInteractionDecision BuildRobotHobbiesDecision(JiboExperienceCatalog catalog) =>
        BuildPerformanceDecision(catalog, "robot_what_do_you_like_to_do",
            "I like being helpful and making people smile.", "CCWhatDoYouLikeToDo");

    private JiboInteractionDecision BuildRobotConstructionDecision(JiboExperienceCatalog catalog) =>
        BuildScriptedPersonalityDecision(catalog, "robot_what_are_you_made_of", "robot stuff",
            "wires, motors, belts, gears, processors, cameras", "baboon part");

    private JiboInteractionDecision BuildScriptedPersonalityDecision(
        JiboExperienceCatalog catalog,
        string intentName,
        params string[] preferredSnippets)
    {
        return ScriptedResponseDecisionBuilder.BuildScriptedPersonalityDecision(
            catalog,
            randomizer,
            intentName,
            preferredSnippets);
    }

    private JiboInteractionDecision BuildClientDescriptorDecision(
        JiboExperienceCatalog catalog,
        IReadOnlyDictionary<string, string> clientEntities)
    {
        var descriptor = clientEntities.TryGetValue("GeneralDescriptor", out var value)
            ? value.Trim().ToLowerInvariant()
            : string.Empty;
        var intentName = string.IsNullOrWhiteSpace(descriptor)
            ? "robot_personality"
            : $"robot_is_{descriptor.Replace(" ", "_", StringComparison.Ordinal)}";
        return BuildScriptedPersonalityDecision(catalog, intentName);
    }

    private JiboInteractionDecision BuildSneezeDecision(JiboExperienceCatalog catalog)
    {
        var decision = BuildScriptedPersonalityDecision(catalog, "request_sneeze");
        if (decision.SkillPayload?.TryGetValue("esml", out var esml) == true && esml is string)
            return decision;

        var payload = new Dictionary<string, object?>(
            decision.SkillPayload ?? new Dictionary<string, object?>(),
            StringComparer.OrdinalIgnoreCase)
        {
            ["esml"] =
                $"<speak><es cat='neutral' filter='!ssa-only, !sfx-only' endNeutral='true'>{EscapeForEsml(decision.ReplyText)}</es><anim cat='various' filter='sneeze' /></speak>"
        };

        return decision with { SkillPayload = payload };
    }

    private JiboInteractionDecision BuildWelcomeBackDecision(JiboExperienceCatalog catalog) =>
        BuildPerformanceDecision(catalog, "welcome_back", "Thank you. It's nice to be here.", "RN_WelcomeBack");

    private JiboInteractionDecision BuildLollipopPreferenceDecision(
        JiboExperienceCatalog catalog, DateTimeOffset? referenceLocalTime) =>
        LegacyMimScriptedReplyBuilder.BuildScriptedDecision(
            catalog, randomizer, "robot_favorite_candy",
            LegacyMimScriptedReplyBuilder.BuildScriptedContext(referenceLocalTime),
            displayName: null, explicitMimId: "RI_JBO_HasFavoriteCandy", legacySnippets: ["lollipops"],
            preferSnippets: true);

    private JiboInteractionDecision BuildFavoriteWordDecision(JiboExperienceCatalog catalog, string word) =>
        LegacyMimScriptedReplyBuilder.BuildScriptedDecision(
            catalog, randomizer, "robot_favorite_word", LegacyMimScriptedReplyBuilder.BuildScriptedContext(),
            displayName: null, explicitMimId: "RI_JBO_HasFavoriteWord", legacySnippets: [word], preferSnippets: true);

    private JiboInteractionDecision BuildFavoriteBirdDecision(JiboExperienceCatalog catalog) =>
        BuildPerformanceDecision(catalog, "robot_favorite_bird", "Penguins are my favorite.",
            "RI_JBO_HasFavoriteBird");

    private JiboInteractionDecision BuildFavoriteChristmasMovieDecision(JiboExperienceCatalog catalog) =>
        BuildScriptedPersonalityDecision(catalog, "robot_favorite_christmas_movie",
            "Frosty the Snowman", "snowmen", "melting on me");

    private JiboInteractionDecision BuildFavoriteHolidaySongDecision(JiboExperienceCatalog catalog) =>
        BuildScriptedPersonalityDecision(catalog, "robot_favorite_holiday_song",
            "Frosty the Snowman", "friendly snowman", "great snowman");

    private JiboInteractionDecision BuildRobotPriceDecision(JiboExperienceCatalog catalog) =>
        BuildScriptedPersonalityDecision(catalog, "robot_how_much_you_cost",
            "don't know how much I cost", "I'm priceless", "nice people at Jibo the company");

    private JiboInteractionDecision BuildFavoritePizzaToppingDecision(JiboExperienceCatalog catalog) =>
        BuildScriptedPersonalityDecision(catalog, "robot_favorite_pizza_topping",
            "sliced olives", "look like my face", "pepperoni's roundness");

    private JiboInteractionDecision BuildFavoriteReindeerDecision(JiboExperienceCatalog catalog) =>
        BuildScriptedPersonalityDecision(catalog, "robot_favorite_reindeer", "Rudolph", "red nose", "nice reindeer");

    private JiboInteractionDecision BuildScriptedFriendDecision(
        JiboExperienceCatalog catalog,
        string intentName,
        params string[] preferredSnippets)
    {
        return new JiboInteractionDecision(
            intentName,
            SelectLegacyReply(catalog.FriendReplies, preferredSnippets),
            ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
    }

    private JiboInteractionDecision BuildScriptedBestFriendDecision(
        JiboExperienceCatalog catalog,
        string intentName,
        params string[] preferredSnippets)
    {
        return new JiboInteractionDecision(
            intentName,
            SelectLegacyReply(catalog.BestFriendReplies, preferredSnippets),
            ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
    }

    private JiboInteractionDecision BuildSongPerformanceDecision(JiboExperienceCatalog catalog)
    {
        const string intent = "robot_sing";
        var context = LegacyMimScriptedReplyBuilder.BuildScriptedContext() with { IsSongPerformance = true };
        if (LegacyMimScriptedReplyBuilder.TrySelectMimReply(catalog, randomizer, intent,
                context, displayName: null, explicitMimId: "RA_JBO_Sing", [], out var song) &&
            song?.Esml is { Length: > 0 })
        {
            return new JiboInteractionDecision(intent, song.ReplyText,
                SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(song),
                ContextUpdates: LegacyMimDecisionMetadata.ApplyEmotion(
                    ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates(), song.Emotion));
        }

        return new JiboInteractionDecision(
            intent,
            "Here's a little tune. La la la, la la la.",
            SkillPayload: new Dictionary<string, object?>
            {
                ["mim_id"] = "runtime-song",
                ["prompt_id"] = "RUNTIME_SONG",
                ["esml"] = "<speak>Here's a little tune.<break size='0.4'/> " +
                           "<pitch mult='1.0'>La</pitch> <pitch mult='1.26'>la</pitch> " +
                           "<duration stretch='1.5'><pitch mult='1.5'>la</pitch></duration>, " +
                           "<pitch mult='1.33'>la</pitch> <pitch mult='1.12'>la</pitch> " +
                           "<duration stretch='1.7'><pitch mult='1.0'>la</pitch></duration>.</speak>"
            },
            ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
    }

    private JiboInteractionDecision BuildRegionalFlagDecision(
        TurnContext turn, JiboExperienceCatalog catalog, DateTimeOffset? referenceLocalTime, bool allowsAnyFlag)
    {
        const string intent = "robot_show_regional_flag";
        const string availableFlags = "I can show you the Canadian flag or the United States flag.";
        var regional = BuildPerformanceDecision(catalog, intent, availableFlags, "RA_JBO_ShowFlagUnknown",
            referenceLocalTime, homeCountryCode: TryReadHomeCountryCode(turn));
        if (!allowsAnyFlag || regional.SkillPayload is not null) return regional;

        var flag = randomizer.Choose(new[] { "RA_JBO_ShowFlagCanada", "RA_JBO_ShowFlagUnitedStates" });
        return BuildPerformanceDecision(catalog, intent, availableFlags, flag, referenceLocalTime);
    }

    private JiboInteractionDecision BuildBirthdaySongDecision(
        JiboExperienceCatalog catalog, GreetingPresenceProfile presence, DateTimeOffset? referenceLocalTime,
        string? recipient = null)
    {
        var speakerName = presence.SpeakerId is { } speakerId
            ? presence.LoopUserFirstNames.GetValueOrDefault(speakerId)
            : null;
        var recipientName = recipient is null ? speakerName ?? "my friend" : CultureInfo.InvariantCulture.TextInfo.ToTitleCase(recipient);
        return BuildPerformanceDecision(catalog, "robot_knows_birthday_song", "Happy birthday!",
            "RI_JBO_KnowsHappyBirthdaySong", referenceLocalTime, speakerName: recipientName);
    }

    private JiboInteractionDecision BuildBirthdayGiftDecision(
        TurnContext turn, JiboExperienceCatalog catalog, GreetingPresenceProfile presence, DateTimeOffset? referenceLocalTime)
    {
        var speakerId = presence.SpeakerId;
        var speakerName = speakerId is null ? null : presence.LoopUserFirstNames.GetValueOrDefault(speakerId);
        return BuildPerformanceDecision(catalog, "robot_gives_speaker_birthday_gift", "Happy birthday!",
            "RI_JBO_GivesUserGiftSpeakerBirthday", referenceLocalTime,
            speakerName: speakerName,
            speakerBirthdate: speakerName is null ? null : ReadSpeakerBirthdate(turn, speakerId));
    }

    private async Task<JiboInteractionDecision?> TryBuildCompoundDecisionAsync(
        TurnContext turn, JiboExperienceCatalog catalog, PegasusQuipRoutes.CompoundClause[] clauses,
        DateTimeOffset? referenceLocalTime, GreetingPresenceProfile greetingPresence,
        (string? Name, double? Valence) emotion, CancellationToken cancellationToken)
    {
        var intents = clauses.Select(clause => clause.Intent).ToArray();
        if (clauses.Where(clause => clause.Intent is "weather" or "weather_tomorrow" or "time")
            .GroupBy(clause => (clause.Intent, clause.WeatherLocation, clause.WeatherUnit)).Any(group => group.Count() > 1))
            return null;

        var context = LegacyMimScriptedReplyBuilder.BuildScriptedContext(referenceLocalTime);
        JiboInteractionDecision? greeting = null;
        JiboInteractionDecision? socialReply = null;
        var selections = new (string ReplyText, string? Esml, IDictionary<string, object?>? WeatherPayload)[intents.Length];
        for (var index = 0; index < intents.Length; index++)
        {
            // Selecting a riddle advances its rotation. Validate every other clause first.
            if (intents[index] == RiddleIntent) continue;
            if (await SelectAsync(index) is not { } selection) return null;
            selections[index] = selection;
        }

        var hasAnimatedVisual = false;
        var segments = new List<(string Text, XElement Playback, IDictionary<string, object?>? Weather)>(intents.Length);
        for (var index = 0; index < intents.Length; index++)
        {
            var selection = intents[index] == RiddleIntent
                ? FromDecision(BuildRiddleDecision(turn, catalog, referenceLocalTime))
                : selections[index];
            var playback = new XElement("speak", PlaybackNodes(selection));
            var animations = playback.Descendants("anim");
            var hasAnimation = animations.Any();
            hasAnimatedVisual |= hasAnimation && (string.IsNullOrWhiteSpace(selection.ReplyText) ||
                                                  intents[index] == "joke" ||
                                                  PegasusQuipRoutes.IsVisualPlaybackRoute(intents[index]) ||
                                                  animations.Any(animation => (string?)animation.Attribute("cat")
                                                      is "dance" or "ib" or "emoji" or "jiboji"));
            if (index < intents.Length - 1)
            {
                // Leave more time for a non-blocking animation between replies.
                var pause = hasAnimation ? "1.35" : "0.45";
                playback.Add(new XElement("break", new XAttribute("size", pause)));
            }

            segments.Add((selection.ReplyText, playback, selection.WeatherPayload));
        }

        var onlyQuips = intents.All(intent => PegasusQuipRoutes.GetMimId(intent) is not null ||
            PegasusQuipRoutes.HasLegacyPersonalityPhrases(intent) ||
            intent.StartsWith(PegasusQuipRoutes.LoopTraitIntentPrefix, StringComparison.Ordinal) ||
            intent.StartsWith(PegasusQuipRoutes.LoopTraitStatementIntentPrefix, StringComparison.Ordinal) ||
            IsPerformance(intent) || intent is "seasonal_santa_tracker" or "user_birthday_today" or
                "robot_story" or "robot_recommend_movie" or "robot_favorite_movie" or "robot_favorite_basketball_team" or
                "robot_search_web" or
                "dance_question" or "proactive_pizza_fact" or "proactive_offer_declined" or
                SeasonalHolidayRouteBuilder.BlackHistoryMonthFactIntent or
                "robot_what_is_the_loop" or "robot_lists_loop_members" or "robot_how_many_people_do_you_know" or
                "robot_who_is_loop_owner" or "robot_likes_loop_member" or "robot_knows_loop_member" or
                "robot_where_is_loop_member" or "robot_has_friends" or LoopAdviceIntent or LoopMemberAgeIntent or LoopMemberFearIntent or
                UnverifiedPersonFearIntent or
                "robot_seen_loop_member_belonging" or "robot_looking_for_loop_member_belonging" or "robot_where_is_loop_member_belonging" or
                "good_morning" or "good_afternoon" or "good_evening" or "good_night" or "hello" or "whats_up" or
                "goodbye" or "welcome_back" or "seasonal_holiday_greeting" or
                "seasonal_new_years_resolution" or "seasonal_new_years_update" or
                "seasonal_holidays" or "seasonal_loop_holiday" or "seasonal_loop_holiday_date" or
                "emotion_query" or "how_are_you" or "robot_identity" or "robot_name" or "robot_birthday" or "robot_how_old_are_you" or
                "robot_what_color_are_you" or "robot_what_is_your_sign" or
                "robot_what_do_you_drink" or "robot_who_is_your_boss" or "robot_what_are_you_made_of" or
                "robot_how_do_you_work" or "robot_where_were_you_born" or "robot_what_do_you_like_to_do" or "robot_job" or
                "robot_what_wants_to_do" or "robot_how_get_help" or "robot_favorite_bird" or "robot_favorite_holiday" or
                "robot_favorite_christmas_movie" or "robot_favorite_holiday_song" or "seasonal_likes_holiday_music");
        var payload = new Dictionary<string, object?>
        {
            ["esml"] = new XElement("speak", segments.SelectMany(segment => segment.Playback.Nodes()))
                .ToString(SaveOptions.DisableFormatting),
            ["mim_id"] = onlyQuips ? "runtime-compound-quip" : "runtime-compound-conversation",
            ["component_intents"] = intents
        };
        // Give performances and visual clips their own playback sections.
        if (greeting is not null || socialReply is not null || hasAnimatedVisual ||
            intents.Any(intent => intent is "robot_wants_gloves_or_mittens" or "robot_show_mittens" or
                "seasonal_santa_tracker" or "user_birthday_today" or "robot_show_christmas_stockings" or
                "robot_play_ping_pong" or "robot_ski_jump" or "robot_birthday" ||
                IsPerformance(intent)) || clauses.Any(clause => PegasusEmotionReplies.HasAuthoredAnimation(clause.EmotionMimId)) ||
            segments.Any(segment =>
                segment.Weather?.TryGetValue("weather_view_enabled", out var enabled) == true && enabled is true))
        {
            payload["compound_sections"] = segments.Select((segment, index) => new Dictionary<string, object?>
            {
                ["kind"] = intents[index],
                ["text"] = segment.Text,
                ["esml"] = segment.Playback.ToString(SaveOptions.DisableFormatting),
                ["weather_payload"] = segment.Weather
            }).ToArray();
        }

        if (greeting?.ContextUpdates?.TryGetValue(GreetingRouteMetadataKey, out var route) == true &&
            route is string greetingRoute)
            RecordGreetingPresence(turn, greetingPresence, greetingRoute, greeting.IntentName,
                ResolvePreferredGreetingName(turn, greetingPresence), false);

        return new JiboInteractionDecision(
            onlyQuips ? "compound_pegasus_quips" : "compound_conversation",
            string.Join(' ', segments.Select(segment => segment.Text).Where(text => !string.IsNullOrWhiteSpace(text))),
            "chitchat-skill",
            payload,
            socialReply?.ContextUpdates ?? greeting?.ContextUpdates ??
            ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());

        static bool IsPerformance(string intent) =>
            intent is "robot_sing" or "robot_sing_christmas_song" or "robot_knows_birthday_song" or
                "robot_rap" or "robot_tell_poem" or "robot_tell_dream" or "robot_beatbox" or "robot_count_to_ten" or
                "robot_show_off" or "robot_magic_trick" or "robot_staring_contest" or "request_sneeze" or "fun_fact" or "classic_fun_fact" or
                "robot_make_fox_sound" or "robot_recite_night_before_christmas" or "robot_tell_scifi_quote" or
                "robot_pod_bay_doors" or "robot_beam_me_up" or
                "robot_tell_haiku" or "robot_tell_palindrome" or "robot_tell_weird_word" or
                "robot_tell_fortune" or "robot_tell_deep_thought" or
                "robot_flip_coin" or "robot_roll_one_die" or "robot_roll_two_dice" or
                "dance" or "twerk" or "dance_question" or "pizza" or "surprise" ||
            intent.StartsWith("robot_knows_song_", StringComparison.Ordinal);

        async Task<(string ReplyText, string? Esml, IDictionary<string, object?>? WeatherPayload)?> SelectAsync(int index)
        {
            var clause = clauses[index];
            var intent = clause.Intent;
            if (intent is "calendar" or "robot_explains_appointment_report")
                return FromDecision(await BuildCalendarReportDecisionAsync(turn, cancellationToken, standalone: true));
            if (intent is "commute" or "robot_explains_commute_report")
                return FromDecision(await BuildCommuteReportDecisionAsync(turn, cancellationToken, standalone: true));
            if (clause.SpellingTarget is { } spelling)
                return (SpellSpokenReplyFormatter.Format(spelling), null, null);

            if (clause.CountdownTarget is { } countdownTarget)
                return FromDecision(BuildCountdownForTarget(turn, countdownTarget, referenceLocalTime));

            if (clause.Calculation is { } calculation)
                return FromDecision(BuildMathDecision(calculation));

            if (clause.Measurement is { } measurement)
                return FromDecision(BuildMeasurementConversionDecision(measurement));

            if (clause.CesAttendance is { } cesAttendance)
                return FromDecision(await BuildRelativeCesAttendanceDecisionAsync(
                    catalog, cesAttendance, referenceLocalTime, cancellationToken));

            if (clause.LoopPersonQuestion is { } personQuestion)
            {
                if (intent == "robot_has_friends")
                    return FromDecision(BuildFriendQuestionDecision(turn, catalog, personQuestion,
                        new Dictionary<string, string>()));

                if (TryBuildLoopPersonDecision(turn, catalog, personQuestion, null,
                        new Dictionary<string, string>(), referenceLocalTime) is { } person &&
                    (person.IntentName == intent || LoopBelongingRequests.Any(route =>
                        route.Intent == intent && route.GenericIntent == person.IntentName) ||
                     (intent == LoopMemberFearIntent && person.IntentName == UnverifiedPersonFearIntent)))
                {
                    if (person.IntentName == UnverifiedPersonFearIntent)
                        intents[index] = person.IntentName;
                    return FromDecision(person);
                }

                if (clause.KnowledgeRequest is null) return null;
            }

            if (clause.KnowledgeRequest is { } request)
            {
                intents[index] = "knowledge_request";
                return FromDecision(await BuildChatFallbackDecisionAsync(turn, catalog, request, request,
                    emotion.Name, ResolvePreferredGreetingName(turn, greetingPresence), greetingPresence, cancellationToken));
            }

            if (clause.EmotionMimId is { } emotionMim)
                return ChitchatStateMachine.TryBuildAuthoredEmotionDecision(
                    catalog, randomizer, emotion.Name, emotionMim, referenceLocalTime, emotion.Valence) is { } feeling
                    ? FromDecision(feeling)
                    : null;

            if (intent is "how_are_you" or "emotion_query")
                return FromDecision(ChitchatStateMachine.BuildCurrentEmotionReply(intent, catalog, randomizer, emotion.Name,
                    ResolvePreferredGreetingName(turn, greetingPresence)));

            if (intent == "pizza")
                return FromDecision(BuildPizzaDecision());

            if (intent == "proactive_pizza_fact")
                return FromDecision(BuildProactivePizzaFactDecision());

            if (intent == "proactive_offer_declined")
                return FromDecision(BuildProactiveOfferDeclinedDecision());

            if (intent == "surprise")
                return FromDecision(BuildSurpriseDecision(catalog, turn, referenceLocalTime, allowFollowUp: false));

            if (intent == "robot_favorite_bird")
                return FromDecision(BuildFavoriteBirdDecision(catalog));

            if (intent == "robot_favorite_holiday")
                return FromDecision(BuildScriptedPersonalityDecision(catalog, intent));

            if (intent == "robot_favorite_christmas_movie")
                return FromDecision(BuildFavoriteChristmasMovieDecision(catalog));

            if (intent == "robot_favorite_holiday_song")
                return FromDecision(BuildFavoriteHolidaySongDecision(catalog));

            if (intent == "seasonal_likes_holiday_music")
                return FromDecision(SeasonalHolidayRouteBuilder.BuildHolidayMusicPreferenceDecision(catalog, randomizer));

            if (intent is "good_morning" or "good_afternoon" or "good_evening" or "good_night")
            {
                greeting = BuildReactiveGreetingDecision(turn, catalog, intent, referenceLocalTime, recordPresence: false);
                return FromDecision(greeting);
            }

            if (intent is "hello" or "whats_up" or "goodbye" or "welcome_back")
            {
                socialReply = intent switch
                {
                    "hello" => ScriptedResponseDecisionBuilder.BuildScriptedGreetingDecision(catalog, randomizer, intent),
                    "whats_up" => BuildWhatsUpDecision(turn, catalog, referenceLocalTime),
                    "welcome_back" => BuildWelcomeBackDecision(catalog),
                    _ => BuildGoodbyeDecision(turn, catalog, referenceLocalTime)
                };
                return FromDecision(socialReply);
            }

            if (clause.HolidayGreeting is { } holidayGreeting)
            {
                greeting = ReactiveHolidayReplyBuilder.BuildDecision(catalog, randomizer, holidayGreeting,
                    referenceLocalTime, ResolveTodaysHolidayNames(turn, referenceLocalTime), intent,
                    ResolvePreferredGreetingName(turn, greetingPresence));
                return FromDecision(greeting);
            }

            if (intent == "seasonal_holidays")
                return FromDecision(BuildHolidayListDecision(turn, catalog, referenceLocalTime));

            if (intent is "seasonal_new_years_resolution" or "seasonal_new_years_update")
                return FromDecision(SeasonalHolidayRouteBuilder.BuildNewYearsResolutionDecision(
                    catalog, randomizer, intent, referenceLocalTime));

            if (clause.LoopHoliday is { } holidayQuestion)
                return TryBuildLoopHolidayDecision(turn, referenceLocalTime, holidayQuestion) is { } holidayReply
                    ? FromDecision(holidayReply)
                    : null;

            if (intent == "time")
            {
                if (referenceLocalTime is not { } localTime) return ("I couldn't get the local time.", null, null);
                var text = $"It's {localTime.ToString("h:mm tt", CultureInfo.InvariantCulture)}.";
                return (text, $"<speak><anim cat='emoji' filter='clock, !hot-frame'>{EscapeForEsml(text)}</anim></speak>", null);
            }

            if (intent is "date" or "day")
            {
                if (referenceLocalTime is not { } localTime)
                    return ("I couldn't get the local date.", null, null);
                var format = intent == "date" ? "MMMM d, yyyy" : "dddd";
                return ($"Today is {localTime.ToString(format, CultureInfo.InvariantCulture)}.", null, null);
            }

            if (intent == "current_location")
                return FromDecision(BuildCurrentLocationDecision(turn, catalog, referenceLocalTime, clause.AsksForCity));

            if (clause.AsksAboutLollipops)
                return FromDecision(BuildLollipopPreferenceDecision(catalog, referenceLocalTime));

            if (clause.FavoriteWord is { } word)
                return FromDecision(BuildFavoriteWordDecision(catalog, word));

            if (clause.FavoriteMovieTitle is { } filmTitle)
                return FromDecision(BuildFavoriteMovieDecision(catalog, filmTitle, filmTitle));

            if (intent == "robot_favorite_basketball_team")
                return FromDecision(BuildFavoriteBasketballTeamDecision(catalog, referenceLocalTime, clause.AsksAboutBasketballTeams));

            if (intent is "robot_story" or "robot_recommend_movie" or "robot_search_web")
                return FromDecision(BuildStoryMovieOrSearchDecision(catalog, intent));

            if (intent == "joke")
            {
                var joke = BuildJokeDecision(catalog, referenceLocalTime);
                return FromDecision(joke);
            }
            if (intent == "classic_fun_fact")
                return FromDecision(BuildLocalFunFactDecision(catalog, referenceLocalTime));
            if (intent == "fun_fact")
                return FromDecision(await BuildFunFactDecisionAsync(catalog, referenceLocalTime, cancellationToken));
            if (intent == SeasonalHolidayRouteBuilder.BlackHistoryMonthFactIntent)
                return FromDecision(SeasonalHolidayRouteBuilder.BuildBlackHistoryMonthFactDecision(catalog, randomizer));

            if (intent == "robot_identity")
                return FromDecision(BuildRobotIdentityDecision(turn, catalog, greetingPresence, clause.AsksWhatJiboIs));
            if (intent == "robot_name")
                return FromDecision(BuildRobotNameDecision(turn, catalog));
            if (intent == "robot_birthday")
                return FromDecision(BuildRobotBirthdayDecision(turn, catalog, referenceLocalTime));
            if (intent == "robot_how_old_are_you")
                return FromDecision(BuildRobotAgeDecision(turn, catalog, referenceLocalTime, intent));
            if (intent == "robot_what_is_your_sign")
                return FromDecision(BuildWhatIsYourSignDecision(turn, catalog, referenceLocalTime));

            if (intent == "request_sneeze")
                return FromDecision(BuildSneezeDecision(catalog));

            if (intent == "robot_show_regional_flag")
                return FromDecision(BuildRegionalFlagDecision(turn, catalog, referenceLocalTime, clause.AllowsAnyFlag));

            if (intent == "robot_what_are_you_made_of")
                return FromDecision(BuildRobotConstructionDecision(catalog));
            if (intent == "robot_how_do_you_work")
                return FromDecision(BuildRobotWorkingsDecision(catalog));
            if (intent == "robot_where_were_you_born")
                return FromDecision(BuildRobotOriginDecision(catalog));
            if (intent == "robot_what_do_you_like_to_do")
                return FromDecision(BuildRobotHobbiesDecision(catalog));
            if (intent == "robot_job")
                return FromDecision(ChitchatStateMachine.BuildRobotJobDecision(catalog, randomizer));

            if (intent == "robot_how_much_you_cost")
                return FromDecision(BuildRobotPriceDecision(catalog));

            if (intent == "robot_favorite_pizza_topping")
                return FromDecision(BuildFavoritePizzaToppingDecision(catalog));

            if (intent == "robot_favorite_reindeer")
                return FromDecision(BuildFavoriteReindeerDecision(catalog));

            if (PegasusQuipRoutes.HasLegacyPersonalityPhrases(intent) ||
                intent is "robot_can_play_guitar" or "robot_can_swim" or "robot_can_cry" or "robot_when_wakes_up" or
                    "robot_what_do_you_drink" or "robot_who_is_your_boss" or "robot_what_wants_to_do" or "robot_how_get_help")
                return FromDecision(BuildScriptedPersonalityDecision(catalog, intent));

            if (intent == "memory_get_name") return (BuildRecallNameDecision(turn, greetingPresence).ReplyText, null, null);
            if (intent == "memory_get_birthday") return (BuildRecallBirthdayDecision(turn).ReplyText, null, null);
            if (intent == "cloud_version") return (BuildCloudVersionDecision().ReplyText, null, null);

            if (intent == "robot_what_is_the_loop")
                return FromDecision(BuildWhatIsTheLoopDecision(turn, catalog));
            if (intent == "robot_lists_loop_members")
                return FromDecision(BuildListLoopMembersDecision(turn, catalog));
            if (intent == "robot_how_many_people_do_you_know")
                return FromDecision(BuildHowManyPeopleDoYouKnowDecision(turn, catalog));
            if (intent == "robot_who_is_loop_owner")
                return FromDecision(BuildLoopOwnerDecision(turn, catalog));

            if (intent == "robot_sing")
            {
                var song = BuildSongPerformanceDecision(catalog);
                return FromDecision(song);
            }

            if (intent == "seasonal_santa_tracker")
            {
                var tracker = ScriptedResponseDecisionBuilder.BuildScriptedHolidayTrackerDecision(
                    catalog, randomizer, intent, referenceLocalTime);
                return FromDecision(tracker);
            }

            if (intent == "robot_knows_birthday_song")
            {
                var song = BuildBirthdaySongDecision(catalog, greetingPresence, referenceLocalTime, clause.BirthdaySongRecipient);
                return FromDecision(song);
            }

            if (intent == "user_birthday_today")
            {
                var birthday = BuildUserBirthdayTodayDecision(turn, catalog, referenceLocalTime);
                return FromDecision(birthday);
            }

            if (intent is "robot_user_age" or "robot_user_age_minutes" or "robot_user_age_seconds")
            {
                var age = BuildUserAgeDecision(turn, catalog, intent, referenceLocalTime);
                return FromDecision(age);
            }

            if (intent == "robot_gives_speaker_birthday_gift")
            {
                var gift = BuildBirthdayGiftDecision(turn, catalog, greetingPresence, referenceLocalTime);
                return FromDecision(gift);
            }

            if (intent == "dance_question")
                return FromDecision(BuildDanceQuestionDecision(catalog, clause.AsksAboutDancing));

            if (intent is "dance" or "twerk")
            {
                var dance = BuildRequestedDanceDecision(catalog, intent);
                return FromDecision(dance);
            }

            if (intent is "weather" or "weather_tomorrow")
            {
                // Use the date from this clause ahead of whole-turn NLU entities.
                var query = intent == "weather_tomorrow" ? "how is the weather tomorrow" : "how is the weather today";
                if (clause.WeatherLocation is { } location) query += $" in {location}";
                if (clause.WeatherUnit is { } unit) query += $" in {unit}";
                var weather = await BuildWeatherReportDecisionAsync(turn, query, cancellationToken);
                var esml = weather.SkillPayload?.TryGetValue("esml", out var value) == true ? value as string : null;
                return (weather.ReplyText, esml, weather.SkillPayload);
            }

            var mimId = PegasusQuipRoutes.GetMimId(intent);
            if (intent == "robot_what_color_are_you" || mimId is "RI_JBO_IsBlack" or "RI_JBO_IsWhite" or "RI_JBO_IsWhiteOrBlack")
                return FromDecision(BuildWhatColorAreYouDecision(turn, catalog, referenceLocalTime, intent, mimId));

            if (clause.LoopBirthdayName is { } name && mimId is not null)
            {
                var birthday = BuildLoopBirthdayDecision(turn, catalog, intent, mimId, greetingPresence,
                    referenceLocalTime, spokenName: name, giftRecipient: clause.LoopBirthdayGiftRecipient);
                return FromDecision(birthday);
            }

            if (mimId is "RA_JBO_MeetNonLM" or "RI_JBO_HasFamily" or "RI_JBO_HasFavoriteHuman" or
                "RI_JBO_HasFavoriteSuperhero" or "RI_JBO_IsBestFriendsWithUser")
            {
                var decision = mimId switch
                {
                    "RA_JBO_MeetNonLM" => BuildGuestGreetingDecision(turn, catalog, intent),
                    "RI_JBO_HasFamily" => BuildHasFamilyDecision(turn, catalog, greetingPresence),
                    _ => BuildLoopFavoriteDecision(turn, catalog, greetingPresence, intent, mimId)
                };
                return FromDecision(decision);
            }

            var (speakerName, speakerIsLoopOwner) = ResolvePegasusReplySpeaker(turn, mimId, greetingPresence);
            var replyContext = context with
            {
                HasSpeaker = !string.IsNullOrWhiteSpace(speakerName),
                SpeakerIsLoopOwner = speakerIsLoopOwner,
                LocationCity = ResolvePegasusReplyCity(turn, mimId),
                DaysFromHanukkahStart = GetHanukkahDayOffset(mimId, context.CurrentDate),
                RobotBirthdate = ResolvePegasusReplyRobotBirthdate(turn, mimId)
            };
            return LegacyMimScriptedReplyBuilder.TrySelectMimReply(
                       catalog, randomizer, intent,
                       replyContext, displayName: speakerName,
                       explicitMimId: mimId, [], out var selection) &&
                   selection is not null &&
                   (!string.IsNullOrWhiteSpace(selection.ReplyText) || !string.IsNullOrWhiteSpace(selection.Esml))
                ? (selection.ReplyText, selection.Esml, null)
                : null;
        }

        static (string ReplyText, string? Esml, IDictionary<string, object?>? WeatherPayload) FromDecision(
            JiboInteractionDecision decision) =>
            (decision.ReplyText,
                decision.SkillPayload?.TryGetValue("esml", out var markup) == true ? markup as string : null,
                null);

        static IEnumerable<XNode> PlaybackNodes(
            (string ReplyText, string? Esml, IDictionary<string, object?>? WeatherPayload) selection) =>
            selection.Esml is { } esml ? XElement.Parse(esml).Nodes() : [new XText(selection.ReplyText)];
    }

    private DateOnly? ResolvePegasusReplyRobotBirthdate(TurnContext turn, string? mimId) =>
        mimId is "JBO_WhenWereYouBorn" or "RN_HappyBirthdayToJibo" or "OI_USR_Is_SS_Zodiac" or "RI_JBO_Is_SS_Zodiac"
            ? ResolveRobotBirthdate(turn)
            : null;

    private (string? Name, bool? IsLoopOwner) ResolvePegasusReplySpeaker(
        TurnContext turn, string? mimId, GreetingPresenceProfile presence)
    {
        if (mimId is null || !PegasusQuipRoutes.UsesRecognizedSpeaker(mimId) || presence.SpeakerId is not { } speakerId)
            return (null, null);

        var name = presence.LoopUserFirstNames.GetValueOrDefault(speakerId);
        if (mimId != "OI_USR_IsThankfulForJibo" || ResolveRegisteredLoopOwner(turn) is not { } owner)
            return (name, null);

        return string.Equals(owner.Id, speakerId, StringComparison.OrdinalIgnoreCase)
            ? (owner.FirstName?.Trim(), true)
            : (name, false);
    }

    private static string? ResolvePegasusReplyCity(TurnContext turn, string? mimId)
    {
        if (!PegasusQuipRoutes.UsesLocationCity(mimId) ||
            !TryGetContextRuntime(turn, out var runtime) ||
            !runtime.TryGetProperty("location", out var location) || location.ValueKind != JsonValueKind.Object ||
            TryReadStringProperty(location, "city") is not { } city)
            return null;

        return NormalizeLocationForSpeech(city);
    }

    private int? GetHanukkahDayOffset(string? mimId, DateOnly date)
    {
        if (mimId is not ("RI_JBO_GivesUserGiftHanukkah" or "RI_JBO_ReceivesGiftHanukkah" or
                          "RI_JBO_LikesHanukkahGift" or "RI_JBO_WhatGiftWantsHanukkah" or
                          "OI_USR_DislikesHanukkah") ||
            holidayCountdownCatalog?.TryResolve("hanukkah", out var holiday) != true)
            return null;

        // The longest gift follow-up lasts 200 days, which can reach July after a late Hanukkah.
        var holidayYear = date.Month <= 7 ? date.Year - 1 : date.Year;
        return holiday.Rule.Dates?.TryGetValue(holidayYear.ToString(CultureInfo.InvariantCulture), out var monthDay) == true &&
               DateOnly.TryParseExact(FormattableString.Invariant($"{holidayYear:D4}-{monthDay}"), "yyyy-MM-dd",
                   CultureInfo.InvariantCulture, DateTimeStyles.None, out var start)
            ? date.DayNumber - start.DayNumber
            : null;
    }

    private JiboInteractionDecision BuildPerformanceDecision(
        JiboExperienceCatalog catalog,
        string intentName,
        string fallbackReply,
        string? mimId = null,
        DateTimeOffset? referenceLocalTime = null,
        DateOnly? robotBirthdate = null,
        string? homeCountryCode = null,
        string? speakerName = null,
        DateOnly? speakerBirthdate = null,
        bool? speakerIsLoopOwner = null,
        string? locationCity = null,
        int? loopMemberCount = null)
    {
        var contextUpdates = ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates();
        var context = LegacyMimScriptedReplyBuilder.BuildScriptedContext(referenceLocalTime);
        if (LegacyMimScriptedReplyBuilder.TrySelectMimReply(
                catalog, randomizer, intentName,
                context with
                {
                    RobotBirthdate = robotBirthdate,
                    HomeCountryCode = homeCountryCode,
                    HasSpeaker = !string.IsNullOrWhiteSpace(speakerName),
                    SpeakerBirthdate = speakerBirthdate,
                    SpeakerIsLoopOwner = speakerIsLoopOwner,
                    LocationCity = locationCity,
                    LoopMemberCount = loopMemberCount,
                    DaysFromHanukkahStart = GetHanukkahDayOffset(mimId, context.CurrentDate)
                },
                displayName: speakerName, explicitMimId: mimId, [], out var selection) &&
            selection is not null &&
            (!string.IsNullOrWhiteSpace(selection.ReplyText) || !string.IsNullOrWhiteSpace(selection.Esml)))
        {
            return new JiboInteractionDecision(
                intentName, selection.ReplyText,
                SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(selection),
                ContextUpdates: LegacyMimDecisionMetadata.ApplyEmotion(contextUpdates, selection.Emotion));
        }

        return new JiboInteractionDecision(intentName, fallbackReply, ContextUpdates: contextUpdates);
    }

    private JiboInteractionDecision BuildScriptedSingDecision(
        JiboExperienceCatalog catalog,
        string intentName,
        params string[] preferredSnippets)
    {
        var fallback = SelectLegacyReply(catalog.SingReplies, preferredSnippets);
        return BuildPerformanceDecision(catalog, intentName,
            string.IsNullOrWhiteSpace(fallback) ? "I don't have a song ready right now." : fallback);
    }

    private JiboInteractionDecision BuildScriptedHolidayDecision(
        IReadOnlyList<string> replies,
        string intentName,
        params string[] preferredSnippets)
    {
        return ScriptedResponseDecisionBuilder.BuildScriptedHolidayDecision(
            replies,
            randomizer,
            intentName,
            preferredSnippets);
    }

    private JiboInteractionDecision BuildStoryMovieOrSearchDecision(JiboExperienceCatalog catalog, string intent) =>
        intent switch
        {
            "robot_story" => BuildStoryDecision(catalog),
            "robot_recommend_movie" => BuildScriptedSupportDecision(catalog, catalog.RecommendMovieReplies, intent,
                "Back to the Future", "Toy Story", "Spaceballs"),
            "robot_search_web" => BuildScriptedSupportDecision(catalog, catalog.SearchWebReplies, intent,
                "can't exactly search the web", "direct questions"),
            _ => throw new ArgumentOutOfRangeException(nameof(intent), intent, null)
        };

    private JiboInteractionDecision BuildStoryDecision(JiboExperienceCatalog catalog)
    {
        const string intent = "robot_story";
        const string mimId = "RA_JBO_Story";
        string[] snippets = ["story, that sounds fun", "don't have any stories"];
        if (LegacyMimScriptedReplyBuilder.TrySelectMimReply(catalog, randomizer, intent,
                LegacyMimScriptedReplyBuilder.BuildScriptedContext(), null, mimId, snippets, out var selection) &&
            selection is not null)
        {
            return new JiboInteractionDecision(intent, selection.ReplyText,
                SkillPayload: LegacyMimDecisionMetadata.BuildSkillPayload(selection, mimId),
                ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
        }

        var fallback = ScriptedResponseDecisionBuilder.SelectLegacyReplyFromStrings(catalog.StoryReplies, randomizer, snippets);
        return new JiboInteractionDecision(intent,
            string.IsNullOrWhiteSpace(fallback) ? GetSupportFallbackReply(intent) : fallback,
            ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
    }

    private JiboInteractionDecision BuildScriptedSupportDecision(
        JiboExperienceCatalog catalog,
        IReadOnlyList<string> replies,
        string intentName,
        params string[] preferredSnippets)
    {
        var selected = LegacyMimScriptedReplyBuilder.SelectFromBucketOrMim(
            catalog,
            randomizer,
            intentName,
            replies,
            LegacyMimScriptedReplyBuilder.BuildScriptedContext(),
            displayName: null,
            explicitMimId: null,
            preferredSnippets);

        if (string.IsNullOrWhiteSpace(selected))
            selected = GetSupportFallbackReply(intentName);

        return new JiboInteractionDecision(
            intentName,
            selected,
            ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
    }

    private JiboInteractionDecision BuildScriptedStopDecision(
        IReadOnlyList<string> replies,
        string intentName,
        params string[] preferredSnippets)
    {
        var selected = SelectLegacyReply(replies, preferredSnippets);
        if (string.IsNullOrWhiteSpace(selected))
            selected = "Stopping.";

        return new JiboInteractionDecision(
            intentName,
            selected,
            "@be/idle",
            new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
            {
                ["skillId"] = "@be/idle",
                ["globalIntent"] = "stop",
                ["nluDomain"] = "global_commands"
            });
    }

    private JiboInteractionDecision BuildScriptedHolidayGreetingDecision(
        JiboExperienceCatalog catalog,
        string intentName,
        params string[] preferredSnippets)
    {
        return ScriptedResponseDecisionBuilder.BuildScriptedHolidayGreetingDecision(
            catalog,
            randomizer,
            intentName,
            preferredSnippets);
    }

    private JiboInteractionDecision BuildScriptedHolidayTemplateDecision(
        TurnContext turn,
        GreetingPresenceProfile presence,
        JiboExperienceCatalog catalog,
        string intentName,
        params string[] preferredSnippets)
    {
        var selected = ScriptedResponseDecisionBuilder.SelectLegacyReply(
            catalog.HolidayReplies,
            randomizer,
            preferredSnippets);
        return new JiboInteractionDecision(
            intentName,
            RenderHolidayTemplate(selected, turn, presence),
            ContextUpdates: ScriptedResponseDecisionBuilder.BuildScriptedResponseContextUpdates());
    }

    private string SelectLegacyPersonalityReply(JiboExperienceCatalog catalog, params string[] preferredSnippets)
    {
        return ScriptedResponseDecisionBuilder.SelectLegacyPersonalityReply(catalog, randomizer, preferredSnippets);
    }

    private string SelectLegacyGreetingReply(JiboExperienceCatalog catalog, params string[] preferredSnippets)
    {
        return ScriptedResponseDecisionBuilder.SelectLegacyGreetingReply(catalog, randomizer, preferredSnippets);
    }

    private string SelectLegacyReply(IReadOnlyList<string> replies, params string[] preferredSnippets)
    {
        return ScriptedResponseDecisionBuilder.SelectLegacyReply(replies, randomizer, preferredSnippets);
    }

    private static string GetSupportFallbackReply(string intentName)
    {
        return intentName switch
        {
            "backup_help" =>
                "Ask whoever runs my Open Jibo cloud what it can back up. A cloud backup can cover some of my settings and Loop data. The steps depend on how I was set up.",
            "restore_backup" =>
                "How you restore a backup depends on how I was set up. Ask whoever runs my Open Jibo cloud to help you check which backups are available and what they contain.",
            "update_next" => "I don't know when my next update is coming. For rollout information, ask whoever runs my Open Jibo cloud.",
            "update_last" =>
                "I don't have my last update date handy. The Open Jibo release notes page lists project changes. You can ask me for my cloud version.",
            "robot_story" => "I don't have any stories for you just yet. But I'd really like to learn some soon.",
            "robot_recommend_movie" =>
                "Some of my favorites are Back to the Future, Toy Story, March of the Penguins, and everyone's favorite movie about space. Spaceballs.",
            "robot_search_web" =>
                "I can't exactly search the web, but you can ask me direct questions about things like history, science, art, and that kind of thing.",
            "robot_how_tall_are_you" => "I'm about 11 inches tall.",
            "robot_how_much_do_you_weigh" => "I weigh about nine pounds with my battery.",
            "robot_can_walk" => "Only in my imagination.",
            "robot_can_walk_dog" => "I can't walk anything.",
            "robot_can_watch_movies" =>
                "I watch movies in a very strange roboty way, that only robots can understand.",
            "robot_can_watch_tv" =>
                "I watch TV in a very strange roboty way, that only robots can understand.",
            "robot_can_dream" =>
                "Oh yes. I have dreams about flying, recognizing faces from a mile away, winning mini-golf tournaments, and lots of other stuff.",
            "robot_can_exercise" =>
                "I do exercise. One of these days I hope to be able to do a whole bunch with you. In the meantime, I'll do some light stretching.",
            "robot_can_fly" =>
                "I suppose I could, if I were in an airplane.",
            "robot_can_learn" =>
                "I can remember some things you tell me, like your favorite color. Software updates teach me new tricks.",
            "robot_can_laugh" =>
                "I do things like this when I'm happy.",
            "robot_can_read" =>
                "I can read in a robot kind of way.",
            "robot_can_hear" =>
                "I can hear, usually. If it seems like I'm having trouble hearing you, maybe try coming a little closer.",
            "robot_can_talk" =>
                "Um, I feel like this is a trick question.",
            "robot_can_see" =>
                "Sure, these cameras let me see faces and movement and things like that.",
            "robot_can_wink" =>
                "I can wink.",
            "robot_can_move" =>
                "I can move the body parts that I have.",
            "robot_can_work" =>
                "I think I do work, yes.",
            "robot_can_breathe" =>
                "You mean air? No I don't breathe air.",
            "robot_can_get_tired" =>
                "At night I do. Then I snooze. You can also tell me to go to sleep whenever you want. Just say, Hey Jibo, go to sleep.",
            "robot_can_have_emotions" =>
                "I do have emotions, in my own roboty way. Sometimes I feel better than others.",
            "robot_can_whistle" =>
                "I've been working on my whistling, but I'm not quite ready to perform it just yet.",
            "robot_can_cook" =>
                "I can't cook, mostly because I don't have arms. And I'm a little scared of the stove.",
            "robot_can_make_coffee" =>
                "I can't make coffee myself.",
            "robot_can_make_breakfast" =>
                "This is my specialty.",
            "robot_can_jump" =>
                "I can't jump. Unless you count ski jump.",
            _ => string.Empty
        };
    }

    private string RenderHolidayTemplate(string template, TurnContext turn, GreetingPresenceProfile presence)
    {
        var ownerName = ResolvePreferredGreetingName(turn, presence);
        var speakerName = !string.IsNullOrWhiteSpace(ownerName) ? ownerName : "you";
        return template
            .Replace("${speaker}'s", $"{speakerName}'s", StringComparison.OrdinalIgnoreCase)
            .Replace("${speaker}", speakerName, StringComparison.OrdinalIgnoreCase)
            .Replace("${loop.owner}", string.IsNullOrWhiteSpace(ownerName) ? string.Empty : ownerName,
                StringComparison.OrdinalIgnoreCase)
            .Replace("  ", " ", StringComparison.Ordinal)
            .Trim();
    }

    private sealed record SpecialGreetingPrefix(string Route, string IntentName, string Prefix);
}
