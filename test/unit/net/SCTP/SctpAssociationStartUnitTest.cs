//-----------------------------------------------------------------------------
// Filename: SctpAssociationStartUnitTest.cs
//
// Description: The start of an SCTP association when a side is slow or a packet is lost.
//
// License:
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//-----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SIPSorcery.Net.UnitTests
{
    [Trait("Category", "unit")]
    public class SctpAssociationStartUnitTest
    {
        public SctpAssociationStartUnitTest(Xunit.Abstractions.ITestOutputHelper output)
        {
            SIPSorcery.UnitTests.TestLogHelper.InitTestLogger(output);
        }

        /// <summary>
        /// One side is held up for 6 s between the DTLS handshake and the start of its SCTP, as on a PC whose cores are all busy. The other
        /// side gave up after 2 s and closed its SCTP for good: "connected", and no data channel ever opened.
        /// </summary>
        [Fact]
        public async Task ChannelOpensWhenThePeerIsSlow()
        {
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var alice = new RTCPeerConnection();
            var channel = await alice.createDataChannel("dc", null);
            channel.onopen += () => opened.TrySetResult(true);
            var offer = alice.createOffer();
            await alice.setLocalDescription(offer);
            var bob = new RTCPeerConnection();
            bool heldUp = false;
            bob.onconnectionstatechange += state =>
            {
                if (state == RTCPeerConnectionState.connected) // raised before SCTP is started
                {
                    heldUp = true;
                    Thread.Sleep(6000);
                }
            };
            Assert.Equal(SetDescriptionResultEnum.OK, bob.setRemoteDescription(offer));
            var answer = bob.createAnswer();
            await bob.setLocalDescription(answer);
            Assert.Equal(SetDescriptionResultEnum.OK, alice.setRemoteDescription(answer));

            var winner = await Task.WhenAny(opened.Task, Task.Delay(20000));
            var states = $"alice {alice.connectionState}, SCTP {alice.sctp.state}";
            alice.close();
            bob.close();

            Assert.True(heldUp, "the peer was not held up, so this run says nothing");
            Assert.True(winner == opened.Task, $"the data channel did not open: {states}");
        }

        /// <summary>
        /// The whole start is over before the call that sent the INIT returns. The timer for its repeats was made only then, nobody stopped it,
        /// and after its last repeat it closed the association that had been working for 4 s.
        /// </summary>
        [Fact]
        public async Task QuickStartLeavesNoTimerBehind()
        {
            var a = new DirectTransport();
            var b = new DirectTransport { Peer = a };
            a.Peer = b;

            a.Association.Init();
            Assert.Equal(SctpAssociationState.Established, a.Association.State);
            Assert.Equal(SctpAssociationState.Established, b.Association.State);
            await Task.Delay(5500);
            int inits = a.Sent.Count(x => x == SctpChunkType.INIT);
            var state = a.Association.State;
            a.Association.StopSending();
            b.Association.StopSending();

            Assert.Equal(SctpAssociationState.Established, state);
            Assert.Equal(1, inits);
        }

        /// <summary>
        /// A COOKIE ACK is lost, so the peer sends its COOKIE ECHO again. It must be answered again (RFC 4960 5.2.4 D), else the peer never
        /// gets past the start.
        /// </summary>
        [Fact]
        public void RepeatedCookieEchoIsAnsweredAgain()
        {
            var a = new DirectTransport { DropsReceived = SctpChunkType.COOKIE_ACK };
            var b = new DirectTransport { Peer = a };
            a.Peer = b;

            a.Association.Init();
            Assert.Equal(SctpAssociationState.CookieEchoed, a.Association.State);
            Assert.Equal(SctpAssociationState.Established, b.Association.State);

            a.DropsReceived = null;
            bool established = SpinWait.SpinUntil(() => a.Association.State == SctpAssociationState.Established, 3000);
            a.Association.StopSending();
            b.Association.StopSending();

            Assert.True(established, $"still {a.Association.State} after the COOKIE ECHO was repeated");
            Assert.Equal(2, b.Sent.Count(x => x == SctpChunkType.COOKIE_ACK));
        }

        /// <summary>
        /// Both sides start, and the INIT of this one got lost. The COOKIE ECHO of the peer makes the association all the same
        /// (RFC 4960 5.2.4), without waiting for the repeat.
        /// </summary>
        [Fact]
        public void CookieEchoIsTakenWhileOwnInitIsUnanswered()
        {
            var b = new DirectTransport();
            b.Association.Init(); // no peer yet: lost
            Assert.Equal(SctpAssociationState.CookieWait, b.Association.State);

            var a = new DirectTransport { Peer = b };
            b.Peer = a;
            a.Association.Init();
            var states = (a.Association.State, b.Association.State);
            a.Association.StopSending();
            b.Association.StopSending();

            Assert.Equal((SctpAssociationState.Established, SctpAssociationState.Established), states);
        }

        /// <summary>
        /// A closed transport sends nothing any more: the repeats have no limit on a DTLS connection, so its end has to end them.
        /// </summary>
        [Fact]
        public async Task StoppedAssociationRepeatsNothing()
        {
            var a = new DirectTransport();
            a.Association.Init();
            a.Association.StopSending();
            await Task.Delay(2500);
            Assert.Equal(1, a.Sent.Count(x => x == SctpChunkType.INIT));
        }

        /// <summary>Hands each packet to the peer inside the call that sends it, with the rules of <see cref="RTCSctpTransport"/>.</summary>
        private class DirectTransport : SctpTransport
        {
            public readonly SctpAssociation Association;
            public readonly List<SctpChunkType> Sent = new List<SctpChunkType>();
            public DirectTransport Peer;
            public SctpChunkType? DropsReceived;

            public DirectTransport()
            {
                Association = new SctpAssociation(this, null, 5000, 5000, 1200, 0);
            }

            public override void Send(string associationID, byte[] buffer, int offset, int length)
            {
                var packet = SctpPacket.Parse(buffer, offset, length);
                Sent.AddRange(packet.Chunks.Select(x => x.KnownType.Value));
                Peer?.Received(packet);
            }

            protected override SctpTransportCookie GetInitAckCookie(ushort sourcePort, ushort destinationPort, uint remoteTag, uint remoteTSN,
                uint remoteARwnd, string remoteEndPoint, int lifeTimeExtension = 0)
            {
                var cookie = base.GetInitAckCookie(sourcePort, destinationPort, remoteTag, remoteTSN, remoteARwnd, remoteEndPoint, lifeTimeExtension);
                cookie.Tag = Association.VerificationTag;
                cookie.TSN = Association.TSN;
                return cookie;
            }

            private void Received(SctpPacket packet)
            {
                var type = packet.Chunks[0].KnownType;
                if (type == DropsReceived)
                {
                    return;
                }
                if (type == SctpChunkType.INIT)
                {
                    GotInit(packet, null);
                }
                else if (type == SctpChunkType.COOKIE_ECHO)
                {
                    try
                    {
                        Association.GotCookie(GetCookie(packet));
                    }
                    catch (ApplicationException)
                    {
                        // Logged and passed over by the transport of a peer connection.
                    }
                }
                else
                {
                    Association.OnPacketReceived(packet);
                }
            }
        }
    }
}
