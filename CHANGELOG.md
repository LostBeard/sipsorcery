# SpawnDev.SIPSorcery Changelog

This file tracks changes to the **SpawnDev fork** of SIPSorcery. Upstream SIPSorcery changelog lives at https://github.com/sipsorcery-org/sipsorcery.

Format: version entries newest first, SpawnDev-fork lines only unless explicitly calling out what we merged from upstream.

---

## [10.0.28] - SpawnDev fork, not released

### Changed
- **The packages name their licence correctly.** They said `BSD-3-Clause`, but `LICENSE.md` has an additional restriction in section 2, which was not mentioned. The file is in the packages now (`SpawnDev.SIPSorcery` and
  `SpawnDev.SIPSorceryMedia.Abstractions` 10.0.5). The licence itself is the same as before.

### Fixed
- **TURN server: with every port of `RelayPortRangeStart`-`RelayPortRangeEnd` in use, a client got a relay port outside the range,** which a router that forwards the range does not let through. The
  allocation is refused now with 508 Insufficient Capacity, and a warning is logged, at most once a minute. Expired allocations are removed first.

## [10.0.27] - SpawnDev fork (2026-12-31)

### Fixed
- **A connection could stay "connected" with data channels that never opened.** The SCTP association had 2 s to come up after the DTLS handshake, then it was closed for good. A peer whose cores are all
  busy can need longer. There is no limit now as long as the DTLS connection lives, as in the browsers; the INIT and the COOKIE ECHO are repeated after 1 s, 2 s and then every 3 s.
- **The timer that repeats the INIT was made after the INIT had been sent.** When the association was up before that, the timer ran on and closed it about 4 s later.
- **A COOKIE ECHO that came again, because its COOKIE ACK was lost, got no answer** (RFC 4960 5.2.4), so that peer gave up. And one that came while the own INIT was unanswered was refused.
- **A start of our own could overwrite the association that the peer's start had just made.**

## [10.0.26] - SpawnDev fork (2026-12-31)

### Fixed
- **STUN / TURN server: clients were told the server's own address** when it stands behind a router with them or shares their network, instead of the public one (`TurnServer.ClientAddress`).
- **TURN server: TCP connections of clients that had vanished stayed open for hours**, one that failed while it was accepted ended TURN over TCP for everybody, and `Stop` left them open
  (`TurnServerConfig.TcpIdleTimeoutSeconds`).
- **A socket that Windows refuses for a moment (10055) is asked for again** (`NetServices.CreateBoundSocket`).
- **Making a connection held threads of the shared pool.** Gathering and the DTLS handshake have threads of their own (`RTCPeerConnection.IceGatheringStarted` to wait without blocking).
  The network adapters are read once for connections made at the same time, not two or three times for each, and the DNS client is made when there is a name to look up, once for the
  process. On a laptop with two cores under load, a test with four devices went from 93 s to between 16 and 22 s (a small part of that is a fix in the app itself).

## [10.0.25] - SpawnDev fork (2026-12-28)

### Security
- **A process could end with a stack overflow while it received.** A receive that completes at once was handled inside the one before. A TURN server
  that ends its TCP connection gives such receives without end, so each client that used it over TCP died when the server was restarted. Many
  empty UDP packets in a row nested in the same way (`UdpReceiver`, `SIPUDPChannel`). They are handled in a loop now, and a connection that the server ended is closed.

### Fixed
- **TURN server: a relayed connection of a browser went silent after nine minutes.** ChannelBind did not create or refresh the permission for the peer
  (RFC 8656 Section 12). Chrome refreshes the permission itself once, after 240 s, and then only the channel, so it ran out after 540 s.

## [10.0.24] - SpawnDev fork (2026-12-28)

The SCTP sender (data channels). The numbers are from a simulated line, the same for every version (`SctpLinkUnitTest`).

