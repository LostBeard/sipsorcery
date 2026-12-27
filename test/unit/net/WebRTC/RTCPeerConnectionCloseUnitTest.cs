//-----------------------------------------------------------------------------
// Filename: RTCPeerConnectionCloseUnitTest.cs
//
// Description: What a closed peer connection must leave behind: nothing that runs.
//
// License:
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//-----------------------------------------------------------------------------

using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SIPSorcery.Net.UnitTests
{
    [Trait("Category", "unit")]
    public class RTCPeerConnectionCloseUnitTest
    {
        public RTCPeerConnectionCloseUnitTest(Xunit.Abstractions.ITestOutputHelper output)
        {
            SIPSorcery.UnitTests.TestLogHelper.InitTestLogger(output);
        }

        /// <summary>
        /// Two connected peers, one closes, then the other. Neither may keep its SCTP send thread: the one that closed second kept it for
        /// the life of the process, one thread for every peer that left.
        /// </summary>
        [Fact]
        public async Task ClosedPeersKeepNoSendThread()
        {
            var opened = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var alice = new RTCPeerConnection();
            var channel = await alice.createDataChannel("dc", null);
            channel.onopen += () => opened.TrySetResult(true);
            var offer = alice.createOffer();
            await alice.setLocalDescription(offer);
            var bob = new RTCPeerConnection();
            Assert.Equal(SetDescriptionResultEnum.OK, bob.setRemoteDescription(offer));
            var answer = bob.createAnswer();
            await bob.setLocalDescription(answer);
            Assert.Equal(SetDescriptionResultEnum.OK, alice.setRemoteDescription(answer));
            Assert.Same(opened.Task, await Task.WhenAny(opened.Task, Task.Delay(10000)));

            var first = bob.sctp.RTCSctpAssociation;
            var second = alice.sctp.RTCSctpAssociation;
            Assert.True(first.IsSenderRunning && second.IsSenderRunning, "both send threads run while connected");

            bob.close();
            await Task.Delay(300);
            alice.close();

            Assert.True(SpinWait.SpinUntil(() => !first.IsSenderRunning, 1500), "the peer that closed first still has its send thread");
            Assert.True(SpinWait.SpinUntil(() => !second.IsSenderRunning, 1500), "the peer that closed second still has its send thread");
        }
    }
}
