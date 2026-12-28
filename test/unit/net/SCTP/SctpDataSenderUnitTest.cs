//-----------------------------------------------------------------------------
// Filename: SctpDataSenderUnitTest.cs
//
// Description: Unit tests for the SctpDataSender class.
//
// Author(s):
// Aaron Clauson (aaron@sipsorcery.com)
// 
// History:
// 05 Apr 2021	Aaron Clauson	Created, Dublin, Ireland.
//
// License: 
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//-----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SIPSorcery.Sys;
using Xunit;

namespace SIPSorcery.Net.UnitTests
{
    public class SctpDataSenderUnitTest
    {
        private ILogger logger = null;

        public SctpDataSenderUnitTest(Xunit.Abstractions.ITestOutputHelper output)
        {
            logger = SIPSorcery.UnitTests.TestLogHelper.InitTestLogger(output);
        }

        /// <summary>
        /// Tests that a small buffer, less than MTU, gets processed correctly.
        /// </summary>
        [Fact]
        public async Task SmallBufferSend()
        {
            BlockingCollection<byte[]> inStm = new BlockingCollection<byte[]>();
            BlockingCollection<byte[]> outStm = new BlockingCollection<byte[]>();
            var mockTransport = new MockB2BSctpTransport(outStm, inStm);
            SctpAssociation assoc = new SctpAssociation(mockTransport, null, 5000, 5000, 1400, 0);

            SctpDataSender sender = new SctpDataSender("dummy", assoc.SendChunk, 1400, 0, 1000);
            sender.StartSending();
            sender.SendData(0, 0, new byte[] { 0x00, 0x01, 0x02 });

            await Task.Delay(100);

            Assert.Single(outStm);

            byte[] sendBuffer = outStm.Single();
            SctpPacket pkt = SctpPacket.Parse(sendBuffer, 0, sendBuffer.Length);

            Assert.NotNull(pkt);
            Assert.NotNull(pkt.Chunks.Single() as SctpDataChunk);

            var datachunk = pkt.Chunks.Single() as SctpDataChunk;

            Assert.Equal("000102", datachunk.UserData.HexStr());
        }

        /// <summary>
        /// Tests that the congestion window gets filled up, and no further: the next chunk waits for a SACK.
        /// </summary>
        [Fact]
        public void FillCongestionWindow()
        {
            ushort mtu = 1400;
            int sent = 0;
            SctpDataSender sender = new SctpDataSender("dummy", (chunk) => sent++, mtu, 0, SctpAssociation.DEFAULT_ADVERTISED_RECEIVE_WINDOW);
            sender._clock = () => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

            Assert.Equal(SctpDataSender.INITIAL_WINDOW_PACKETS * mtu, sender._congestionWindow);

            for (int i = 0; i < 40; i++)
            {
                sender.SendData(0, 0, new byte[mtu]);
            }
            for (int i = 0; i < 20; i++)
            {
                sender.SendDue();
            }

            Assert.Equal((int)SctpDataSender.INITIAL_WINDOW_PACKETS, sent);
            Assert.Equal(sender._congestionWindow, sender._outstandingBytes);
        }

        /// <summary>The peer's receive window is respected, and one chunk asks whether a closed one has opened again.</summary>
        [Fact]
        public void ReceiveWindow_IsNotOverrun()
        {
            ushort mtu = 1000;
            int sent = 0;
            SctpDataSender sender = new SctpDataSender("dummy", (chunk) => sent++, mtu, 0, 3500);
            sender._clock = () => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            for (int i = 0; i < 40; i++)
            {
                sender.SendData(0, 0, new byte[mtu]);
            }
            for (int i = 0; i < 20; i++)
            {
                sender.SendDue();
            }
            Assert.Equal(3, sent);

            sender.GotSack(new SctpSackChunk(2, 0));
            for (int i = 0; i < 20; i++)
            {
                sender.SendDue();
            }
            Assert.Equal(4, sent);

            sender.GotSack(new SctpSackChunk(3, 5000));
            for (int i = 0; i < 20; i++)
            {
                sender.SendDue();
            }
            Assert.Equal(9, sent);
        }

