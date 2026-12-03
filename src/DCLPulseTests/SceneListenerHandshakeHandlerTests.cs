using DCL.Auth;
using Decentraland.Pulse;
using Google.Protobuf;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NSubstitute;
using Pulse;
using Pulse.InterestManagement;
using Pulse.Messaging;
using Pulse.Messaging.Hardening;
using Pulse.Peers;
using Pulse.Peers.Simulation;
using Pulse.Transport;
using Pulse.Transport.Hardening;
using System.Text.Json;

namespace DCLPulseTests;

[TestFixture]
public class SceneListenerHandshakeHandlerTests
{
    private const string WALLET = "0xabc0000000000000000000000000000000000001";
    private const string AUTHORITY = "0xaBc00000000000000000000000000000000000aA";
    private const string EPHEMERAL = "0xdef0000000000000000000000000000000000002";
    private const string TIMESTAMP = "1700000000000";
    private const string LISTENER_IP = "203.0.113.9";

    private SnapshotBoard snapshotBoard;
    private RealmSpatialGrids realmGrids;
    private ITransport transport;
    private IdentityBoard identityBoard;
    private ParcelEncoder parcelEncoder;
    private Dictionary<PeerIndex, PeerState> peers;
    private SceneListenerHandshakeHandler handler;
    private IpLimiter ipLimiter;
    private PeerIndex peer;

    [SetUp]
    public void SetUp()
    {
        snapshotBoard = new SnapshotBoard(100, 16);
        realmGrids = new RealmSpatialGrids(100, 100);
        IOptions<ParcelEncoderOptions> parcelOptions = Options.Create(new ParcelEncoderOptions());
        parcelEncoder = new ParcelEncoder(parcelOptions);
        transport = Substitute.For<ITransport>();
        identityBoard = new IdentityBoard(100);

        ISignatureVerifier verifier = Substitute.For<ISignatureVerifier>();
        verifier.Verify(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>()).Returns(true);

        var timeProvider = Substitute.For<ITimeProvider>();
        timeProvider.MonotonicTime.Returns(10_000u);

        // The budget is cumulative over realms and parcels: one realm costs 4 on top of its rect
        // areas, so 16 admits a single realm of up to 12 parcels.
        // One limiter behind both gates, as in production: the validator reads it for the parcel
        // budget exemption and the handler for the listener connection budget.
        ipLimiter = BuildIpLimiter();

        var fieldValidator = new FieldValidator(
            Options.Create(new FieldValidatorOptions { MaxRealmLength = 16, MaxEmoteDurationMs = 60_000 }),
            Options.Create(new SceneListenerOptions { MaxParcels = 16, AuthoritativeServerAddress = AUTHORITY }),
            parcelEncoder,
            new SceneListenerCellMapper(realmGrids, parcelOptions),
            ipLimiter,
            transport, Substitute.For<ILogger<FieldValidator>>());

        handler = new SceneListenerHandshakeHandler(
            messagePipe: new MessagePipe(Substitute.For<ILogger<MessagePipe>>(), new ServerMessageCounters()),
            authChainValidator: new AuthChainValidator(verifier),
            peerStateFactory: new PeerStateFactory(),
            identityBoard: identityBoard,
            transport: transport,
            attemptPolicy: new HandshakeAttemptPolicy(
                Options.Create(new HandshakeAttemptPolicyOptions()),
                Substitute.For<ITransport>()),
            preAuthAdmission: new PreAuthAdmission(Options.Create(new PreAuthAdmissionOptions())),
            replayPolicy: new HandshakeReplayPolicy(
                Options.Create(new HandshakeReplayPolicyOptions { Enabled = false }),
                new PeerOptions(),
                Options.Create(new ENetTransportOptions { MaxPeers = 100 }),
                timeProvider,
                Substitute.For<ITransport>()),
            banList: new BanList(),
            fieldValidator: fieldValidator,
            ipLimiter: ipLimiter,
            logger: Substitute.For<ILogger<SceneListenerHandshakeHandler>>());

        peer = new PeerIndex(1);
        peers = new Dictionary<PeerIndex, PeerState> { [peer] = new (PeerConnectionState.PENDING_AUTH) };
    }

    [TearDown]
    public void TearDown() => ipLimiter.Dispose();

    [Test]
    public void Handle_ValidRequest_AuthenticatesWithListenerDescriptor()
    {
        handler.Handle(peers, peer, BuildListenerHandshake("main", (10, 10, 11, 10)));

        PeerState state = peers[peer];
        Assert.That(state.ConnectionState, Is.EqualTo(PeerConnectionState.AUTHENTICATED));
        Assert.That(state.SceneListener, Is.Not.Null);
        Assert.That(state.SceneListener!.ParcelsByRealm.Keys, Is.EquivalentTo(new[] { "main" }));
        Assert.That(state.SceneListener.ParcelsByRealm["main"],
            Is.EquivalentTo(new[] { parcelEncoder.Encode(10, 10), parcelEncoder.Encode(11, 10) }));
        Assert.That(state.SceneListener.CellKeys, Is.Not.Empty);
        Assert.That(state.WalletId, Is.EqualTo(WALLET).IgnoreCase);
    }

