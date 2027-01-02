using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Domain.Models;
using Jibo.Cloud.Infrastructure.DependencyInjection;
using Jibo.Cloud.Infrastructure.Persistence;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Jibo.Cloud.Tests.Infrastructure;

public sealed class PersistenceStoreTests
{
    [Fact]
    public void CloudStateStore_FindVisibleIdentityCandidates_PreservesPrecedenceVisibilityAndCap()
    {
        var store = new InMemoryCloudStateStore(new RecordingSnapshotStore());
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "serial-device",
            RobotId = "serial-robot",
            FriendlyName = "serial-shared",
            VerifiedSerialNumber = "serial-shared"
        });
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "friendly-device",
            RobotId = "friendly-robot",
            FriendlyName = "serial-shared"
        });
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "ambiguous-a",
            RobotId = "ambiguous-robot-a",
            FriendlyName = "ambiguous"
        });
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "ambiguous-b",
            RobotId = "ambiguous-robot-b",
            FriendlyName = "ambiguous"
        });
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "ambiguous-c",
            RobotId = "ambiguous-robot-c",
            FriendlyName = "ambiguous"
        });
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "hidden-ambiguous",
            RobotId = "hidden-robot",
            FriendlyName = "ambiguous",
            IsHidden = true
        });
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "archived-ambiguous",
            RobotId = "archived-robot",
            FriendlyName = "ambiguous",
            ArchivedUtc = DateTimeOffset.UtcNow
        });

        var serialCandidates = store.FindVisibleIdentityCandidates("SERIAL-SHARED");
        var ambiguousCandidates = store.FindVisibleIdentityCandidates("ambiguous");

        var serial = Assert.Single(serialCandidates);
        Assert.Equal("serial-device", serial.DeviceId);
        Assert.Equal(["ambiguous-a", "ambiguous-b"], ambiguousCandidates.Select(device => device.DeviceId));
    }

    [Fact]
    public void CloudStateStore_BoundsEphemeralSessionsWithoutRevokingIssuedTokens()
    {
        var store = new InMemoryCloudStateStore(new RecordingSnapshotStore());
        var issuedToken = store.IssueRobotToken("bounded-session-robot");

        for (var index = 0; index < 300; index++)
            store.OpenSession("neo-hub-listen", "bounded-session-robot", $"conn:{index}", "neohub", "/v1/listen");

        var durableToken = store.FindIssuedToken(issuedToken);
        Assert.NotNull(durableToken);
        Assert.NotNull(durableToken.ExpiresUtc);
        Assert.InRange(durableToken.ExpiresUtc.Value - durableToken.CreatedUtc, TimeSpan.FromDays(364), TimeSpan.FromDays(366));
        Assert.Equal(256, store.GetSessions().Count(session =>
            session.Token?.StartsWith("conn:", StringComparison.OrdinalIgnoreCase) == true));
        Assert.Null(store.FindSessionByToken("conn:0"));
        Assert.NotNull(store.FindSessionByToken("conn:299"));
    }

    [Fact]
    public void CloudStateStore_CloseSession_ReleasesDialogStateButPreservesIssuedToken()
    {
        var store = new InMemoryCloudStateStore(new RecordingSnapshotStore());
        var token = store.IssueRobotToken("close-session-robot");
        var active = store.OpenSession("api-socket", "close-session-robot", token, "api", "/v1/socket");
        active.LastTranscript = "transient transcript";

        store.CloseSession(active.SessionId);

        var durable = store.FindSessionByToken(token);
        Assert.NotNull(durable);
        Assert.NotEqual(active.SessionId, durable.SessionId);
        Assert.Null(durable.LastTranscript);
    }

    [Fact]
    public void CloudStateStore_DoesNotPersistEphemeralDialogSessions()
    {
        var persistencePath = Path.Combine(Path.GetTempPath(), $"openjibo-session-split-{Guid.NewGuid():N}.json");
        try
        {
            var first = new InMemoryCloudStateStore(persistencePath);
            first.OpenSession("neo-hub-listen", "runtime-robot", "conn:ephemeral", "neohub", "/v1/listen");
            first.SavePersistedState();

            var reloaded = new InMemoryCloudStateStore(persistencePath);

            Assert.Null(reloaded.FindSessionByToken("conn:ephemeral"));
        }
        finally
        {
            if (File.Exists(persistencePath)) File.Delete(persistencePath);
        }
    }

    [Fact]
    public void CloudStateStore_UpdateDependenciesSurviveSnapshotAndLegacyMissingField()
    {
        var path = Path.Combine(Path.GetTempPath(), $"openjibo-update-deps-{Guid.NewGuid():N}.json");
        try
        {
            var store = new InMemoryCloudStateStore(path);
            var nested = new Dictionary<string, object?> { ["minimum"] = "10.0.18" };
            var supplied = new Dictionary<string, object?> { ["@be/be"] = nested };
            var created = store.CreateUpdate("1.0.0", "1.0.1", null, null, null, "robot", null, supplied);
            nested["minimum"] = "changed";
            supplied.Clear();
            store.SavePersistedState();

            var reloaded = new InMemoryCloudStateStore(path);
            using var dependencies = JsonDocument.Parse(JsonSerializer.Serialize(
                reloaded.GetUpdateFrom("robot", "1.0.0", null)!.Dependencies));
            Assert.Equal("10.0.18", dependencies.RootElement.GetProperty("@be/be")
                .GetProperty("minimum").GetString());

            var legacy = JsonNode.Parse(File.ReadAllText(path))!;
            legacy["Updates"]![0]!.AsObject().Remove("Dependencies");
            File.WriteAllText(path, legacy.ToJsonString());
            var legacyReloaded = new InMemoryCloudStateStore(path);
            Assert.Empty(legacyReloaded.GetUpdateFrom("robot", "1.0.0", null)!.Dependencies);
            Assert.Equal(created.UpdateId, legacyReloaded.ListUpdates("robot").Single().UpdateId);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public void CloudStateStore_PersistsExplicitRobotLinkOutsideEphemeralSession()
    {
        var persistencePath = Path.Combine(Path.GetTempPath(), $"openjibo-identity-link-{Guid.NewGuid():N}.json");
        try
        {
            var first = new InMemoryCloudStateStore(persistencePath);
            first.UpsertDevice(new DeviceRegistration
            {
                DeviceId = "observed-runtime",
                RobotId = "observed-runtime",
                FriendlyName = "Observed Runtime"
            });
            first.UpsertDevice(new DeviceRegistration
            {
                DeviceId = "registered-robot",
                RobotId = "registered-robot",
                FriendlyName = "Registered Robot"
            });
            var session = first.OpenSession("neo-hub-listen", "observed-runtime", "conn:first", "neohub",
                "/v1/listen");
            Assert.True(first.BindSessionToDevice(session.SessionId, "registered-robot"));

            var reloaded = new InMemoryCloudStateStore(persistencePath);
            var reconnect = reloaded.OpenSession("neo-hub-listen", "observed-runtime", "conn:second", "neohub",
                "/v1/listen");

            Assert.Equal("registered-robot", reconnect.Metadata["registeredDeviceId"]);
            Assert.Equal("registered-robot", reconnect.Metadata["registeredRobotId"]);
        }
        finally
        {
            if (File.Exists(persistencePath)) File.Delete(persistencePath);
        }
    }

    [Fact]
    public void AuthenticatedIssuedToken_AutomaticallyAttachesItsRegisteredRobot()
    {
        var store = new InMemoryCloudStateStore();
        var robot = store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "authenticated-robot", RobotId = "robot-authenticated-robot",
            FriendlyName = "Authenticated Robot", RegistrationSource = RobotRegistrationSources.Physical
        });
        var token = store.IssueHubToken(robot.DeviceId);

        var session = store.OpenSession("neo-hub-listen", null, token, "neo-hub", "/v1/listen");

        Assert.Equal(robot.DeviceId, session.DeviceId);
        Assert.Equal(robot.DeviceId, session.Metadata["registeredDeviceId"]?.ToString());
        Assert.Equal(robot.RobotId, session.Metadata["registeredRobotId"]?.ToString());
    }

    [Fact]
    public void BindSessionToDevice_PersistsExplicitInventoryIdentityWithoutReplacingRuntimeIdentity()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "Royal-Current-Sage-Canvas",
            RobotId = "Royal-Current-Sage-Canvas",
            FriendlyName = "OpenJibo Registered Robot"
        });
        var session = store.OpenSession("hub", "5c0b221fdf9d450019c5e254", "hub-test", "neohub", "/v1/listen");

        var linked = store.BindSessionToDevice(session.SessionId, "Royal-Current-Sage-Canvas");

        Assert.True(linked);
        Assert.Equal("5c0b221fdf9d450019c5e254", session.DeviceId);
        Assert.Equal("Royal-Current-Sage-Canvas", session.Metadata["registeredDeviceId"]?.ToString());
        Assert.Contains("\"Action\": \"linked\"", session.Metadata["sessionBindingAudit"]?.ToString());
    }

    [Fact]
    public void BindSessionToDevice_RejectsArchivedRobotRecord()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "Archived-Duplicate",
            RobotId = "Archived-Duplicate",
            IsHidden = true,
            ArchivedUtc = DateTimeOffset.UtcNow
        });
        var session = store.OpenSession("hub", "observed-runtime-id", "hub-archived", "neohub", "/v1/listen");

        Assert.False(store.BindSessionToDevice(session.SessionId, "Archived-Duplicate"));
        Assert.False(session.Metadata.ContainsKey("registeredDeviceId"));
    }

    [Fact]
    public void ClearSessionDeviceBinding_RemovesOnlyTheExplicitInventoryIdentity()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration { DeviceId = "Royal", RobotId = "Royal" });
        var session = store.OpenSession("hub", "runtime-id", "hub-test", "neohub", "/v1/listen");
        Assert.True(store.BindSessionToDevice(session.SessionId, "Royal"));

        var cleared = store.ClearSessionDeviceBinding(session.SessionId);

        Assert.True(cleared);
        Assert.Equal("runtime-id", session.DeviceId);
        Assert.False(session.Metadata.ContainsKey("registeredDeviceId"));
    }

    [Fact]
    public void ClearSessionDeviceBinding_ClearsHistoricalDonorsForSameObservedIdentity()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration { DeviceId = "Royal", RobotId = "Royal" });
        var first = store.OpenSession("hub", "shared-runtime-id", "hub-first", "neohub", "/v1/listen");
        var second = store.OpenSession("hub", "shared-runtime-id", "hub-second", "neohub", "/v1/proactive");
        Assert.True(store.BindSessionToDevice(first.SessionId, "Royal"));
        Assert.True(store.BindSessionToDevice(second.SessionId, "Royal"));

        Assert.True(store.ClearSessionDeviceBinding(second.SessionId));

        Assert.False(first.Metadata.ContainsKey("registeredDeviceId"));
        Assert.False(second.Metadata.ContainsKey("registeredDeviceId"));
        var reconnect = store.OpenSession("hub", "shared-runtime-id", "hub-third", "neohub", "/v1/listen");
        Assert.False(reconnect.Metadata.ContainsKey("registeredDeviceId"));
    }

    [Fact]
    public void ResetRobotIdentityAssociations_RestoresMergeSourcesAndClearsSessionLinks()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration { DeviceId = "source-runtime", RobotId = "robot-source-runtime" });
        store.UpsertDevice(new DeviceRegistration { DeviceId = "target", RobotId = "Royal-Current-Sage-Canvas" });
        var session = store.OpenSession("hub", "source-runtime", "conn:source", "neohub", "/v1/listen");
        store.MergeRobotRecords("source-runtime", "target");

        var preview = store.PreviewRobotIdentityCleanup();
        Assert.Equal(1, preview.MergeRelationshipCount);
        Assert.Equal(1, preview.ExplicitSessionBindingCount);

        var result = store.ResetRobotIdentityAssociations();

        Assert.Equal(1, result.RestoredRobotRecords);
        Assert.Equal(1, result.ClearedSessionBindings);
        var restored = store.GetDevices().Single(device => device.DeviceId == "source-runtime");
        Assert.False(restored.IsHidden);
        Assert.Null(restored.ArchivedUtc);
        Assert.False(restored.HostMappings.ContainsKey("openjibo.mergedIntoDeviceId"));
        Assert.False(session.Metadata.ContainsKey("registeredDeviceId"));
    }

    [Fact]
    public void MergeRobotRecordsForAdministration_RejectsHiddenRecordsWithoutMutation()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "hidden-source", RobotId = "hidden-source", IsHidden = true
        });
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "visible-target", RobotId = "visible-target"
        });

        Assert.Throws<InvalidOperationException>(() =>
            store.MergeRobotRecordsForAdministration("hidden-source", "visible-target"));

        var source = store.GetDevicesForAdministration().Single(device => device.DeviceId == "hidden-source");
        Assert.True(source.IsHidden);
        Assert.Null(source.ArchivedUtc);
        Assert.False(source.HostMappings.ContainsKey("openjibo.mergedIntoDeviceId"));
    }

    [Fact]
    public void MergeRobotRecordsForAdministration_RejectsStaleSessionPreconditionWithoutMutation()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration { DeviceId = "stale-session-source", RobotId = "stale-session-source" });
        store.UpsertDevice(new DeviceRegistration { DeviceId = "stale-session-target", RobotId = "stale-session-target" });
        var session = store.OpenSession("hub", "stale-session-source", "conn:stale-session", "neohub", "/v1/listen");

        Assert.Throws<InvalidOperationException>(() => store.MergeRobotRecordsForAdministration(
            "stale-session-source", "stale-session-target",
            new RobotMergePrecondition([], [])));

        var source = store.GetDevicesForAdministration().Single(device => device.DeviceId == "stale-session-source");
        Assert.False(source.IsHidden);
        Assert.Null(source.ArchivedUtc);
        Assert.False(source.HostMappings.ContainsKey("openjibo.mergedIntoDeviceId"));
        Assert.Equal("stale-session-source", session.DeviceId);
        Assert.Equal("stale-session-source", store.GetSessions()
            .Single(item => item.SessionId == session.SessionId).DeviceId);
    }

    [Fact]
    public void MergeRobotRecordsForAdministration_RejectsStaleCredentialPreconditionWithoutMutation()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration { DeviceId = "stale-credential-source", RobotId = "stale-credential-source" });
        store.UpsertDevice(new DeviceRegistration { DeviceId = "stale-credential-target", RobotId = "stale-credential-target" });
        store.BindAwsCredentialFingerprint("stale-credential-source", "0123456789abcdef", "test");

        Assert.Throws<InvalidOperationException>(() => store.MergeRobotRecordsForAdministration(
            "stale-credential-source", "stale-credential-target",
            new RobotMergePrecondition([], ["fedcba9876543210"])));

        var source = store.GetDevicesForAdministration().Single(device => device.DeviceId == "stale-credential-source");
        Assert.False(source.IsHidden);
        Assert.Null(source.ArchivedUtc);
        Assert.False(source.HostMappings.ContainsKey("openjibo.mergedIntoDeviceId"));
        Assert.Equal("stale-credential-source", store.FindDeviceByAwsCredentialFingerprint("0123456789abcdef")!.DeviceId);
    }

    [Fact]
    public void Reconnect_ReinheritsExplicitSessionBindingForSameRuntimeIdentity()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "Royal-Current-Sage-Canvas",
            RobotId = "Royal-Current-Sage-Canvas",
            FriendlyName = "Royal-Current-Sage-Canvas"
        });

        var first = store.OpenSession("hub", "observed-runtime-id", "hub-first", "neohub", "/v1/listen");
        Assert.True(store.BindSessionToDevice(first.SessionId, "Royal-Current-Sage-Canvas"));

        var reconnect = store.OpenSession("hub", null, "conn:reconnect", "neohub", "/v1/listen");
        reconnect.DeviceId = "observed-runtime-id"; // CONTEXT binds the runtime identity.
        store.ReinheritDialogMetadata(reconnect);

        Assert.Equal("observed-runtime-id", reconnect.DeviceId);
        Assert.Equal("Royal-Current-Sage-Canvas", reconnect.Metadata["registeredDeviceId"]?.ToString());
    }

    [Fact]
    public void RuntimeVersionRefreshPreservesInactiveDevice()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "inactive-version-refresh",
            RobotId = "robot-inactive-version-refresh",
            IsActive = false
        });

        var refreshed = store.GetOrCreateDevice("inactive-version-refresh", "1.9.2", null);
        Assert.Equal("1.9.2", refreshed.FirmwareVersion);
        Assert.False(refreshed.IsActive);
    }

    [Fact]
    public void IssuedRobotToken_ReinheritsExplicitBindingForObservedRuntimeIdentity()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "observed-runtime-id",
            RobotId = "observed-runtime-id",
            FriendlyName = "Observed runtime"
        });
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "canonical-robot",
            RobotId = "Canonical-Robot",
            FriendlyName = "Canonical robot"
        });

        var first = store.OpenSession("hub", "observed-runtime-id", "conn:first", "neohub", "/v1/listen");
        Assert.True(store.BindSessionToDevice(first.SessionId, "canonical-robot"));

        var token = store.IssueRobotToken("observed-runtime-id");
        var issued = Assert.IsType<CloudSession>(store.FindSessionByToken(token));

        Assert.Equal("observed-runtime-id", issued.DeviceId);
        Assert.Equal("canonical-robot", issued.Metadata["registeredDeviceId"]?.ToString());
        Assert.Equal("Canonical-Robot", issued.Metadata["registeredRobotId"]?.ToString());
    }

    [Fact]
    public void Reconnect_DoesNotReinheritBindingToArchivedRobot()
    {
        var store = new InMemoryCloudStateStore();
        store.UpsertDevice(new DeviceRegistration
        {
            DeviceId = "Archived-Duplicate",
            RobotId = "Archived-Duplicate",
            FriendlyName = "Archived-Duplicate",
            IsHidden = true,
            ArchivedUtc = DateTimeOffset.UtcNow
        });
        var first = store.OpenSession("hub", "observed-runtime-id", "hub-first", "neohub", "/v1/listen");
        Assert.False(store.BindSessionToDevice(first.SessionId, "Archived-Duplicate"));

        // Simulate a historical session loaded with an old binding.
        first.Metadata["registeredDeviceId"] = "Archived-Duplicate";
        var reconnect = store.OpenSession("hub", null, "conn:reconnect", "neohub", "/v1/listen");
        reconnect.DeviceId = "observed-runtime-id";
        store.ReinheritDialogMetadata(reconnect);

        Assert.False(reconnect.Metadata.ContainsKey("registeredDeviceId"));
    }

    [Fact]
    public void SnapshotStoreFactory_DefaultsToFileBackend()
    {
        var factory = new PersistenceSnapshotStoreFactory();

        var store = factory.Create(Path.Combine(Path.GetTempPath(), $"factory-{Guid.NewGuid():N}.json"),
            PersistenceBackendKind.File, "sample-snapshot");

        Assert.Equal("JsonFileSnapshotStore", store.GetType().Name);
    }

    [Fact]
    public void SnapshotStoreFactory_AzureBackendIsExplicitlyUnavailable()
    {
        var factory = new PersistenceSnapshotStoreFactory();

        Assert.Throws<InvalidOperationException>(() =>
            factory.Create(Path.Combine(Path.GetTempPath(), $"factory-{Guid.NewGuid():N}.json"),
                PersistenceBackendKind.AzureSql, "sample-snapshot"));
    }

    [Fact]
    public void SnapshotStoreFactory_CanCreateSqliteBackend()
    {
        var factory = new PersistenceSnapshotStoreFactory();
        var databasePath = Path.Combine(Path.GetTempPath(), $"factory-{Guid.NewGuid():N}.db");

        var store = factory.Create(
            null,
            PersistenceBackendKind.Sqlite,
            "sample-snapshot",
            $"Data Source={databasePath}");

        Assert.Equal("SqliteSnapshotStore", store.GetType().Name);
    }

    [Fact]
    public void PersonalMemoryStore_CanUseAlternateSnapshotBackend()
    {
        var backend = new RecordingSnapshotStore();
        var store = new InMemoryPersonalMemoryStore(backend);
        var scope = new PersonalMemoryTenantScope("acct-b", "loop-b", "device-b", "person-b");

        store.SetName(scope, "Alt Backend");

        Assert.Single(backend.Saves);
        Assert.Equal("Alt Backend", store.GetName(scope));
        Assert.Equal("1", store.GetPersistenceStateInfo().SchemaVersion);
    }

    [Fact]
    public void CloudStateStore_CanUseAlternateSnapshotBackend()
    {
        var backend = new RecordingSnapshotStore();
        var store = new InMemoryCloudStateStore(backend);

        store.CreateMedia("openjibo-default-loop", "backend-photo", "image", "photo-ref", false, null);

        Assert.Single(backend.Saves);
        Assert.Contains(store.ListMedia(), item => item.Path == "backend-photo");
        Assert.Equal("1", store.GetPersistenceStateInfo().SchemaVersion);
    }

    [Fact]
    public void CloudStateStore_BackupsDoNotEmbedPriorBackups()
    {
        var persistencePath = Path.Combine(Path.GetTempPath(), $"openjibo-backup-growth-{Guid.NewGuid():N}.json");

        try
        {
            var store = new InMemoryCloudStateStore(persistencePath);
            store.CreateBackup("openjibo-default-loop", "first");
            store.CreateMedia("openjibo-default-loop", "between-backups", "image", "photo-ref", false, null);
            store.CreateBackup("openjibo-default-loop", "second");

            using var persistedState = JsonDocument.Parse(File.ReadAllText(persistencePath));
            var backups = persistedState.RootElement.GetProperty("Backups");
            Assert.Equal(2, backups.GetArrayLength());
            foreach (var backup in backups.EnumerateArray())
            {
                using var backupSnapshot = JsonDocument.Parse(backup.GetProperty("SnapshotJson").GetString()!);
                Assert.Empty(backupSnapshot.RootElement.GetProperty("Backups").EnumerateArray());
            }
        }
        finally
        {
            if (File.Exists(persistencePath)) File.Delete(persistencePath);
        }
    }

    [Fact]
    public void CloudStateStore_CompactsRecursiveLegacyBackupsWhenLoading()
    {
        var persistencePath = Path.Combine(Path.GetTempPath(), $"openjibo-backup-compact-{Guid.NewGuid():N}.json");

        try
        {
            var store = new InMemoryCloudStateStore(persistencePath);
            store.CreateBackup("openjibo-default-loop", "legacy");

            var persistedJson = File.ReadAllText(persistencePath);
            var legacyState = JsonNode.Parse(persistedJson)!.AsObject();
            legacyState["Backups"]!.AsArray()[0]!["SnapshotJson"] = persistedJson;
            File.WriteAllText(persistencePath, legacyState.ToJsonString());

            _ = new InMemoryCloudStateStore(persistencePath);

            using var compactedState = JsonDocument.Parse(File.ReadAllText(persistencePath));
            var compactedPayload = compactedState.RootElement.GetProperty("Backups")[0]
                .GetProperty("SnapshotJson").GetString()!;
            using var compactedBackup = JsonDocument.Parse(compactedPayload);
            Assert.Empty(compactedBackup.RootElement.GetProperty("Backups").EnumerateArray());
        }
        finally
        {
            if (File.Exists(persistencePath)) File.Delete(persistencePath);
        }
    }

    [Fact]
    public void CloudStateStore_BootstrapRobot_DoesNotUsePlaceholderSerialNumber()
    {
        var store = new InMemoryCloudStateStore();
        var robot = store.GetRobot();

        Assert.False(string.IsNullOrWhiteSpace(robot.DeviceId));
        Assert.NotEqual("my-robot-serial-number", robot.DeviceId);
        Assert.StartsWith("openjibo-bootstrap-", robot.DeviceId, StringComparison.Ordinal);
        Assert.Equal(robot.DeviceId, robot.RobotId);
    }

    [Fact]
    public void CloudStateStore_DoesNotArchivePlaceholderRobotRecordsFromObservedSessionTraffic()
    {
        var persistencePath = Path.Combine(Path.GetTempPath(),
            $"openjibo-cloud-placeholder-repair-{Guid.NewGuid():N}.json");

        try
        {
            var placeholderId = "5c0b221fdf9d450019c5e254";
            var verifiedId = "Royal-Current-Sage-Canvas";

            var firstStore = new InMemoryCloudStateStore(persistencePath);
            firstStore.UpsertDevice(new DeviceRegistration
            {
                DeviceId = placeholderId,
                RobotId = $"robot-{placeholderId}",
                FriendlyName = "OpenJibo Registered Robot",
                RegistrationSource = RobotRegistrationSources.Unknown
            });
            firstStore.UpsertDevice(new DeviceRegistration
            {
                DeviceId = verifiedId,
                RobotId = verifiedId,
                FriendlyName = verifiedId,
                RegistrationSource = RobotRegistrationSources.Physical
            });

            var session = firstStore.OpenSession("hub", placeholderId, "repair-session", "neohub", "/v1/listen");
            Assert.True(firstStore.BindSessionToDevice(session.SessionId, verifiedId));
            firstStore.SavePersistedState();

            var firstInfo = firstStore.GetPersistenceStateInfo();
            Assert.NotNull(firstInfo.LastSavedUtc);

            var secondStore = new InMemoryCloudStateStore(persistencePath);
            var secondInfo = secondStore.GetPersistenceStateInfo();
            var repairedDevices = secondStore.GetDevices();
            var repairedPlaceholder = Assert.Single(repairedDevices, device => device.DeviceId == placeholderId);
            var repairedVerified = Assert.Single(repairedDevices, device => device.DeviceId == verifiedId);

            Assert.Equal(firstInfo.Revision, secondInfo.Revision);
            Assert.False(repairedPlaceholder.IsHidden);
            Assert.Null(repairedPlaceholder.ArchivedUtc);
            Assert.False(repairedVerified.IsHidden);
            Assert.Null(repairedVerified.ArchivedUtc);

            var thirdStore = new InMemoryCloudStateStore(persistencePath);
            var thirdInfo = thirdStore.GetPersistenceStateInfo();
            var persistedPlaceholder = Assert.Single(thirdStore.GetDevices(), device => device.DeviceId == placeholderId);

            Assert.Equal(secondInfo.Revision, thirdInfo.Revision);
            Assert.False(persistedPlaceholder.IsHidden);
            Assert.Null(persistedPlaceholder.ArchivedUtc);
        }
        finally
        {
            if (File.Exists(persistencePath)) File.Delete(persistencePath);
        }
    }

    [Fact]
    public void PersonalMemoryStore_RoundTripsStateAndRevision()
    {
        var persistencePath = Path.Combine(Path.GetTempPath(), $"openjibo-personal-memory-{Guid.NewGuid():N}.json");

        try
        {
            var scope = new PersonalMemoryTenantScope("acct-a", "loop-a", "device-a", "person-a");

            var firstStore = new InMemoryPersonalMemoryStore(persistencePath);
            firstStore.SetName(scope, "Jibo Friend");
            firstStore.SetBirthday(scope, "May 17");
            firstStore.SetPreference(scope, "color", "blue");
            firstStore.SetImportantDate(scope, "anniversary", "June 1");
            firstStore.SetAffinity(scope, "pizza", PersonalAffinity.Like);
            firstStore.AddListItem(scope, "groceries", "milk");
            firstStore.SavePersistedState();

            var firstInfo = firstStore.GetPersistenceStateInfo();
            Assert.Equal("1", firstInfo.SchemaVersion);
            Assert.True(firstInfo.Revision > 0);
            Assert.NotNull(firstInfo.LastSavedUtc);

            var secondStore = new InMemoryPersonalMemoryStore(persistencePath);
            var secondInfo = secondStore.GetPersistenceStateInfo();
            Assert.Equal(firstInfo.Revision, secondInfo.Revision);
            Assert.Equal("Jibo Friend", secondStore.GetName(scope));
            Assert.Equal("May 17", secondStore.GetBirthday(scope));
            Assert.Equal("blue", secondStore.GetPreference(scope, "color"));
            Assert.Equal("June 1", secondStore.GetImportantDate(scope, "anniversary"));
            Assert.Equal(PersonalAffinity.Like, secondStore.GetAffinity(scope, "pizza"));
            Assert.Contains("milk", secondStore.GetListItems(scope, "groceries"));
        }
        finally
        {
            if (File.Exists(persistencePath)) File.Delete(persistencePath);
        }
    }

    [Fact]
    public void CloudStateStore_RoundTripsTopologyAndContentState()
    {
        var persistencePath = Path.Combine(Path.GetTempPath(), $"openjibo-cloud-state-{Guid.NewGuid():N}.json");

        try
        {
            var firstStore = new InMemoryCloudStateStore(persistencePath);
            var update = firstStore.CreateUpdate("1.0.0", "1.0.1", "Bug fix", null, 42, "robot", null, null);
            var media = firstStore.CreateMedia("openjibo-default-loop", "persisted-photo", "image", "photo-ref", false,
                new Dictionary<string, object?> { ["note"] = "roundtrip" });
            var commute = firstStore.UpsertCommuteProfile(new CommuteProfileRecord
            {
                LoopId = "openjibo-default-loop",
                Mode = "driving",
                WorkHour = 8,
                WorkMinute = 30,
                TypicalDurationMinutes = 25
            });
            var calendarEvent = firstStore.UpsertCalendarEvent(new CalendarEventRecord
            {
                LoopId = "openjibo-default-loop",
                Summary = "Report review",
                TimeLabel = "at 6:00 p.m.",
                Date = DateOnly.FromDateTime(DateTime.UtcNow)
            });
            var greetingPresence = firstStore.UpsertGreetingPresence(new GreetingPresenceRecord
            {
                LoopId = "openjibo-default-loop",
                PersonId = "person-1",
                SpeakerId = "person-1",
                PreferredName = "Jake",
                LastSeenUtc = DateTimeOffset.UtcNow.AddMinutes(-5),
                LastGreetedUtc = DateTimeOffset.UtcNow.AddMinutes(-4),
                LastGreetingRoute = "ProactiveGreeting",
                LastGreetingIntent = "proactive_greeting"
            });
            var loopMember = firstStore.AddLoopMember("openjibo-default-loop", null, "family@example.com", "Family",
                "Tester", null, null, false, "adult");
            var enrolledMember = firstStore.SetMemberEnrollment("openjibo-default-loop", loopMember.Id, true, true);
            var recognitionObservation = firstStore.RecordRecognitionObservation("openjibo-default-loop",
                enrolledMember.Id, "Face", "Recognized", 0.93, "conversion-video-smoke");
            var sessionToken = firstStore.IssueRobotToken("robot-123");
            var device = firstStore.GetOrCreateDevice("robot-123", "3.2.1", "4.5.6");
            firstStore.SavePersistedState();

            var firstInfo = firstStore.GetPersistenceStateInfo();
            Assert.Equal("1", firstInfo.SchemaVersion);
            Assert.True(firstInfo.Revision > 0);
            Assert.NotNull(firstInfo.LastSavedUtc);

            var secondStore = new InMemoryCloudStateStore(persistencePath);
            var secondInfo = secondStore.GetPersistenceStateInfo();
            Assert.Equal(firstInfo.Revision, secondInfo.Revision);
            Assert.Contains(secondStore.ListUpdates("robot"), item => item.UpdateId == update.UpdateId);
            Assert.Contains(secondStore.ListMedia(), item => item.Path == media.Path);
            Assert.Contains(secondStore.GetCommuteProfiles("openjibo-default-loop"),
                item => item.Id == commute.Id && item.Mode == commute.Mode);
            Assert.Contains(secondStore.GetCalendarEvents("openjibo-default-loop"),
                item => item.Id == calendarEvent.Id && item.Summary == calendarEvent.Summary);
            Assert.Contains(secondStore.GetGreetingPresences("openjibo-default-loop"),
                item => item.PersonId == greetingPresence.PersonId &&
                        item.PreferredName == greetingPresence.PreferredName &&
                        item.LastGreetingRoute == greetingPresence.LastGreetingRoute);
            var persistedMember = Assert.Single(secondStore.GetLoopMembers("openjibo-default-loop"),
                item => item.Id == enrolledMember.Id);
            Assert.True(persistedMember.FaceEnrolled);
            Assert.True(persistedMember.VoiceEnrolled);
            var persistedObservation = Assert.Single(secondStore.GetRecognitionObservations("openjibo-default-loop"),
                item => item.ObservationId == recognitionObservation.ObservationId);
            Assert.Equal(enrolledMember.Id, persistedObservation.MemberId);
            Assert.Equal("face", persistedObservation.Modality);
            Assert.Equal("recognized", persistedObservation.Outcome);
            Assert.Equal("conversion-video-smoke", persistedObservation.Source);
            Assert.NotNull(secondStore.FindSessionByToken(sessionToken));
            Assert.Equal("3.2.1", secondStore.GetOrCreateDevice(device.DeviceId, null, null).FirmwareVersion);
            Assert.NotEmpty(secondStore.GetPeople());
            Assert.NotEmpty(secondStore.GetLoops());
        }
        finally
        {
            if (File.Exists(persistencePath)) File.Delete(persistencePath);
        }
    }

    [Fact]
    public void CloudStateStore_AllowsMultipleRobotsForSingleAccount()
    {
        var persistencePath =
            Path.Combine(Path.GetTempPath(), $"openjibo-cloud-multiple-robots-{Guid.NewGuid():N}.json");

        try
        {
            var firstStore = new InMemoryCloudStateStore(persistencePath);
            var account = firstStore.GetAccount();
            var loop = Assert.Single(firstStore.GetLoops(),
                candidate => candidate.OwnerAccountId == account.AccountId);

            var kitchenRobot = firstStore.GetOrCreateDevice("BOJW-KITCHEN-0001", "1.9.2", "1.0.20");
            var officeRobot = firstStore.GetOrCreateDevice("BOJW-OFFICE-0002", "1.9.2", "1.0.20");

            firstStore.AddLoopMember(loop.LoopId, kitchenRobot.RobotId, null, "Kitchen", "Jibo", null, null,
                false, "robot");
            firstStore.AddLoopMember(loop.LoopId, officeRobot.RobotId, null, "Office", "Jibo", null, null,
                false, "robot");
            firstStore.SavePersistedState();

            var secondStore = new InMemoryCloudStateStore(persistencePath);
            var persistedAccount = secondStore.GetAccount();
            var persistedLoop = Assert.Single(secondStore.GetLoops(),
                candidate => candidate.OwnerAccountId == persistedAccount.AccountId);
            var robotMembers = secondStore.GetLoopMembers(persistedLoop.LoopId)
                .Where(member => member.Type == "robot")
                .ToArray();

            Assert.Equal(account.AccountId, persistedAccount.AccountId);
            Assert.NotNull(secondStore.FindDeviceByFriendlyId(kitchenRobot.DeviceId));
            Assert.NotNull(secondStore.FindDeviceByFriendlyId(officeRobot.DeviceId));
            Assert.Contains(robotMembers, member => member.AccountId == kitchenRobot.RobotId);
            Assert.Contains(robotMembers, member => member.AccountId == officeRobot.RobotId);
            Assert.True(robotMembers.Select(member => member.AccountId).Distinct().Count() >= 2);
        }
        finally
        {
            if (File.Exists(persistencePath)) File.Delete(persistencePath);
        }
    }

    [Fact]
    public void CloudStateStore_RehydratesDefaultLoopWhenSnapshotLoopsAreMissing()
    {
        var persistencePath = Path.Combine(Path.GetTempPath(), $"openjibo-cloud-empty-loops-{Guid.NewGuid():N}.json");

        try
        {
            File.WriteAllText(persistencePath, """
                                               {
                                                 "SchemaVersion": "1",
                                                 "Revision": 7,
                                                 "Loops": []
                                               }
                                               """);

            var store = new InMemoryCloudStateStore(persistencePath);

            Assert.NotEmpty(store.GetLoops());
            Assert.Equal("openjibo-default-loop", store.GetLoops()[0].LoopId);
            Assert.NotEmpty(store.GetPeople());
        }
        finally
        {
            if (File.Exists(persistencePath)) File.Delete(persistencePath);
        }
    }

    [Fact]
    public void AddOpenJiboCloud_SeedsConfiguredOwnerNameIntoCloudState()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openjibo-owner-name-{Guid.NewGuid():N}");
        var statePath = Path.Combine(root, "cloud-state.json");
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:State:PersistencePath"] = statePath,
                ["OpenJibo:OwnerFirstName"] = "Jacob",
                ["OpenJibo:OwnerLastName"] = "Dubin"
            })
            .Build();

        Directory.CreateDirectory(root);

        var services = new ServiceCollection();
        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        var cloudStateStore = provider.GetRequiredService<ICloudStateStore>();

        Assert.Equal("Jacob", cloudStateStore.GetAccount().FirstName);
        Assert.Equal("Dubin", cloudStateStore.GetAccount().LastName);
        Assert.Contains(cloudStateStore.GetPeople(), person =>
            person.IsPrimary &&
            person is { DisplayName: "Jacob Dubin", Alias: "Jacob" });
    }

    [Fact]
    public void AddOpenJiboCloud_FailsFastWhenLocalWhisperDependenciesAreMissing()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:Stt:EnableLocalWhisperCpp"] = "true",
                ["OpenJibo:Stt:FfmpegPath"] = @"Z:\definitely-missing\ffmpeg.exe",
                ["OpenJibo:Stt:WhisperCliPath"] = @"Z:\definitely-missing\whisper-cli.exe",
                ["OpenJibo:Stt:WhisperModelPath"] = @"Z:\definitely-missing\ggml-base.en.bin"
            })
            .Build();

        var services = new ServiceCollection();

        var ex = Assert.Throws<InvalidOperationException>(() => services.AddOpenJiboCloud(configuration));

        Assert.Contains("buffered-audio STT", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OpenJibo:Stt:FfmpegPath", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OpenJibo:Stt:WhisperCliPath", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OpenJibo:Stt:WhisperModelPath", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void AddOpenJiboCloud_AutoDerivesSqliteConnectionStringsFromPersistencePaths()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openjibo-sqlite-bootstrap-{Guid.NewGuid():N}");
        var statePath = Path.Combine(root, "cloud-state.json");
        var personalMemoryPath = Path.Combine(root, "personal-memory.json");

        Directory.CreateDirectory(root);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:State:Backend"] = "Sqlite",
                ["OpenJibo:State:PersistencePath"] = statePath,
                ["OpenJibo:PersonalMemory:Backend"] = "Sqlite",
                ["OpenJibo:PersonalMemory:PersistencePath"] = personalMemoryPath
            })
            .Build();

        var services = new ServiceCollection();
        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        var cloudStateStore = provider.GetRequiredService<ICloudStateStore>();
        var personalMemoryStore = provider.GetRequiredService<IPersonalMemoryStore>();

        cloudStateStore.CreateUpdate("1.0.0", "1.0.1", "Bootstrap smoke", null, 10, "robot", null, null);
        personalMemoryStore.SetName(new PersonalMemoryTenantScope("acct-sqlite", "loop-sqlite", "device-sqlite"),
            "SQLite Bootstrap");

        Assert.True(File.Exists(Path.ChangeExtension(statePath, ".db")));
        Assert.True(File.Exists(Path.ChangeExtension(personalMemoryPath, ".db")));
    }

    [Fact]
    public void AddOpenJiboCloud_PostgreSqlStateRegistersOnlyNormalizedSingletonStateServices()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:State:Backend"] = "PostgreSql",
                ["OpenJibo:State:ConnectionString"] =
                    "Host=localhost;Database=openjibo_di_test;Username=openjibo;Password=test",
                ["OpenJibo:State:PostgreSql:MaxPoolSize"] = "11"
            })
            .Build();
        var services = new ServiceCollection();

        services.AddOpenJiboCloud(configuration);

        var stateDescriptor = Assert.Single(services, item => item.ServiceType == typeof(ICloudStateStore));
        Assert.Equal(ServiceLifetime.Singleton, stateDescriptor.Lifetime);
        Assert.NotNull(stateDescriptor.ImplementationFactory);
        Assert.DoesNotContain(services, item =>
            item.ServiceType == typeof(ICloudStateStore) &&
            item.ImplementationType == typeof(InMemoryCloudStateStore));
        Assert.Contains(services, item =>
            item.ServiceType == typeof(PostgreSqlCloudStateDataSource) &&
            item.Lifetime == ServiceLifetime.Singleton);
        Assert.Contains(services, item =>
            item.ServiceType == typeof(ICloudStateSecretProtector) &&
            item.Lifetime == ServiceLifetime.Singleton);
        Assert.Contains(services, item =>
            item.ServiceType == typeof(IBackupPayloadStore) &&
            item.ImplementationType == typeof(MediaContentBackupPayloadStore) &&
            item.Lifetime == ServiceLifetime.Singleton);

        using var provider = services.BuildServiceProvider();
        var first = provider.GetRequiredService<PostgreSqlCloudStateDataSource>();
        var second = provider.GetRequiredService<PostgreSqlCloudStateDataSource>();
        Assert.Same(first, second);
        Assert.Equal(11, new NpgsqlConnectionStringBuilder(first.Value.ConnectionString).MaxPoolSize);
    }

    [Fact]
    public void AddOpenJiboCloud_ReplayObservationIsDisabledByDefault()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:State:Backend"] = "PostgreSql",
                ["OpenJibo:State:ConnectionString"] =
                    "Host=localhost;Database=openjibo_di_test;Username=openjibo;Password=test",
                ["OpenJibo:Security:SigV4ReplayHmacKey"] =
                    Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<NullAwsSigV4ReplayObservationPublisher>(
            provider.GetRequiredService<IAwsSigV4ReplayObservationPublisher>());
    }

    [Fact]
    public void AddOpenJiboCloud_EnablesBoundedReplayPublisherOnlyForPostgreSqlWithValidKey()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:State:Backend"] = "PostgreSql",
                ["OpenJibo:State:ConnectionString"] =
                    "Host=localhost;Database=openjibo_di_test;Username=openjibo;Password=test",
                ["OpenJibo:Security:SigV4ReplayObservation:Enabled"] = "true",
                ["OpenJibo:Security:SigV4ReplayObservation:ConnectionString"] =
                    "Host=localhost;Database=openjibo_di_test;Username=replay_observer;Password=test",
                ["OpenJibo:Security:SigV4ReplayHmacKey"] =
                    Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<AwsSigV4ReplayObservationPublisher>(
            provider.GetRequiredService<IAwsSigV4ReplayObservationPublisher>());
        Assert.IsType<PostgreSqlAwsSigV4ReplayObservationStore>(
            provider.GetRequiredService<IAwsSigV4ReplayObservationStore>());
        var dataSource = provider.GetRequiredService<PostgreSqlAwsSigV4ReplayDataSource>();
        var builder = new NpgsqlConnectionStringBuilder(dataSource.Value.ConnectionString);
        Assert.Equal("replay_observer", builder.Username);
        Assert.Equal(1, builder.MaxPoolSize);
    }

    [Fact]
    public void AddOpenJiboCloud_InvalidReplayKeyFailsOpenToNullPublisher()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:State:Backend"] = "PostgreSql",
                ["OpenJibo:State:ConnectionString"] =
                    "Host=localhost;Database=openjibo_di_test;Username=openjibo;Password=test",
                ["OpenJibo:Security:SigV4ReplayObservation:Enabled"] = "true",
                ["OpenJibo:Security:SigV4ReplayHmacKey"] = "not-a-32-byte-key"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<NullAwsSigV4ReplayObservationPublisher>(
            provider.GetRequiredService<IAwsSigV4ReplayObservationPublisher>());
    }

    [Theory]
    [InlineData("not-a-valid-key", "2")]
    [InlineData(null, "2")]
    [InlineData("valid", null)]
    [InlineData("valid", "1")]
    public void AddOpenJiboCloud_InvalidPreviousReplayKeyDisablesWholeObserver(
        string? previousKey,
        string? previousVersion)
    {
        var currentKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        if (previousKey == "valid")
            previousKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:Security:SigV4ReplayObservation:Enabled"] = "true",
                ["OpenJibo:Security:SigV4ReplayObservation:ConnectionString"] =
                    "Host=localhost;Database=openjibo_di_test;Username=replay_observer;Password=test",
                ["OpenJibo:Security:SigV4ReplayHmacKey"] = currentKey,
                ["OpenJibo:Security:SigV4ReplayObservation:KeyVersion"] = "1",
                ["OpenJibo:Security:SigV4ReplayObservation:PreviousHmacKey"] = previousKey,
                ["OpenJibo:Security:SigV4ReplayObservation:PreviousKeyVersion"] = previousVersion
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<NullAwsSigV4ReplayObservationPublisher>(
            provider.GetRequiredService<IAwsSigV4ReplayObservationPublisher>());
    }

    [Fact]
    public void AddOpenJiboCloud_AcceptsCompletePreviousReplayKeyPair()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:Security:SigV4ReplayObservation:Enabled"] = "true",
                ["OpenJibo:Security:SigV4ReplayObservation:ConnectionString"] =
                    "Host=localhost;Database=openjibo_di_test;Username=replay_observer;Password=test",
                ["OpenJibo:Security:SigV4ReplayHmacKey"] =
                    Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ["OpenJibo:Security:SigV4ReplayObservation:KeyVersion"] = "2",
                ["OpenJibo:Security:SigV4ReplayObservation:PreviousHmacKey"] =
                    Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)),
                ["OpenJibo:Security:SigV4ReplayObservation:PreviousKeyVersion"] = "1"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<AwsSigV4ReplayObservationPublisher>(
            provider.GetRequiredService<IAwsSigV4ReplayObservationPublisher>());
    }

    [Fact]
    public void AddOpenJiboCloud_SameReplayKeyMaterialDisablesWholeObserver()
    {
        var key = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:Security:SigV4ReplayObservation:Enabled"] = "true",
                ["OpenJibo:Security:SigV4ReplayObservation:ConnectionString"] =
                    "Host=localhost;Database=openjibo_di_test;Username=replay_observer;Password=test",
                ["OpenJibo:Security:SigV4ReplayHmacKey"] = key,
                ["OpenJibo:Security:SigV4ReplayObservation:KeyVersion"] = "2",
                ["OpenJibo:Security:SigV4ReplayObservation:PreviousHmacKey"] = key,
                ["OpenJibo:Security:SigV4ReplayObservation:PreviousKeyVersion"] = "1"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<NullAwsSigV4ReplayObservationPublisher>(
            provider.GetRequiredService<IAwsSigV4ReplayObservationPublisher>());
    }

    [Fact]
    public void AddOpenJiboCloud_EnabledReplayObservationNeverFallsBackToStateConnection()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:State:Backend"] = "PostgreSql",
                ["OpenJibo:State:ConnectionString"] =
                    "Host=localhost;Database=openjibo_di_test;Username=broad_state;Password=test",
                ["OpenJibo:Security:SigV4ReplayObservation:Enabled"] = "true",
                ["OpenJibo:Security:SigV4ReplayHmacKey"] =
                    Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<NullAwsSigV4ReplayObservationPublisher>(
            provider.GetRequiredService<IAwsSigV4ReplayObservationPublisher>());
        Assert.Null(provider.GetService<PostgreSqlAwsSigV4ReplayDataSource>());
    }

    [Fact]
    public void AddOpenJiboCloud_DedicatedReplayConnectionIsIndependentOfStateBackend()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:State:Backend"] = "File",
                ["OpenJibo:Security:SigV4ReplayObservation:Enabled"] = "true",
                ["OpenJibo:Security:SigV4ReplayObservation:ConnectionString"] =
                    "Host=localhost;Database=openjibo_di_test;Username=replay_observer;Password=test",
                ["OpenJibo:Security:SigV4ReplayHmacKey"] =
                    Convert.ToBase64String(RandomNumberGenerator.GetBytes(32))
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();

        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        Assert.IsType<AwsSigV4ReplayObservationPublisher>(
            provider.GetRequiredService<IAwsSigV4ReplayObservationPublisher>());
        Assert.NotNull(provider.GetRequiredService<PostgreSqlAwsSigV4ReplayDataSource>());
    }

    [Fact]
    public void AddOpenJiboCloud_FileStateStillResolvesInMemoryStore()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openjibo-file-di-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["OpenJibo:State:Backend"] = "File",
                    ["OpenJibo:State:PersistencePath"] = Path.Combine(root, "cloud-state.json"),
                    ["OpenJibo:PersonalMemory:Backend"] = "File",
                    ["OpenJibo:PersonalMemory:PersistencePath"] = Path.Combine(root, "personal-memory.json")
                })
                .Build();
            var services = new ServiceCollection();
            services.AddOpenJiboCloud(configuration);

            using var provider = services.BuildServiceProvider();

            Assert.IsType<InMemoryCloudStateStore>(provider.GetRequiredService<ICloudStateStore>());
            Assert.Null(provider.GetService<PostgreSqlCloudStateDataSource>());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void AddOpenJiboCloud_DefaultsPersistenceBackendsToSqliteWhenUnspecified()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openjibo-sqlite-default-{Guid.NewGuid():N}");
        var statePath = Path.Combine(root, "cloud-state.json");
        var personalMemoryPath = Path.Combine(root, "personal-memory.json");

        Directory.CreateDirectory(root);
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OpenJibo:State:PersistencePath"] = statePath,
                ["OpenJibo:PersonalMemory:PersistencePath"] = personalMemoryPath
            })
            .Build();

        var services = new ServiceCollection();
        services.AddOpenJiboCloud(configuration);

        using var provider = services.BuildServiceProvider();
        var cloudStateStore = provider.GetRequiredService<ICloudStateStore>();
        var personalMemoryStore = provider.GetRequiredService<IPersonalMemoryStore>();

        cloudStateStore.CreateUpdate("1.0.0", "1.0.1", "Bootstrap smoke", null, 10, "robot", null, null);
        personalMemoryStore.SetName(new PersonalMemoryTenantScope("acct-sqlite-default", "loop-sqlite-default",
            "device-sqlite-default"), "SQLite Default");

        Assert.True(File.Exists(Path.ChangeExtension(statePath, ".db")));
        Assert.True(File.Exists(Path.ChangeExtension(personalMemoryPath, ".db")));
    }

    [Fact]
    public void PersonalMemoryStore_IgnoresCorruptSnapshotAndOverwritesWithValidJson()
    {
        var persistenceDirectory = Path.Combine(Path.GetTempPath(), $"openjibo-corrupt-memory-{Guid.NewGuid():N}");
        var persistencePath = Path.Combine(persistenceDirectory, "memory.json");

        try
        {
            Directory.CreateDirectory(persistenceDirectory);
            File.WriteAllText(persistencePath, "{ not valid json");

            var scope = new PersonalMemoryTenantScope("acct-corrupt", "loop-corrupt", "device-corrupt");
            var store = new InMemoryPersonalMemoryStore(persistencePath);
            Assert.Null(store.GetName(scope));

            store.SetName(scope, "Recovered");

            var reloaded = new InMemoryPersonalMemoryStore(persistencePath);
            Assert.Equal("Recovered", reloaded.GetName(scope));
            Assert.DoesNotContain(Directory.GetFiles(persistenceDirectory),
                path => Path.GetFileName(path).Contains(".tmp", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            if (Directory.Exists(persistenceDirectory)) Directory.Delete(persistenceDirectory, true);
        }
    }

    private sealed class RecordingSnapshotStore : ISnapshotStore
    {
        public List<object> Saves { get; } = [];

        public TSnapshot2? Load<TSnapshot2>() where TSnapshot2 : class
        {
            return null;
        }

        public void Save<TSnapshot2>(TSnapshot2 snapshot) where TSnapshot2 : class
        {
            Saves.Add(snapshot);
        }
    }
}