        /// <summary>
        /// Regression test for the DoSend Reset-race (producer-consumer lost-wakeup).
        /// Before the fix, <c>_senderMre.Reset()</c> ran AFTER the send work, so any
        /// <c>Set()</c> fired by an incoming SACK in the window between the last chunk
        /// sent and the Reset was wiped, and the thread blocked for the full
        /// <see cref="SctpDataSender.BURST_PERIOD_MILLISECONDS"/> (50 ms) before noticing
        /// more cwnd was available. This capped throughput at
        /// <c>MAX_BURST * MTU / BURST_PERIOD = 4 * 1300 / 50 ms = 104 KB/s</c> even on
        /// localhost loopback where SACKs round-trip in microseconds.
        ///
        /// With the fix (Reset moved to the TOP of the loop, preserving Set-during-send
        /// for the next Wait), 500 KB ships in well under 500 ms on any reasonable
        /// machine - the bottleneck becomes the ManualResetEventSlim wake latency
        /// (sub-millisecond), not the 50 ms burst period.
        ///
        /// Pre-fix expected: 500 KB / 104 KB/s = ~4800 ms + slow-start ramp = ~5+ seconds.
        /// Post-fix expected: under 500 ms.
        /// Threshold set at 2000 ms to leave slack for CI jitter while still proving
        /// we're not on the broken 100-KB/s ceiling.
        /// </summary>
        [Fact]
        public async Task Throughput_FastSackWake_ExceedsBurstCeiling()
        {
            uint arwnd = SctpAssociation.DEFAULT_ADVERTISED_RECEIVE_WINDOW;
            ushort mtu = 1400;
            uint initialTSN = 0;

            SctpDataReceiver receiver = new SctpDataReceiver(arwnd, mtu, initialTSN);
            SctpDataSender sender = new SctpDataSender("throughput-probe", null, mtu, initialTSN, arwnd);

            // Deliver data + SACK synchronously on the sender's own DoSend thread - the
            // worst case for the Reset race, because the SACK's Set() fires BEFORE the
            // Reset that wiped it pre-fix.
            Action<SctpDataChunk> doSend = (chunk) =>
            {
                receiver.OnDataChunk(chunk);
                sender.GotSack(receiver.GetSackChunk());
            };
            sender._sendDataChunk = doSend;
            sender.StartSending();

            // 360 chunks of 1400 bytes = 504 KB. Large enough to exit slow-start and
            // enter the steady-state where the race would dominate, small enough that
            // a fast machine finishes in milliseconds.
            const int chunksToSend = 360;
            var buffer = new byte[mtu];

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < chunksToSend; i++)
            {
                sender.SendData(0, 0, buffer);
            }

            // Wait for all chunks to be acknowledged by the receiver.
            uint expectedAckTSN = (uint)(chunksToSend - 1);
            while (receiver.CumulativeAckTSN != expectedAckTSN && sw.ElapsedMilliseconds < 10000)
            {
                await Task.Delay(5);
            }
            sw.Stop();

            Assert.Equal(expectedAckTSN, receiver.CumulativeAckTSN);
            Assert.True(sw.ElapsedMilliseconds < 2000,
                $"Throughput regression: {chunksToSend * mtu} bytes took {sw.ElapsedMilliseconds} ms " +
                $"(effective {(double)(chunksToSend * mtu) / sw.ElapsedMilliseconds:F1} KB/s). " +
                $"Expected under 2000 ms with SACK-wake race fix. Pre-fix throughput is " +
                $"capped at ~104 KB/s by the Reset race, giving ~{chunksToSend * mtu / 104} ms.");
        }

