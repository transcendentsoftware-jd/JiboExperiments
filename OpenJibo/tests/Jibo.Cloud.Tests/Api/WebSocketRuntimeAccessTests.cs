using System.Net.WebSockets;
using System.Text;
using Jibo.Cloud.Api.Hosting;
using Jibo.Cloud.Application.Abstractions;
using Jibo.Cloud.Application.Services;
using Jibo.Cloud.Tests.Application;
using Microsoft.AspNetCore.Http;
using Moq;

namespace Jibo.Cloud.Tests.Api;

public sealed partial class WebSocketRequestCoordinatorTests
{
 [Theory]
 [InlineData("listen", true, true)]
 [InlineData("listen", false, false)]
 [InlineData("proactive", true, false)]
 public async Task Only_a_managed_listen_connection_carries_portal_ownership_for_search(
     string channel, bool managed, bool expectAccount)
 {
     var service = CreateWebSocketService(out var store);
     using var key = Protocol.RuntimePairingCredentialEvidenceTests.Key();
     var verified = Protocol.RuntimePairingCredentialEvidenceTests.Verify(store);
     var binding = HubTokenCredentialBinding.FromVerification(verified)!;
     var evidence = verified.VerifiedProof!.CreatePairingCredentialEvidence(key)!;
     var authorization = new RuntimeAccessTests.Client();
     var device = store.GetOrCreateDevice(authorization.Identity.DeviceId, null, null);
     var owner = store.CreateUser("search-owner@example.invalid", "password123", null, null)!;
     store.LinkUserToDevice(owner.Id, device.DeviceId, "portal-pairing");
     var token = store.IssueHubToken(device.DeviceId, false, binding, evidence);
     using var policy = new HubChannelLeasePolicy(HubChannelLeasePolicyTests.WorkingStore().Object, new byte[32]);
     string? observedAccount = null;
     var telemetry = new RecordingWebSocketTelemetrySink
     {
         OnOpen = async _ =>
         {
             if (RobotAccountSearchSession.Current is { } search &&
                 await search.IsCurrentAsync(CancellationToken.None))
                 observedAccount = search.AccountId;
         }
     };
     var coordinator = new WebSocketRequestCoordinator(service,
         new HomeAssistantWebSocketHandler(new HomeAssistantConnectionRegistry()), telemetry, store)
     {
         LeasePolicy = policy,
         PairingCredentialKey = key,
         AccessClient = managed ? authorization : new UnavailableRuntimeAccessClient(false)
     };
     var socket = new FakeWebSocket(new FakeWebSocketFrame(WebSocketMessageType.Close, []));

     await coordinator.HandleAsync(AccessChannelContext(socket, token, channel));

     Assert.True(socket.Accepted);
     Assert.Equal(expectAccount ? owner.Id : null, observedAccount);
     Assert.Null(RobotAccountSearchSession.Current);
 }