    [Test]
    public void Handle_ValidRequest_NeverRegistersAsSubject()
    {
        handler.Handle(peers, peer, BuildListenerHandshake("main", (10, 10, 10, 10)));

        Assert.That(snapshotBoard.TryRead(peer, out _), Is.False,
            "A listener must never own a SnapshotBoard slot — it would become visible to players.");
        Assert.That(realmGrids.PeersAt("main", new System.Numerics.Vector3(0, 0, 0)), Is.Null.Or.Not.Contains(peer));
    }

    [Test]
    public void Handle_ValidRequest_RegistersIdentity()
    {
        handler.Handle(peers, peer, BuildListenerHandshake("main", (10, 10, 10, 10)));

        Assert.That(identityBoard.TryGetPeerIndexByWallet(WALLET, out PeerIndex found), Is.True);
        Assert.That(found, Is.EqualTo(peer));
    }

    [Test]
    public void Handle_DuplicateWallet_EvictsExistingSession()
    {
        var other = new PeerIndex(2);
        identityBoard.Set(other, WALLET);

        handler.Handle(peers, peer, BuildListenerHandshake("main", (10, 10, 10, 10)));

        transport.Received(1).Disconnect(other, DisconnectReason.DUPLICATE_SESSION);
    }

    [Test]
    public void Handle_OverCapParcels_RejectsOrdinaryRootEvenWhenAuthorityIsDelegate()
    {
        // Fixture budget 16; one realm (4) plus a 4×4 rect (16 parcels) is 20.
        handler.Handle(peers, peer, BuildSignedListenerHandshake(WALLET, AUTHORITY, "main", (10, 10, 13, 13)));

        Assert.That(peers[peer].ConnectionState, Is.EqualTo(PeerConnectionState.PENDING_DISCONNECT));
        transport.Received(1).Disconnect(peer, DisconnectReason.INVALID_HANDSHAKE_FIELD);
    }

    [Test]
    public void Handle_AuthoritativeSigner_ExceedsParcelBudget()
    {
        var request = BuildSignedListenerHandshake(AUTHORITY.ToLowerInvariant(), EPHEMERAL, "main", (10, 10, 13, 13));
        handler.Handle(peers, peer, request);

        Assert.That(peers[peer].SceneListener?.ParcelCount, Is.EqualTo(16));
    }

    [TestCase(WALLET)]
    [TestCase(AUTHORITY)]
    public void Handle_EmptyParcels_Rejects(string wallet)
    {
        handler.Handle(peers, peer, BuildSignedListenerHandshake(wallet, EPHEMERAL, "main"));

        Assert.That(peers[peer].ConnectionState, Is.EqualTo(PeerConnectionState.PENDING_DISCONNECT));
        transport.Received(1).Disconnect(peer, DisconnectReason.INVALID_HANDSHAKE_FIELD);
    }

    [Test]
    public void Handle_AlreadyAuthenticatedPlayer_SilentlyDropped()
    {
        // An already-AUTHENTICATED player peer must not be convertible into a listener in place:
        // duplicate-session eviction can't fire (duplicatedPeer == from), so without the
        // PENDING_AUTH gate its live SnapshotBoard slot + SpatialGrid entry would linger as a
        // frozen ghost avatar. The gate silently drops the message and leaves the peer untouched.
        var player = new PeerState(PeerConnectionState.AUTHENTICATED) { WalletId = WALLET };
        peers[peer] = player;

        // Seed a player-phase snapshot slot so we can assert it survives untouched.
        snapshotBoard.SetActive(peer);
        snapshotBoard.Publish(peer, TestSnapshots.Make(seq: 7));

        handler.Handle(peers, peer, BuildListenerHandshake("main", (10, 10, 11, 11)));

        Assert.That(peers[peer], Is.SameAs(player), "The peer's state object must be the exact same instance — no conversion.");
        Assert.That(player.SceneListener, Is.Null, "No listener descriptor may be stamped onto an authenticated player.");
        Assert.That(player.ConnectionState, Is.EqualTo(PeerConnectionState.AUTHENTICATED), "Connection state must be unchanged.");
        Assert.That(snapshotBoard.TryRead(peer, out PeerSnapshot snapshot), Is.True, "The player's snapshot slot must remain active.");
        Assert.That(snapshot.Seq, Is.EqualTo(7u), "The player's snapshot slot must be untouched.");
        transport.DidNotReceive().Disconnect(Arg.Any<PeerIndex>(), Arg.Any<DisconnectReason>());
    }