        /// <summary>
        /// Regression test for the per-association <c>_maxBurst</c> tunable added in
        /// SpawnDev.SIPSorcery 10.0.5-rc.2. RFC 4960 §7.2.2's default <c>MAX_BURST = 4</c>
        /// caps throughput at <c>MAX_BURST * MTU / RTT</c>, which is conservative for WAN
        /// but under-provisioned for sub-10ms-RTT loopback/LAN. The tunable lets consumers
        /// raise it when they know the link tolerates it. This test drives double the
        /// workload (720 chunks vs the 360 of the baseline Reset-race benchmark) with
        /// <c>_maxBurst = 32</c> and asserts completion still under the same 2000 ms
        /// budget - proves the knob is plumbed (if it weren't, burstSize would stay pinned
        /// at 4 and this test would slow down proportionally to the doubled workload).
        /// </summary>
        [Fact]
        public async Task Throughput_MaxBurstTunable_ProcessesLargerQueueFaster()
        {
            uint arwnd = SctpAssociation.DEFAULT_ADVERTISED_RECEIVE_WINDOW;
            ushort mtu = 1400;
            uint initialTSN = 0;

            SctpDataReceiver receiver = new SctpDataReceiver(arwnd, mtu, initialTSN);
            SctpDataSender sender = new SctpDataSender("maxburst-probe", null, mtu, initialTSN, arwnd);
            sender._maxBurst = 32; // default 4; tuned for loopback/LAN

            Action<SctpDataChunk> doSend = (chunk) =>
            {
                receiver.OnDataChunk(chunk);
                sender.GotSack(receiver.GetSackChunk());
            };
            sender._sendDataChunk = doSend;
            sender.StartSending();

            const int chunksToSend = 720;
            var buffer = new byte[mtu];

            var sw = Stopwatch.StartNew();
            for (int i = 0; i < chunksToSend; i++)
            {
                sender.SendData(0, 0, buffer);
            }

            uint expectedAckTSN = (uint)(chunksToSend - 1);
            while (receiver.CumulativeAckTSN != expectedAckTSN && sw.ElapsedMilliseconds < 10000)
            {
                await Task.Delay(5);
            }
            sw.Stop();

            Assert.Equal(expectedAckTSN, receiver.CumulativeAckTSN);
            Assert.True(sw.ElapsedMilliseconds < 2000,
                $"Throughput regression: {chunksToSend * mtu} bytes took {sw.ElapsedMilliseconds} ms " +
                $"with _maxBurst = 32. Expected the higher burst size to keep doubled workload under the " +
                $"same 2000 ms threshold as the 360-chunk baseline.");
        }