### Fixed
- **Most of the window stayed unused when SACKs came close together**, as they do on a LAN and over Wi-Fi. The sender sent one burst of four packets
  for the whole group and then waited up to 50 ms. Now one burst for each SACK. 6 MB: LAN 0.7 s -> 0.05 s; 50 ms round trip with Wi-Fi
  that delivers every 5 ms, 69 s -> 1.5 s. Raising `MaxBurst` is no longer needed for that.
- **One lost packet was sent up to once for every three packets of the window.** While its second copy was on the way each further SACK still
  counted as a new sign of loss (RFC 4960 7.2.4). In front of a full 10 Mbit/s line a third of what arrived was there already; now nothing.
- **A lost packet cut the window to a single packet**, as if nothing came back any more. It is halved now (RFC 4960 7.2.3), once for all losses of
  one window. If no packets were waiting on the way, the line was not full and the packet was damaged, so the window returns quickly to a
  little less than it was. Beside a sender that always halves, each still gets the same share.
- The window grew by a packet for each SACK for ever, and kept the queue in front of a slow line full. It grows as in RFC 4960 7.2.1 and 7.2.2.
- **When the very first packet of an association was lost, both sides waited.** The receiver sent no SACK until it had it; it now acknowledges the
  TSN before it (RFC 9260 3.3.4), and the sender understands that from browsers too. The timers are those of the browsers: 500 ms until there is
  a round trip time (was 3 s), then at least 400 ms (was 1 s). Five packets over a line that loses 3 %, the worst of 200 runs: 33 s -> 1.7 s.
- The receive window of the peer is respected for every packet, not only when it is closed.
- **Security: a SACK with a gap block that ends at 65535 kept the receive thread in a loop for ever**, one core at full load, and the connection dead. Any
  connected peer could send one. Gap blocks are checked now, and a report with one that cannot be true is ignored. Upstream has fixed this too.
- The retransmission timer uses UTC. A change to or from daylight saving time moved it by an hour.

### Changed
- The first window is 10 packets, as in browsers (was 4,380 bytes). `SctpDataSender.CONGESTION_WINDOW_FACTOR`, `RTO_INITIAL_SECONDS` and
  `RTO_MIN_SECONDS` are replaced by `INITIAL_WINDOW_PACKETS`, `RTO_INITIAL_MILLISECONDS` and `RTO_MIN_MILLISECONDS`.

## [10.0.23] - SpawnDev fork (2026-12-27)

### Fixed
- **A socket that sent and received at the same time lost packets, for the rest of its life once it had begun.** The receive loop of `UdpReceiver`
  said for a moment after every packet that it was not running, and `RTPChannel.Send` starts it when it is not, from any thread. A send in
  that moment started a second loop on the same buffer: one packet was written over another before it was copied, so one was lost and the other
  delivered twice, with no socket error. In a test with three sending threads 800 to 1,600 of 20,000 packets were lost; now none. The start is
  now atomic and the loop keeps its state between two receives. `IceTcpReceiver` (TURN over TCP) had the same fault. Classes that derive
  from `UdpReceiver` override `ReceiveNext` and `CanReceive` instead of `BeginReceiveFrom`.
- **A peer connection whose peer left first kept its SCTP send thread for the life of the process**, and went on resending what was never
  acknowledged. Only the side that ended the association stopped its thread. An ABORT or a completed shutdown from the peer ends it now, and
  so does closing the transport, at once instead of after the wait for the retransmission timer.
- **Several lost packets stopped an SCTP sender for many seconds.** Every lost chunk waited for a timeout of its own, and each one doubled the
  timeout for the next, because any SACK ended the mode that was meant to double it once. Four lost chunks went out again after 1, 3, 7 and
  15 s, with nothing new in between; now all after 1 s. When the timer expires it backs off once, and everything outstanding is sent again,
  lowest TSN first, as the congestion window allows (RFC 4960 6.3.3). Chunks marked for resending no longer count as in flight.
  Seen as SpawnDev.Swarm sessions that ended with `PeerUnresponsive` on a busy PC (found by Data with a full transport log).
- **The first message of an ordered stream was never delivered when a later one arrived before it.** The later one was taken as the start of
  the stream. Streams start at sequence number 0 (RFC 4960 6.5), so it now waits.