 [Theory][InlineData("paid")][InlineData("proactive")][InlineData("unpaid")][InlineData("wrong-device")][InlineData("old-token")][InlineData("no-lease")][InlineData("unavailable")]
 public async Task Paid_profile_requires_current_full_evidence_and_explicit_identity_before_accept(string scenario)
 {
  var service=CreateWebSocketService(out var store);using var key=Protocol.RuntimePairingCredentialEvidenceTests.Key();
  var verified=Protocol.RuntimePairingCredentialEvidenceTests.Verify(store);var original=HubTokenCredentialBinding.FromVerification(verified)!;var evidence=verified.VerifiedProof!.CreatePairingCredentialEvidence(key)!;
  var client=new RuntimeAccessTests.Client{Allowed=scenario!="unpaid",IsReady=scenario!="unavailable"};
  var token=store.IssueHubToken(scenario=="wrong-device"?"other-device":client.Identity.DeviceId,false,original,scenario=="old-token"?null:evidence);
  using var policy=scenario=="no-lease"?HubChannelLeasePolicy.Disabled:new HubChannelLeasePolicy(HubChannelLeasePolicyTests.WorkingStore().Object,new byte[32]);
  var socket=new FakeWebSocket(new FakeWebSocketFrame(WebSocketMessageType.Close,[]));var context=LeaseContext(socket,token,scenario=="proactive"?"/v1/proactive":"/listen");
  var coordinator=new WebSocketRequestCoordinator(service,new HomeAssistantWebSocketHandler(new HomeAssistantConnectionRegistry()),new RecordingWebSocketTelemetrySink(),store){LeasePolicy=policy,PairingCredentialKey=key,AccessClient=client};
  await coordinator.HandleAsync(context);Assert.Equal(scenario is "paid" or "proactive",socket.Accepted);
  if(!socket.Accepted)Assert.Contains(context.Response.StatusCode,new[]{401,403,503});
 }
 [Theory][InlineData("listen")][InlineData("proactive")][InlineData("notification")]
 public async Task Previously_paid_token_cannot_reconnect_after_access_is_suspended(string channel)
 {
  var service=CreateWebSocketService(out var store);using var key=Protocol.RuntimePairingCredentialEvidenceTests.Key();var verified=Protocol.RuntimePairingCredentialEvidenceTests.Verify(store);
  var client=new RuntimeAccessTests.Client();var original=HubTokenCredentialBinding.FromVerification(verified)!;
  var evidence=verified.VerifiedProof!.CreatePairingCredentialEvidence(key)!;
  store.GetOrCreateDevice(client.Identity.DeviceId,null,null);
  var token=channel=="notification"?store.IssueRobotTokenWithCredentialEvidence(client.Identity.DeviceId,original,evidence):store.IssueHubToken(client.Identity.DeviceId,false,original,evidence);
  using var policy=new HubChannelLeasePolicy(HubChannelLeasePolicyTests.WorkingStore().Object,new byte[32]);
  var coordinator=new WebSocketRequestCoordinator(service,new HomeAssistantWebSocketHandler(new HomeAssistantConnectionRegistry()),new RecordingWebSocketTelemetrySink(),store){LeasePolicy=policy,PairingCredentialKey=key,AccessClient=client};
  var first=new FakeWebSocket(new FakeWebSocketFrame(WebSocketMessageType.Close,[]));await coordinator.HandleAsync(AccessChannelContext(first,token,channel));Assert.True(first.Accepted);
  client.Allowed=false;var next=new FakeWebSocket(new FakeWebSocketFrame(WebSocketMessageType.Close,[]));await coordinator.HandleAsync(AccessChannelContext(next,token,channel));Assert.False(next.Accepted);Assert.Equal(2,client.Calls);Assert.NotEqual(Convert.ToHexString(client.Sessions[0]),Convert.ToHexString(client.Sessions[1]));
 }
 [Fact] public async Task Credential_bound_notification_socket_uses_its_own_fresh_access_decision()
 {
  var service=CreateWebSocketService(out var store);using var key=Protocol.RuntimePairingCredentialEvidenceTests.Key();var verified=Protocol.RuntimePairingCredentialEvidenceTests.Verify(store);var original=HubTokenCredentialBinding.FromVerification(verified)!;var evidence=verified.VerifiedProof!.CreatePairingCredentialEvidence(key)!;
  var client=new RuntimeAccessTests.Client();store.GetOrCreateDevice(client.Identity.DeviceId,null,null);var token=store.IssueRobotTokenWithCredentialEvidence(client.Identity.DeviceId,original,evidence);
  var socket=new FakeWebSocket(new FakeWebSocketFrame(WebSocketMessageType.Close,[]));var context=LeaseContext(socket,token,"/"+token);context.Request.Host=new HostString("api-socket.jibo.com");
  var coordinator=new WebSocketRequestCoordinator(service,new HomeAssistantWebSocketHandler(new HomeAssistantConnectionRegistry()),new RecordingWebSocketTelemetrySink(),store){PairingCredentialKey=key,AccessClient=client};
  await coordinator.HandleAsync(context);Assert.True(socket.Accepted);Assert.Equal(1,client.Calls);
 }
 [Theory][InlineData(false)][InlineData(true)]
 public async Task Every_send_overload_checks_the_connection_guard(bool memory)
 {
  var socket=new FakeWebSocket();using var guarded=new BorrowedAuthorizedWebSocket(socket,_=>throw new OperationCanceledException());
  if(memory)await Assert.ThrowsAnyAsync<OperationCanceledException>(async()=>await guarded.SendAsync(new ReadOnlyMemory<byte>(new byte[]{1}),WebSocketMessageType.Binary,true,default));
  else await Assert.ThrowsAnyAsync<OperationCanceledException>(()=>guarded.SendAsync(new ArraySegment<byte>(new byte[]{1}),WebSocketMessageType.Binary,true,default));
  Assert.Empty(socket.SentPayloads);
 }
 [Fact] public async Task Expiring_paid_grant_cancels_an_already_open_idle_socket()
 {
  var service=CreateWebSocketService(out var store);using var key=Protocol.RuntimePairingCredentialEvidenceTests.Key();var verified=Protocol.RuntimePairingCredentialEvidenceTests.Verify(store);
  var client=new RuntimeAccessTests.Client();client.Response=()=>client.Calls==1?DateTimeOffset.UtcNow.AddMilliseconds(150):null;
  var token=store.IssueHubToken(client.Identity.DeviceId,false,HubTokenCredentialBinding.FromVerification(verified),verified.VerifiedProof!.CreatePairingCredentialEvidence(key));
  using var policy=new HubChannelLeasePolicy(HubChannelLeasePolicyTests.WorkingStore().Object,new byte[32]);
  var socket=new FakeWebSocket(new FakeWebSocketFrame(WebSocketMessageType.Close,[])){PauseBeforeReceiveNumber=1,ReceiveGate=new(TaskCreationOptions.RunContinuationsAsynchronously)};
  var coordinator=new WebSocketRequestCoordinator(service,new HomeAssistantWebSocketHandler(new HomeAssistantConnectionRegistry()),new RecordingWebSocketTelemetrySink(),store){LeasePolicy=policy,PairingCredentialKey=key,AccessClient=client};
  await coordinator.HandleAsync(LeaseContext(socket,token,"/listen")).WaitAsync(TimeSpan.FromSeconds(5));
  Assert.True(socket.Accepted);Assert.Equal(WebSocketState.Aborted,socket.State);Assert.Empty(socket.SentPayloads);Assert.Null(store.FindActiveSessionByToken(token));Assert.Equal(2,client.Calls);
 }
 [Theory]
 [InlineData("listen","suspended")][InlineData("proactive","suspended")][InlineData("notification","suspended")]
 [InlineData("listen","outage")][InlineData("proactive","outage")][InlineData("notification","outage")]
 [InlineData("listen","not-ready")][InlineData("proactive","not-ready")][InlineData("notification","not-ready")]
 public async Task Every_idle_robot_channel_closes_on_lost_authority_and_requires_fresh_reconnect(string channel,string loss)
 {
  var service=CreateWebSocketService(out var store);
  using var key=Protocol.RuntimePairingCredentialEvidenceTests.Key();
  var verified=Protocol.RuntimePairingCredentialEvidenceTests.Verify(store);
  var original=HubTokenCredentialBinding.FromVerification(verified)!;
  var evidence=verified.VerifiedProof!.CreatePairingCredentialEvidence(key)!;
  var client=new RuntimeAccessTests.Client();
  store.GetOrCreateDevice(client.Identity.DeviceId,null,null);
  var token=channel=="notification"?store.IssueRobotTokenWithCredentialEvidence(client.Identity.DeviceId,original,evidence):store.IssueHubToken(client.Identity.DeviceId,false,original,evidence);
  client.Response=()=>client.Calls==1?DateTimeOffset.UtcNow.AddMilliseconds(150):loss=="outage"?throw new IOException("synthetic authorization outage"):null;
  using var policy=new HubChannelLeasePolicy(HubChannelLeasePolicyTests.WorkingStore().Object,new byte[32]);
  var telemetry=new RecordingWebSocketTelemetrySink { OnOpen=_=>{if(loss=="not-ready")client.IsReady=false;return Task.CompletedTask;} };
  var coordinator=new WebSocketRequestCoordinator(service,new HomeAssistantWebSocketHandler(new HomeAssistantConnectionRegistry()),telemetry,store)
  {LeasePolicy=policy,PairingCredentialKey=key,AccessClient=client};
  var socket=new FakeWebSocket(new FakeWebSocketFrame(WebSocketMessageType.Close,[]))
  {PauseBeforeReceiveNumber=1,ReceiveGate=new(TaskCreationOptions.RunContinuationsAsynchronously)};
  await coordinator.HandleAsync(AccessChannelContext(socket,token,channel)).WaitAsync(TimeSpan.FromSeconds(5));
  Assert.True(socket.Accepted);Assert.Equal(WebSocketState.Aborted,socket.State);Assert.Empty(socket.SentPayloads);
  Assert.Equal(loss=="not-ready"?1:2,client.Calls);
  // Re-enabling the client cannot restore an already aborted connection. A new
  // connection must obtain another decision with its own random session binding.
  client.IsReady=true;client.Response=null;client.Allowed=true;
  var reconnect=new FakeWebSocket(new FakeWebSocketFrame(WebSocketMessageType.Close,[]));
  var previousCalls=client.Calls;
  await coordinator.HandleAsync(AccessChannelContext(reconnect,token,channel));
  Assert.True(reconnect.Accepted);Assert.Equal(previousCalls+1,client.Calls);
  Assert.NotEqual(Convert.ToHexString(client.Sessions[0]),Convert.ToHexString(client.Sessions[^1]));
  Assert.Equal(WebSocketState.Aborted,socket.State);
 }
 private static DefaultHttpContext AccessChannelContext(FakeWebSocket socket,string token,string channel)
 {
  var context=LeaseContext(socket,token,channel=="proactive"?"/v1/proactive":channel=="notification"?"/"+token:"/listen");
  if(channel=="notification")context.Request.Host=new HostString("api-socket.jibo.com");
  return context;
 }