        /// <summary>
        /// A whole flight is lost once and everything sent again arrives. RFC 4960 6.3.3: the retransmission timer doubles once
        /// when it expires, and all outstanding chunks go out again as the congestion window allows. The sender left retransmit
        /// mode at every SACK and doubled the timer again for the next lost chunk, so they went out after about 1, 2, 4 and 8
        /// seconds, and with the window at one MTU nothing new was sent meanwhile.
        /// </summary>
        [Fact]
        public async Task LostFlight_BacksOffOnce_NotOncePerChunk()
        {
            uint arwnd = SctpAssociation.DEFAULT_ADVERTISED_RECEIVE_WINDOW;
            ushort mtu = 1400;
            const uint warmUp = 8, lost = 4;

            SctpDataReceiver receiver = new SctpDataReceiver(arwnd, mtu, 0);
            SctpDataSender sender = new SctpDataSender("lost-flight", null, mtu, 0, arwnd);
            var sw = new Stopwatch();
            var resent = new ConcurrentQueue<string>();
            int dropped = 0;

            sender._sendDataChunk = (chunk) =>
            {
                if (chunk.TSN >= warmUp && chunk.SendCount == 1)
                {
                    Interlocked.Increment(ref dropped);
                    return;
                }
                if (chunk.SendCount > 1)
                {
                    resent.Enqueue($"{chunk.TSN} at {sw.ElapsedMilliseconds} ms");
                }
                receiver.OnDataChunk(chunk);
                sender.GotSack(receiver.GetSackChunk());
            };
            sender.StartSending();

            // Gives the sender its round trip time, so that the timer stands at its minimum of one second.
            for (uint i = 0; i < warmUp; i++)
            {
                sender.SendData(0, 0, new byte[mtu]);
            }
            Assert.True(SpinWait.SpinUntil(() => receiver.CumulativeAckTSN == warmUp - 1, 5000), "the warm-up was not acknowledged");

            sw.Start();
            for (uint i = 0; i < lost; i++)
            {
                sender.SendData(0, 0, new byte[mtu]);
            }
            while (receiver.CumulativeAckTSN != warmUp + lost - 1 && sw.ElapsedMilliseconds < 20000)
            {
                await Task.Delay(10);
            }
            sw.Stop();
            sender.Close();

            string said = $"{sw.ElapsedMilliseconds} ms, dropped {dropped}, sent again: {string.Join(", ", resent)}";
            logger.LogDebug("{Said}", said);
            Assert.Equal((int)lost, dropped);
            Assert.True(receiver.CumulativeAckTSN == warmUp + lost - 1, $"never recovered: {said}");
            Assert.True(sw.ElapsedMilliseconds < 3000, $"one timer expiry should recover the flight: {said}");
        }

        /// <summary>
        /// A sender that has sent a flight of <paramref name="count"/> chunks at once. There is no send thread and no time passes: the test
        /// gives the acknowledgements and calls <see cref="SctpDataSender.SendDue"/> itself.
        /// </summary>
        private static (SctpDataSender Sender, List<SctpDataChunk> Sent) SendFlight(int count, uint initialTSN)
        {
            ushort mtu = 1000;
            var sent = new List<SctpDataChunk>();
            SctpDataSender sender = new SctpDataSender("flight", sent.Add, mtu, initialTSN, SctpAssociation.DEFAULT_ADVERTISED_RECEIVE_WINDOW);
            sender._clock = () => new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            sender._congestionWindow = 100000;
            sender._maxBurst = count;
            for (int i = 0; i < count; i++)
            {
                sender.SendData(0, 0, new byte[mtu]);
            }
            sender.SendDue();
            Assert.Equal(count, sent.Count);
            return (sender, sent);
        }

        private static void Sack(SctpDataSender sender, uint cumulativeTsnAck, params (int Start, int End)[] blocks)
        {
            var sack = new SctpSackChunk(cumulativeTsnAck, SctpAssociation.DEFAULT_ADVERTISED_RECEIVE_WINDOW);
            sack.GapAckBlocks.AddRange(blocks.Select(b => new SctpTsnGapBlock { Start = (ushort)b.Start, End = (ushort)b.End }));
            sender.GotSack(sack);
            sender.SendDue();
        }

        /// <summary>
        /// RFC 4960 7.2.4 (5): one chunk of a flight is lost. Until its second copy arrives, every further SACK of that flight still reports
        /// it missing, and that is no reason for a third. The sender started to count again and sent one copy for each three SACKs.
        /// If the second copy is lost too, SACKs for what was sent after it say so, without waiting for the timer.
        /// </summary>
        [Fact]
        public void LostChunk_SentAgainOncePerLoss()
        {
            const uint first = 100, lost = 103;
            const int flight = 24;
            var (sender, sent) = SendFlight(flight, first);
            int Copies() => sent.Count(c => c.TSN == lost);

            Sack(sender, lost - 1);
            for (int end = 2; end <= flight - 3; end++)
            {
                Sack(sender, lost - 1, (2, end));
            }
            Assert.Equal(2, Copies());

            int before = sent.Count;
            for (int i = 0; i < 4; i++)
            {
                sender.SendData(0, 0, new byte[1000]);
                sender.SendDue();
            }
            Assert.Equal(before + 4, sent.Count); // new data goes on during the recovery

            for (int end = flight - 2; end <= flight; end++)
            {
                Assert.Equal(2, Copies());
                Sack(sender, lost - 1, (2, end));
            }
            Assert.Equal(3, Copies());
        }