- Tests: the TURN tests send a username and realm, which the server has required since 10.0.16, and fail after 3 s instead of hanging.

## [10.0.22] - SpawnDev fork (2026-12-16)

### Fixed
- **One lost packet made the SCTP receiver throw away almost everything sent after it.** While a chunk was missing, `SctpDataReceiver`
  kept at most 25 later messages per stream and nothing more than about 200 chunks ahead. The advertised window is 256 KB, which is
  thousands of small messages: a browser downloading a torrent from a desktop peer has that many 17 byte requests in flight. All
  were discarded, sent again and discarded again, with Chrome's retransmission timer backing off to seconds. 128 MB from a desktop
  to Chrome on one PC: 3 s in some runs, 27 s, 49 s or more than 55 s in others; now 3 to 4 s every time. The limit is now the advertised
  window in bytes (`_forwardBytes`), and 16384 chunks.
- Duplicate TSNs were repeated in every later SACK for the life of the association; each is now reported once (RFC 9260 3.3.4).
- A SACK carries at most 250 gap blocks, so it fits one packet.

## [10.0.21] - SpawnDev fork (2026-12-14)

### Added
- `RTCDataChannel.onbufferedamountlow`, raised when `bufferedAmount` falls from above `bufferedAmountLowThreshold` to at or below
  it (the W3C event), from the SCTP send loop the moment queued data leaves for the wire (`SctpAssociation.OnSendBufferedAmountDecreased`).
  SpawnDev.RTC used to emulate it by polling every 20 ms; a sender backpressured at 64 KB waited up to a poll with an empty queue,
  which held SpawnDev.WebTorrent's desktop seeder at 1.4-2.8 MB/s to Chrome on one machine. Natively: 17.5-23.1 MB/s.

### Changed
- `SctpDataSender.BufferedAmount` is a running byte count instead of a LINQ sum over the send queue on every read.

### Fixed
- Package metadata: `RepositoryUrl` is the fork's repository (`LostBeard/sipsorcery`). Until 10.0.20 the nuspec paired
  `SpawnDev.RTC.git` with the FORK's commit (SourceLink), so repository@commit on nuget.org pointed at a commit that repo
  does not have. `PackageProjectUrl` still points at SpawnDev.RTC, the project home.

## [10.0.20] - SpawnDev fork - 2026-12-01

### Fixed
- Intermittent ICE failure between two desktop agents (SpawnDev.Swarm PLAN item 2a; about 1 in 5 full Swarm gates).
  - `UpdateChecklist` sets a remote candidate's destination end point and only then takes `_checklistLock` to add its
    checklist entry. A binding request from that candidate arriving in between matched the candidate but no entry, and got a
    binding ERROR response.
  - The requester treats an error as fatal for the pair. With a single host pair its ICE failed and its check timer stopped,
    while the other side's own check succeeded, so a 20 s "data channels did not open".
  - Captured with 10.0.19's diagnostics: controlling side "timer ticks 5", one check sent, never a success.
  - Now such a request gets its checklist entry made on the spot and a success response (RFC 8445 7.3).
  - Test `DesktopIceTests.IceResponder_RequestFromKnownCandidateBeforeItsEntry_GetsSuccess` holds the window open
    deterministically. It is red without the fix (BindingErrorResponse).

## [10.0.19] - SpawnDev fork - 2026-12-01

### Added
- `RtpIceChannel.GetDiagnostics()` adds counters that never reset (SpawnDev.Swarm PLAN item 2a):
  - which side is controlling;
  - how many times the connectivity-check timer fired and when it last did;
  - per pair, the total checks sent (`ChecklistEntry.TotalChecksSent`; `ChecksSent` resets on success), when a success last
    arrived (`LastSuccessAt`) and when this side last sent a nominating check (`NominationSentAt`).
  The intermittent ICE failure captured twice on 2026-12-01 showed "sent 1" / "sent 0", which can mean "one check, then
  silence" or "succeeded"; these tell them apart.

