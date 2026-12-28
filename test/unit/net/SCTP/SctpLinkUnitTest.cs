//-----------------------------------------------------------------------------
// Filename: SctpLinkUnitTest.cs
//
// Description: The SCTP data sender and receiver over a simulated line, in virtual time: every run is the same and takes milliseconds.
//
// License: 
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//-----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using SIPSorcery.Net;
using Xunit;

namespace SIPSorcery.Net.UnitTests
{
    [Trait("Category", "unit")]
    public class SctpLinkUnitTest
    {
        private const ushort MTU = 1200;

        /// <summary>A line with a delay, a rate, a queue in front of it and losses.</summary>
        private class Line
        {
            /// <summary>One way, in milliseconds.</summary>
            public double Delay = 25;
            public double BytesPerMillisecond = 12500; // 100 Mbit/s
            public int QueuePackets = int.MaxValue;
            /// <summary>The share of packets lost, in both directions.</summary>
            public double Loss;
            /// <summary>Packets arrive in groups, one each so many milliseconds, as they do over Wi-Fi.</summary>
            public double Group;
            /// <summary>Drops a chunk of its own choice.</summary>
            public Func<SctpDataChunk, bool> Drop = c => false;
            public uint FirstTSN = 1000;

            public double Milliseconds;
            public int Sent, Duplicates;

            /// <summary>Sends <paramref name="chunks"/> packets and returns when the last one has been delivered in order.</summary>
            public Line Transfer(int chunks, int seed = 1)
            {
                double now = 0, lineFree = 0;
                long order = 0;
                var epoch = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                var random = new Random(seed);
                var events = new SortedDictionary<(double, long), Action>();
                var seen = new HashSet<uint>();
                bool isDone = false, isRoundDue = false;
                long round = 0;

                void At(double time, Action action) => events.Add((time, order++), action);
                double Arrival(double time) => Group > 0 ? Math.Ceiling(time / Group) * Group : time;

                var receiver = new SctpDataReceiver(SctpAssociation.DEFAULT_ADVERTISED_RECEIVE_WINDOW, MTU, FirstTSN);
                SctpDataSender sender = null;

                void Round(double time)
                {
                    long mine = ++round;
                    At(time, () =>
                    {
                        if (mine == round)
                        {
                            isRoundDue = false;
                            Round(now + sender.SendDue());
                        }
                    });
                }

                sender = new SctpDataSender("line", chunk =>
                {
                    Sent++;
                    double wait = Math.Max(0, lineFree - now);
                    if (random.NextDouble() < Loss || Drop(chunk) || wait * BytesPerMillisecond / MTU > QueuePackets)
                    {
                        return;
                    }
                    lineFree = now + wait + chunk.UserData.Length / BytesPerMillisecond;
                    At(Arrival(lineFree + Delay), () =>
                    {
                        if (!seen.Add(chunk.TSN))
                        {
                            Duplicates++;
                        }
                        receiver.OnDataChunk(chunk);
                        isDone = receiver.CumulativeAckTSN == unchecked(FirstTSN + (uint)chunks - 1);
                        var sack = receiver.GetSackChunk();
                        if (sack == null || random.NextDouble() < Loss)
                        {
                            return;
                        }
                        At(Arrival(now + Delay), () =>
                        {
                            sender.GotSack(sack);
                            if (!isRoundDue)
                            {
                                isRoundDue = true;
                                Round(now + 0.05); // the send thread wakes up
                            }
                        });
                    });
                }, MTU, FirstTSN, SctpAssociation.DEFAULT_ADVERTISED_RECEIVE_WINDOW);
                sender._clock = () => epoch.AddMilliseconds(now);

                for (int i = 0; i < chunks; i++)
                {
                    sender.SendData(0, 0, new byte[MTU]);
                }
                Round(0);
                while (!isDone && now < 600000)
                {
                    var next = events.First();
                    events.Remove(next.Key);
                    now = next.Key.Item1;
                    next.Value();
                }
                Assert.True(isDone, $"not delivered after {now:F0} ms");
                Milliseconds = now;
                return this;
            }
        }