 [Theory]
 [InlineData("listen", true)]
 [InlineData("listen", false)]
 [InlineData("proactive", true)]
 [InlineData("notification", true)]
 [InlineData("listen", true, "recorder-fault")]
 [InlineData("listen", true, "lease-loss")]
 public async Task Presence_uses_the_current_authorized_listen_binding(string channel, bool recordingEnabled,
     string failure = "")
 {
     var service = CreateWebSocketService(out var store);
     using var key = Protocol.RuntimePairingCredentialEvidenceTests.Key();
     var verified = Protocol.RuntimePairingCredentialEvidenceTests.Verify(store);
     var binding = HubTokenCredentialBinding.FromVerification(verified)!;
     var evidence = verified.VerifiedProof!.CreatePairingCredentialEvidence(key)!;
     var authorization = new RuntimeAccessTests.Client();
     store.GetOrCreateDevice(authorization.Identity.DeviceId, null, null);
     var token = channel == "notification"
         ? store.IssueRobotTokenWithCredentialEvidence(authorization.Identity.DeviceId, binding, evidence)
         : store.IssueHubToken(authorization.Identity.DeviceId, false, binding, evidence);
     var leaseStore = HubChannelLeasePolicyTests.WorkingStore();
     var leaseCurrent = 1;
     leaseStore.Setup(x => x.IsCurrentAsync(It.IsAny<byte[]>(), It.IsAny<HubChannel>(), It.IsAny<Guid>(),
         1, It.IsAny<CancellationToken>())).ReturnsAsync(() => Volatile.Read(ref leaseCurrent) == 1);
     using var policy = new HubChannelLeasePolicy(leaseStore.Object, new byte[32]);
     var client = new Mock<IRuntimeAccessClient>();
     client.SetupGet(x => x.Enabled).Returns(true);
     client.SetupGet(x => x.IsReady).Returns(true);
     client.Setup(x => x.ResolveIdentity(evidence)).Returns(authorization.Identity);
     client.Setup(x => x.AuthorizeAsync(evidence, It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
         .Returns((RuntimePairingCredentialEvidence credential, byte[] session, string operation, CancellationToken cancellation) =>
             authorization.AuthorizeAsync(credential, session, operation, cancellation));
     var recorder = client.As<IListenPresenceClient>();
     recorder.SetupGet(x => x.ListenPresenceEnabled).Returns(recordingEnabled);
     var observations = new List<byte[]>();
     TaskCompletionSource<bool>? observed = null;
     recorder.Setup(x => x.RecordListenPresenceAsync(evidence, It.IsAny<byte[]>(), 1, It.IsAny<CancellationToken>()))
         .Returns((RuntimePairingCredentialEvidence _, byte[] session, long _, CancellationToken _) =>
         {
             observations.Add(session.ToArray());
             if (failure == "lease-loss") Volatile.Write(ref leaseCurrent, 0);
             observed!.TrySetResult(true);
             return failure == "recorder-fault"
                 ? Task.FromException<bool>(new IOException("Synthetic recorder error"))
                 : Task.FromResult(false);
         });
     var coordinator = new WebSocketRequestCoordinator(service,
         new HomeAssistantWebSocketHandler(new HomeAssistantConnectionRegistry()),
         new RecordingWebSocketTelemetrySink(), store)
     {
         LeasePolicy = policy, PairingCredentialKey = key, AccessClient = client.Object
     };

     var shouldRecord = channel == "listen" && recordingEnabled;
     var expectedRecords = shouldRecord ? (failure.Length == 0 ? 2 : 1) : 0;
     for (var attempt = 0; attempt < Math.Max(1, expectedRecords); attempt++)
     {
         observed = new(TaskCreationOptions.RunContinuationsAsynchronously);
         var socket = new FakeWebSocket(
             new FakeWebSocketFrame(WebSocketMessageType.Text, Encoding.UTF8.GetBytes("{}")),
             new FakeWebSocketFrame(WebSocketMessageType.Close, []))
         {
             BeforeReceive = (number, cancellation) => number != 2 ? Task.CompletedTask :
                 failure == "lease-loss" ? Task.Delay(Timeout.InfiniteTimeSpan, cancellation) :
                 shouldRecord ? observed.Task.WaitAsync(cancellation) :
                     Task.Delay(TimeSpan.FromMilliseconds(2200), cancellation)
         };
         await coordinator.HandleAsync(AccessChannelContext(socket, token, channel)).WaitAsync(TimeSpan.FromSeconds(6));
         Assert.True(socket.Accepted);
         Assert.Equal(failure == "lease-loss" ? WebSocketState.Aborted : WebSocketState.Closed, socket.State);
     }

     if (shouldRecord)
     {
         Assert.Equal(expectedRecords, observations.Count);
         Assert.Equal(authorization.Sessions[0], observations[0]);
         if (expectedRecords == 2)
         {
             Assert.Equal(authorization.Sessions[^1], observations[1]);
             Assert.NotEqual(Convert.ToHexString(observations[0]), Convert.ToHexString(observations[1]));
         }
     }
     else Assert.Empty(observations);
     recorder.Verify(x => x.RecordListenPresenceAsync(evidence, It.IsAny<byte[]>(), It.IsAny<long>(),
         It.IsAny<CancellationToken>()), Times.Exactly(expectedRecords));
 }
}