## [10.0.18] - SpawnDev fork - 2026-12-01

### Security / Fixed
- `TurnServer` stopped serving every client after ONE bad event on its UDP socket:
  - **A malformed datagram:** no credentials needed. For example, an XOR-PEER-ADDRESS claiming IPv6 with no address bytes threw
    while parsing. Each datagram was handled inside the receive loop's only `try`, so the exception ended the loop.
  - **A client that went away (Windows):** the ICMP "port unreachable" for something sent to its closed port surfaces as
    `ConnectionReset` on the shared socket's next receive, and the loop treated every `SocketException` as fatal.
  - Seen in SpawnDev.Swarm's tracker-TURN tests: after Chrome closed its connections, no one could allocate.
- Now each datagram is processed under its own catch (logged and dropped), and transient UDP errors (`ConnectionReset`,
  `ConnectionRefused`, unreachable, message size) are skipped on the server socket and the relay sockets. On Windows the
  sockets are created with `SIO_UDP_CONNRESET` off.
- Tests in SpawnDev.RTC: `TurnServer_KeepsServing_AfterAMalformedDatagram` (red with the catch rethrowing) and
  `TurnServer_KeepsServing_AfterAClientGoesAway` (red on 10.0.17). The skip and the socket option each fix the second case
  alone, so they are not red-checked separately.

## [10.0.17] - SpawnDev fork - 2026-12-01

### Fixed
- `TurnServer`: data between two allocations on the same server is delivered inside the server. A Send indication or ChannelData
  addressed to `RelayAddress` and the relay port of a live allocation goes straight to that allocation, as if it had arrived on
  its relay socket from the sender's relayed address. Permissions and channel bindings are honoured as before. Before, it was
  sent to `RelayAddress`. Behind a NAT that is the router's public IP, and without UDP hairpinning it was lost, so two
  relay-only peers on one server (both behind symmetric NATs, the case TURN exists for) never connected. Found live on the
  SpawnDev hub by Geordi.