        /// <summary>
        /// 6 MB over 100 Mbit/s with 50 ms there and back. When SACKs came in groups the sender sent one burst of four packets for the
        /// whole group and then waited: 69 seconds over Wi-Fi, 0.7 seconds in the same room.
        /// </summary>
        [Theory]
        [InlineData(25, 12500, 0, 2000)]
        [InlineData(25, 12500, 5, 2000)]
        [InlineData(0.25, 125000, 0, 80)]
        public void GoodLine_IsUsed(double delay, double rate, double group, double limit)
        {
            var line = new Line { Delay = delay, BytesPerMillisecond = rate, Group = group }.Transfer(5000);
            Assert.True(line.Milliseconds < limit, $"{line.Milliseconds:F0} ms, expected less than {limit}");
            Assert.Equal(5000, line.Sent);
        }

        /// <summary>
        /// The queue in front of a 10 Mbit/s line holds 20 packets. The sender filled it all the time: half as much again was sent, and it took twice as long.
        /// </summary>
        [Fact]
        public void FullQueue_BacksOff()
        {
            var line = new Line { BytesPerMillisecond = 1250, QueuePackets = 20 }.Transfer(5000);
            Assert.True(line.Milliseconds < 6000, $"{line.Milliseconds:F0} ms");
            Assert.True(line.Sent < 5000 * 1.02, $"{line.Sent} packets sent for 5000");
            Assert.Equal(0, line.Duplicates);
        }

        /// <summary>
        /// Losses without a queue. A sender that takes each for a full line needs 2.8 seconds here, one that falls back to a single packet 6.
        /// </summary>
        [Fact]
        public void DamagedPackets_LittleSlower()
        {
            var runs = Enumerable.Range(1, 101).Select(seed => new Line { Loss = 0.03 }.Transfer(500, seed)).ToList();
            var times = runs.Select(x => x.Milliseconds).OrderBy(x => x).ToList();
            Assert.True(times[50] < 2000, $"median {times[50]:F0} ms");
            Assert.True(times[100] < 6000, $"worst {times[100]:F0} ms");
            Assert.True(runs.Sum(x => x.Duplicates) < 0.002 * 500 * runs.Count, $"{runs.Sum(x => x.Duplicates)} packets arrived twice in {runs.Count} runs");
        }

        /// <summary>
        /// The first packets of a connection, one or more of them lost. The receiver said nothing until it had the very first, so the
        /// sender waited three seconds for its timer, each time.
        /// </summary>
        [Theory]
        [InlineData(1000u)]
        [InlineData(0u)]
        [InlineData(uint.MaxValue - 1)]
        public void FirstPacketLost_NoticedAtOnce(uint first)
        {
            var line = new Line { FirstTSN = first, Drop = c => c.TSN == first && c.SendCount == 1 }.Transfer(8);
            Assert.True(line.Milliseconds < 250, $"{line.Milliseconds:F0} ms");
            Assert.Equal(9, line.Sent);
        }

        /// <summary>Losses while the TSN wraps to zero cost no more than others: the gap blocks stay in the order of the chunks.</summary>
        [Fact]
        public void LossAtTheWrap_LikeAnyOther()
        {
            double[] Times(uint first) => Enumerable.Range(1, 40).Select(seed =>
                new Line { FirstTSN = first, Loss = 0.03 }.Transfer(300, seed).Milliseconds).ToArray();
            Assert.Equal(Times(1000), Times(uint.MaxValue - 150));
        }

        /// <summary>
        /// Small messages at the start of a connection over a bad line: all of them arrive soon. The worst of these 200 took 33 seconds.
        /// </summary>
        [Fact]
        public void SmallStart_BadLine_NoLongWait()
        {
            var worst = Enumerable.Range(1, 200).Select(seed => new Line { Loss = 0.03 }.Transfer(5, seed).Milliseconds).Max();
            Assert.True(worst < 3000, $"the worst took {worst:F0} ms");
        }
    }
}