        /// <summary>
        /// RFC 4960 7.2.3 and 7.2.4: a loss reported by SACKs halves the window, once for everything that was under way. It fell to one
        /// packet, as if the timer had expired, and a second loss of the same flight cut it again.
        /// </summary>
        [Fact]
        public void TwoLossesOfOneFlight_HalveTheWindowOnce()
        {
            var (sender, sent) = SendFlight(24, 0);

            // 3 is lost and 20 is lost. 3 is repaired while the SACKs have not come as far as 20 yet.
            Sack(sender, 2);
            for (int end = 2; end <= 5; end++)
            {
                Sack(sender, 2, (2, end));
            }
            Assert.Equal(2, sent.Count(c => c.TSN == 3));
            Assert.Equal(50000u, sender._congestionWindow);
            Sack(sender, 19);
            for (int end = 2; end <= 4; end++)
            {
                Sack(sender, 19, (2, end));
            }
            Assert.Equal(2, sent.Count(c => c.TSN == 20));
            Assert.Equal(50000u, sender._congestionWindow);
        }

        /// <summary>A connection that sends little learns nothing about the line: its window stays as it is (RFC 4960 7.2.1).</summary>
        [Fact]
        public void LittleData_WindowDoesNotGrow()
        {
            var (sender, sent) = SendFlight(1, 0);
            for (uint tsn = 0; tsn < 200; tsn++)
            {
                Sack(sender, tsn);
                sender.SendData(0, 0, new byte[1000]);
                sender.SendDue();
            }
            Assert.Equal(201, sent.Count);
            Assert.Equal(100000u, sender._congestionWindow);
        }

        /// <summary>
        /// The first chunk of the association is lost. A browser then acknowledges the TSN before it, with the rest as gaps; the sender
        /// ignored that and waited for its first timer, three seconds.
        /// </summary>
        [Theory]
        [InlineData(1000u)]
        [InlineData(0u)]
        public void FirstChunkLost_PeerReportsIt_SentAgainAtOnce(uint first)
        {
            var (sender, sent) = SendFlight(8, first);
            for (int end = 2; end <= 4; end++)
            {
                Sack(sender, unchecked(first - 1), (2, end));
            }
            Assert.Equal(2, sent.Count(c => c.TSN == first));
        }

        /// <summary>Gap blocks out of order count as well: earlier versions send them so where the TSN wraps to zero.</summary>
        [Fact]
        public void GapBlocksOutOfOrder_AllCount()
        {
            var (sender, _) = SendFlight(8, 100);
            Sack(sender, 100, (6, 7), (2, 3));
            Assert.Equal(3000u, sender._outstandingBytes);
        }

        /// <summary>Gap blocks that no receiver can mean are ignored, and the sender goes on.</summary>
        [Theory]
        [InlineData(2, 65535)]
        [InlineData(65535, 65535)]
        [InlineData(5, 4)]
        [InlineData(0, 0)]
        public async Task InvalidGapBlock_Ignored(int start, int end)
        {
            var (sender, _) = SendFlight(8, 100);
            Sack(sender, 101);
            var bad = Task.Factory.StartNew(() => Sack(sender, 101, (start, end)), TaskCreationOptions.LongRunning);
            Assert.True(await Task.WhenAny(bad, Task.Delay(3000)) == bad, "the SACK is still being processed after 3 s");
            await bad;
            Assert.Equal(6000u, sender._outstandingBytes);
            Sack(sender, 107);
            Assert.Equal(0u, sender._outstandingBytes);
        }
    }
}