- `TurnServer`: writes to a TCP control stream are serialized (responses and relayed data share it, and relayed data can now
  come from another allocation's thread).

## [10.0.16] - SpawnDev fork - 2026-12-01

### Security
- `TurnServer`: Refresh, CreatePermission and ChannelBind are authenticated the same way as Allocate. A missing
  MESSAGE-INTEGRITY gets 401 with REALM and NONCE, a USERNAME the key resolver refuses gets 401, and failed integrity gets 401.
  A USERNAME other than the one the allocation was created with gets 441 Wrong Credentials (RFC 8656 Section 5). Before, only
  Allocate was checked, and the others succeeded unsigned, so a client could keep a relay alive forever after its credentials
  expired or a gating resolver (SpawnDev.RTC.Server's TrackerGatedResolver) stopped accepting them. Found by Geordi in review.
- `TurnServer`: a Refresh LIFETIME is capped. The new `TurnServerConfig.MaxLifetimeSeconds` defaults to 3600, matching coturn's
  max-allocate-lifetime. The grant is max(default, min(requested, max)) per RFC 8656 Section 7.2.
- `TurnAllocation.Username` records the username the allocation was made with.

## [10.0.11] - SpawnDev fork - 2026-11-03

### Added
- **`RTCConfiguration.X_SctpMaxBurst` / `X_SctpBurstPeriodMilliseconds`.** The SCTP sender sends at most MaxBurst (4) chunks per
  burst, so a data channel's throughput is about MaxBurst * 1300 B / RTT: a Reachy Mini data channel moved ~170 KB/s on a LAN where
  plain TCP moved 6.6 MB/s. The values are a connection setting, remembered by the association and applied to whichever sender exists
  (the side that receives the cookie creates its sender late). Defaults are unchanged. Measured on the robot: MaxBurst 32 + period
  10 ms sent 400 KB in 350 ms instead of 2.3 s.

### Fixed
- **RTP streams pin their sending format only once both tracks are known.** Audio / video / text streams cached the format on the
  first sample; a source that starts at once (continuous silence from the moment of connection) sends before the remote description
  is applied, so the LOCAL default (Opus 111) was pinned for the life of the stream, and a peer that negotiated its own payload type
  (a Reachy Mini offers Opus as 100) dropped every packet.

## [10.0.10] - SpawnDev fork

- SCTP: FORWARD TSN (RFC 3758) on the receive side; INIT parameter parsing fixed for short INITs. (Released to nuget.org; entry added
  with 10.0.11.)

## [10.0.8] - SpawnDev fork - 2026-09-08

### Fixed
- **`DtlsClient.GetSupportedCipherSuites()` now offers BOTH auth families instead of only the one matching our own certificate.** It used to branch on `CertificateSignatureAlgorithm` - OUR certificate - and return only `TLS_ECDHE_RSA_*` for an RSA cert or only `TLS_ECDHE_ECDSA_*` for an ECDSA cert. A TLS client's cipher-suite list describes the certificate it is willing to ACCEPT FROM THE PEER; the suite's auth component names the SERVER's certificate type, not the client's. Offering one family therefore rejected every peer presenting the other type, and the handshake died with `handshake_failure(40)` AFTER ICE had already connected - which reads as a network fault and is not one. Now returns the union: 5 ECDSA-authenticated suites + 5 RSA-authenticated suites.
- **`handshake_failure(40)` now names its most likely cause.** `NotifyAlertReceived` logs our certificate's signature algorithm and every suite we offered, with a one-line explanation that a client's list is about the peer's certificate. Previously the alert surfaced as a bare code.

### Rationale
Browsers advertise both families, so the bug is invisible until it is not - whether a given peer connects depends on which certificate type it happened to generate. MEASURED 2026-09-08: SpawnDev.WebTorrent's DESKTOP lane intermittently found ZERO peers on the public Sintel swarm (a different live-swarm test failing each sweep) while the BROWSER lane passed every time, and the Captain independently connected to seven WebRTC peers on that same swarm from the browser demo minutes later. Same signature as the two `handshake_failure(40)` cases already on record: SpawnWear/libpeer RSA server (2026-06-23) and Reachy Mini/GStreamer RSA-2048 server (2026-07-20), both previously "fixed" by forcing our own certificate to RSA - a workaround that this change makes unnecessary.

### Verification
Against the live Reachy Mini robot over the real network, one variable changed at a time:

| our certificate | fix | RTP packets received |
|---|---|---|
| RSA | n/a (worked before) | 992 |
| ECDSA | before | 0 |
| ECDSA | after | 990 |

### Note on `DtlsServer`
`DtlsServer.GetCipherSuites()` branches on our own certificate and that is CORRECT there - a server's offered suites must match the certificate it will actually present. The asymmetry is documented in the source so the two are not "unified" by a later reader.

## [10.0.7] - SpawnDev fork - 2026-06-24

### Fixed
- **Answerer DTLS role now honors the offerer's `a=setup` (RFC 4145 §4.1 / RFC 5763 §5).** When `RTCPeerConnection.SetRemoteDescription` processes an incoming OFFER it previously hardcoded `IceRole = active` (DTLS client), ignoring the offer's setup attribute. An offerer that explicitly requested `setup:active` was answered `setup:active` too -> two DTLS clients, both sending a ClientHello -> each rejected the other's as `unexpected_message(10)`, failing the handshake instantly. The answerer now mirrors the offer: `remoteIceRole == active ? passive : active` (offer `active` -> we are DTLS server; offer `passive` -> we are DTLS client; offer `actpass`/absent -> `active` as before, so the common browser-offer path is unchanged).

### Rationale
The SpawnWear watch (libpeer) forces itself to DTLS client (`setup:active`) because an mbedTLS server cannot reassemble the fragmented ClientHello a browser sends; a browser answerer correctly responds `setup:passive`, but the desktop SipSorcery answerer did not, which broke the watch-to-desktop (console) WebRTC path. Verified end-to-end on hardware.

### Tests
- Unit `RTCPeerConnectionAnswerUnitTest.AnswerToActiveSetupOfferIsPassive` (net8/9/10/net48).
- Integration `RTCPeerConnectionUnitTest.CheckDataChannelEstablishmentWithActiveOffer` - two loopback peers, offerer `setup:active`, full ICE+DTLS+SCTP+data-channel completes.
- Dropped the dead `net462` target from the integration test project (the fork targets net8.0/net9.0/net10.0/net48).

## [10.0.5-rc.4] - SpawnDev fork - 2026-04-24

### Added
- **`TurnServerConfig.RelayPortRangeStart` / `TurnServerConfig.RelayPortRangeEnd`** - inclusive bounds for the per-allocation relay-socket port range. When both are set (non-zero, valid), each TURN Allocate binds its relay UDP socket within the range instead of using OS ephemeral port assignment. Required for NAT port-forwarding deployments where only a known range is forwarded from the router to the TURN host.
- New private `CreateRelaySocket()` helper walks the range from a random start offset (avoids colliding on the low end under concurrency) and falls back to OS ephemeral if every port in the range is in use.

### Rationale
Stock SipSorcery (and rc.1-rc.3 of the fork) binds `new UdpClient(new IPEndPoint(IPAddress.Any, 0))` per allocation - the OS picks from the full ephemeral range (typically 49152-65535 on Linux, 1025-65535 on Windows). Behind a consumer-grade NAT where you cannot forward 16,000+ UDP ports, this makes the TURN relay unreachable even with proper control-channel forwarding. The fix is standard for production TURN: coturn has `--min-port`/`--max-port`, pion has `RelayAddressGenerator` port ranges.

### Upstream candidacy
Drop-in extension (new optional config properties, backward-compatible default). Can be proposed upstream alongside the rc.3 ResolveHmacKey hook as a "TURN REST API + NAT" feature bundle.

## [10.0.5-rc.3] - SpawnDev fork - 2026-04-24

### Added
- **`TurnServerConfig.ResolveHmacKey`** - extension point for ephemeral / rotating / REST-API-issued TURN credentials (RFC 8489 §9.2, the "TURN REST API" pattern used by Twilio, Cloudflare, coturn's `--use-auth-secret`). When set, the server invokes the delegate with each incoming request's STUN USERNAME to resolve the per-request HMAC-SHA1 key for MESSAGE-INTEGRITY. Returning `null` rejects with 401 Unauthorized (unknown / expired username). When left unset, the server falls back to the classic RFC 5389 long-term-credential path using the static `Username` / `Realm` / `Password` triple (existing behavior unchanged).
- `ResolveHmacKeyForRequest(STUNMessage)` dispatcher helper in `TurnServer` that extracts USERNAME and delegates to the resolver. Called once per request before the message-type switch, so Allocate / Refresh / CreatePermission / ChannelBind all share the same resolved key.
- `HandleAllocate` now takes an explicit `byte[]? hmacKey` parameter instead of reading `_hmacKey` directly, so the resolved key propagates correctly through auth.

### Rationale
Classic long-term credentials require the TURN server to hold a user database. The TURN REST API pattern (used by every production TURN-as-a-service offering) lets an app backend mint time-limited `(username, password)` pairs from a shared secret; the server validates by recomputing the HMAC and never touches a user database. Before this change, consuming the fork from a multi-tenant signaling app required a wrapper proxy or a per-tenant server instance. Now a single `TurnServer` can serve any number of tenants with expiry, tracker-gating, or period-rotation enforced by the delegate.

### Upstream candidacy
The shape of this extension point is drop-in to current SipSorcery `main` - no existing callers break, no existing tests change, no new dependencies. Logged as a candidate upstream PR in the fork backlog once verified in production deployment.

## [10.0.5-rc.2] - SpawnDev fork - 2026-04-23

### Added
- Per-association SCTP burst tunables. `SctpAssociation.MaxBurst` + `SctpAssociation.BurstPeriodMilliseconds` expose the RFC 4960 §7.2.2 knobs for deployments where the spec defaults (4 chunks / 50 ms period) cap throughput below link capacity.
- Typical loopback / LAN tuning: `MaxBurst = 32, BurstPeriodMilliseconds = 10` gives ~8x end-to-end throughput improvement at sub-10ms RTT (~0.19 MB/s -> ~1.5 MB/s on measurement bench).
- Defaults preserved for WAN compatibility.
- New regression test `SctpDataSenderUnitTest.Throughput_MaxBurstTunable_ProcessesLargerQueueFaster` (720 chunks, 1008 KB, under 2 s threshold).
- `MAX_BURST` public const retained for API back-compat; instance uses new internal `_maxBurst` field that defaults to the const.

## [10.0.5-rc.1] - SpawnDev fork - 2026-04-23

### Fixed
- SctpDataSender producer-consumer lost-wakeup race that capped data-channel throughput at roughly `MAX_BURST*MTU/BURST_PERIOD` (~100 KB/s for MTU=1300 + default 50ms burst period) on localhost loopback, where SACKs round-trip in microseconds and the Reset-after-send window got hit almost every burst.
- Fix: `_senderMre.Reset()` moved to the TOP of DoSend's loop so Set() fired during the send work is preserved through to the next Wait(burstPeriod), which wakes the thread promptly.
- RFC 4960 §7.2.2 defaults unchanged.
- Measured on regression test `SctpDataSenderUnitTest.Throughput_FastSackWake_ExceedsBurstCeiling` (504 KB loopback, synchronous SACK delivery): pre-fix 5613 ms / 89.8 KB/s -> post-fix 94 ms / 5.4 MB/s (60x speedup).
- Unblocks SpawnDev.ILGPU.P2P's multi-MB tensor transfers.
- Dropped net462 from the test TFM list (fork's lowest supported is net48).

## [10.0.4] - SpawnDev fork - 2026-04-22

### Changed
- Stable release under the new PackageId `SpawnDev.SIPSorcery`.

## [10.0.4-local.1] - SpawnDev fork - 2026-04-22

### Changed
- First release under the new PackageId `SpawnDev.SIPSorcery`. Content unchanged from the earlier "SIPSorcery 10.0.4-pre" fork build that was never distributed publicly. Previously bundled inside SpawnDev.RTC 1.1.1 / 1.1.2-rc.1 nupkgs via workaround - now shipped as a first-class package for clean nuget.org resolution.

---

## Pre-fork upstream history (for reference only)

- **10.0.4-pre** - New SRTP and DTLS implementation (huge thanks to @jimm98y).
- **10.0.3** - Removed null SRTP ciphers.
- **10.0.2** - Removed use of master key index for SRTP.
- **10.0.1** - Support for .NET 10.0 added.
- **8.0.23** - Bug fixes.
- **8.0.22** - Stable release.
- **8.0.21-pre** - Improvements to OPUS encoder wiring.
- **8.0.20-pre** - Improvements to the audio pipeline to avoid consumers needing to handle raw RTP packets.
- **8.0.15-pre** - BouncyCastle update (thanks to @joaoladeiraext).
- **8.0.14** - Fix for OPUS codec using multiple channels.
- **8.0.13** - Added ASP.NET web socket signalling option for WebRTC. Bug fixes.
- **8.0.12** - Bug fixes.
- **8.0.11** - Real-time text (thanks to @xBasov). Bug fixes.
- **8.0.10** - H265 and MJEG packetisation (thanks to @Drescher86), RTCP feedback improvements (thanks to @ispysoftware).
- **8.0.9** - Minor improvements and bug fixes.
- **8.0.7** - Bug fixes and all sipsorcery packages release.
- **8.0.6** - NuGet publish.
- **8.0.4** - Bug fixes.
- **8.0.3** - Bug fixes.
- **8.0.1-pre** - Performance improvements (thanks to @weltmeyer). Add ECDSA as default option for WebRTC DTLS.
- **8.0.0** - RTP header extension improvements (thanks to @ChristopheI). Major version to 8 to reflect highest .net runtime supported.