    [Test]
    public void Handle_InvalidAuthChainJson_RespondsWithError()
    {
        var request = new SceneListenerHandshakeRequest { AuthChain = ByteString.CopyFromUtf8("not json") };
        var aoi = new SceneListenerAoi { Realm = "main" };
        aoi.ParcelRects.Add(new ParcelRect { MinX = 10, MinZ = 10, MaxX = 10, MaxZ = 10 });
        request.Aoi.Add(aoi);

        handler.Handle(peers, peer, new ClientMessage { SceneListenerHandshake = request });

        Assert.That(peers[peer].ConnectionState, Is.EqualTo(PeerConnectionState.PENDING_AUTH),
            "A parse failure responds with an error but leaves the peer awaiting a retry within the attempt budget.");
    }

    [TestCase(WALLET)]
    [TestCase(AUTHORITY)]
    public void Handle_ListenerBudgetFull_RejectsBeforeAuthenticated(string wallet)
    {
        // The fixture's limiter caps one listener per IP. Fill that budget from the same IP, then
        // hand the peer a valid announcement: the gate must run before the peer is published, so
        // the handshake never reaches AUTHENTICATED and the reason names the listener cap rather
        // than the player one.
        Assume.That(ipLimiter.TryAcquire(LISTENER_IP, ConnectionClass.SCENE_LISTENER), Is.True);
        ipLimiter.TryAcquire(LISTENER_IP, ConnectionClass.PLAYER);
        ipLimiter.Bind(peer, LISTENER_IP, ConnectionClass.PLAYER);

        handler.Handle(peers, peer, BuildSignedListenerHandshake(wallet, EPHEMERAL, "main", (10, 10, 10, 10)));

        Assert.Multiple(() =>
        {
            Assert.That(peers[peer].ConnectionState, Is.EqualTo(PeerConnectionState.PENDING_DISCONNECT));
            Assert.That(peers[peer].SceneListener, Is.Null, "No listener descriptor may survive a refusal.");
            Assert.That(identityBoard.TryGetPeerIndexByWallet(wallet, out _), Is.False,
                "A refused listener must not be registered as an identity.");
        });

        transport.Received(1).Disconnect(peer, DisconnectReason.SCENE_LISTENER_IP_LIMIT_EXCEEDED);
    }

    /// <summary>
    ///     A live limiter rather than a substitute: the fixture asserts on the budget decision, and
    ///     the arithmetic behind it is exactly what would be stubbed away. Capped at one listener
    ///     per IP so a single extra connection fills it.
    /// </summary>
    private static IpLimiter BuildIpLimiter()
    {
        IOptionsMonitor<IpLimiterOptions> monitor = Substitute.For<IOptionsMonitor<IpLimiterOptions>>();

        monitor.CurrentValue.Returns(new IpLimiterOptions
        {
            Enabled = true,
            MaxConcurrency = 10,
            SceneListenerMaxConcurrency = 1,
        });

        monitor.OnChange(Arg.Any<Action<IpLimiterOptions, string?>>()).Returns(Substitute.For<IDisposable>());

        return new IpLimiter(monitor, Substitute.For<ILogger<IpLimiter>>());
    }

    private ClientMessage BuildListenerHandshake(string realm, params (int MinX, int MinZ, int MaxX, int MaxZ)[] rects) =>
        BuildSignedListenerHandshake(WALLET, EPHEMERAL, realm, rects);

    private ClientMessage BuildSignedListenerHandshake(string wallet, string delegateWallet, string realm,
        params (int MinX, int MinZ, int MaxX, int MaxZ)[] rects)
    {
        var ephemeralPayload =
            $"Decentraland Login\nEphemeral address: {delegateWallet}\nExpiration: 2099-01-01T00:00:00Z";

        string connectPayload = SignedFetch.BuildSignedFetchPayload("connect", "/", TIMESTAMP, "{}");

        var headers = new Dictionary<string, string>
        {
            ["x-identity-auth-chain-0"] = JsonSerializer.Serialize(
                new AuthLink(Type: "SIGNER", Payload: wallet, Signature: string.Empty)),
            ["x-identity-auth-chain-1"] = JsonSerializer.Serialize(
                new AuthLink(Type: "ECDSA_EPHEMERAL", Payload: ephemeralPayload, Signature: "0xdeadbeef")),
            ["x-identity-auth-chain-2"] = JsonSerializer.Serialize(
                new AuthLink(Type: "ECDSA_SIGNED_ENTITY", Payload: connectPayload, Signature: "0xdeadbeef")),
            ["x-identity-timestamp"] = TIMESTAMP,
            ["x-identity-metadata"] = "{}",
        };

        var request = new SceneListenerHandshakeRequest
        {
            AuthChain = ByteString.CopyFromUtf8(JsonSerializer.Serialize(headers)),
        };

        var aoi = new SceneListenerAoi { Realm = realm };

        foreach ((int minX, int minZ, int maxX, int maxZ) in rects)
            aoi.ParcelRects.Add(new ParcelRect { MinX = minX, MinZ = minZ, MaxX = maxX, MaxZ = maxZ });

        request.Aoi.Add(aoi);

        return new ClientMessage { SceneListenerHandshake = request };
    }
}
