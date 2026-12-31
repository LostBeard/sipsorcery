//-----------------------------------------------------------------------------
// Filename: RTPChannelUnitTest.cs
//
// Description: Unit tests for the RTPChannel class.
//
// Author(s):
// Aaron Clauson (aaron@sipsorcery.com)
//
// History:
// 01 May 2020	Aaron Clauson	Created, Dublin, Ireland.
//
// License: 
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//-----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SIPSorcery.Sys;
using Xunit;

namespace SIPSorcery.Net.UnitTests
{
    [Trait("Category", "unit")]
    public class RTPChannelUnitTest
    {
        private const int TEST_TIMEOUT_SECONDS = 2;

        private Microsoft.Extensions.Logging.ILogger logger = null;

        public RTPChannelUnitTest(Xunit.Abstractions.ITestOutputHelper output)
        {
            logger = SIPSorcery.UnitTests.TestLogHelper.InitTestLogger(output);
        }

        /// <summary>
        /// Tests that multiple RTP channels can be created during a short space of time.
        /// </summary>
        [Fact]
        public void RtpChannelCreateManyUnitTest()
        {
            logger.LogDebug("--> {MethodName}", System.Reflection.MethodBase.GetCurrentMethod().Name);
            logger.BeginScope(System.Reflection.MethodBase.GetCurrentMethod().Name);

            List<RTPChannel> channels = new List<RTPChannel>();

            for (int i = 0; i < 10; i++)
            {
                RTPChannel channel = new RTPChannel(true, null);
                channels.Add(channel);
            }

            Assert.Equal(10, channels.Count);

            foreach (var channel in channels)
            {
                channel.Close("normal");
            }
        }

        /// <summary>
        /// Tests that two RTP channels can communicate.
        /// </summary>
        [Fact]
        public async Task RtpChannelLoopbackUnitTest()
        {
            logger.LogDebug("--> {MethodName}", System.Reflection.MethodBase.GetCurrentMethod().Name);
            logger.BeginScope(System.Reflection.MethodBase.GetCurrentMethod().Name);

            RTPChannel channel1 = new RTPChannel(false, null);

            bool testResult = false;
            ManualResetEventSlim testCompleteEvent = new ManualResetEventSlim(false);

            RTPChannel channel2 = new RTPChannel(false, null);
            channel2.OnRTPDataReceived += (lep, rep, pkt) =>
            {
                logger.LogDebug("RTP data receive packet length {Length}.", pkt.Length);
                testResult = true;
                testCompleteEvent.Set();
            };

            channel1.Start();
            channel2.Start();

            // Give the socket receive tasks time to fire up.
            await Task.Delay(1000);

            IPAddress channel2Address = (channel2.RTPLocalEndPoint.AddressFamily == AddressFamily.InterNetworkV6) ? IPAddress.IPv6Loopback : IPAddress.Loopback;
            IPEndPoint channel2Dst = new IPEndPoint(channel2Address, channel2.RTPPort);

            logger.LogDebug("Attempting to send packet from {LocalEndPoint} to {RemoteEndPoint}.", channel1.RTPLocalEndPoint, channel2Dst);

            var sendResult = channel1.Send(RTPChannelSocketsEnum.RTP, channel2Dst, new byte[] { 0x02 }); // 0x00 & 0x01 are STUN packets.

            logger.LogDebug("Send result {SendResult}.", sendResult);

            testCompleteEvent.Wait(TimeSpan.FromSeconds(TEST_TIMEOUT_SECONDS));

            Assert.True(testResult);

            channel1.Close("normal");
            channel2.Close("normal");

            logger.LogDebug("Test complete.");
        }

        /// <summary>
        /// Tests that two RTP channels can communicate when they are instantiated with a
        /// specific IPv4 bind address.
        /// </summary>
        [Fact]
        public async Task RtpChannelWithIPv4BindAddressLoopbackUnitTest()
        {
            logger.LogDebug("--> {MethodName}", System.Reflection.MethodBase.GetCurrentMethod().Name);
            logger.BeginScope(System.Reflection.MethodBase.GetCurrentMethod().Name);

            RTPChannel channel1 = new RTPChannel(false, IPAddress.Loopback);
            RTPChannel channel2 = new RTPChannel(false, IPAddress.Loopback);
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            channel2.OnRTPDataReceived += (lep, rep, pkt) =>
            {
                logger.LogDebug("RTP data receive packet length {Length}.", pkt.Length);
                tcs.TrySetResult(true);
            };

            channel1.Start();
            channel2.Start();

            // Give the socket receive tasks time to fire up.
            await Task.Delay(1000);

            IPEndPoint channel2Dst = new IPEndPoint(IPAddress.Loopback, channel2.RTPPort);

            logger.LogDebug("Attempting to send packet from {LocalEndPoint} to {RemoteEndPoint}.", channel1.RTPLocalEndPoint, channel2Dst);

            var sendResult = channel1.Send(RTPChannelSocketsEnum.RTP, channel2Dst, new byte[] { 0x02 }); // 0x00 & 0x01 are STUN packets.

            logger.LogDebug("Send result {SendResult}.", sendResult);

            // Wait for receive or timeout
            var timeoutTask = Task.Delay(TimeSpan.FromSeconds(TEST_TIMEOUT_SECONDS));
            var completed = await Task.WhenAny(tcs.Task, timeoutTask);

            channel1.Close("normal");
            channel2.Close("normal");

            logger.LogDebug("Test complete.");

            // Assert.
            if (completed == timeoutTask)
            {
                Assert.Fail($"RTP packet not received within {TEST_TIMEOUT_SECONDS} seconds.");
            }

            Assert.True(await tcs.Task);
        }

        /// <summary>
        /// Tests that two RTP channels can communicate when they are instantiated with a
        /// specific IPv6 bind address.
        /// </summary>
        [Fact]
        public async Task RtpChannelWithIPv6BindAddressLoopbackUnitTest()
        {
            logger.LogDebug("--> {MethodName}", System.Reflection.MethodBase.GetCurrentMethod().Name);
            logger.BeginScope(System.Reflection.MethodBase.GetCurrentMethod().Name);

            RTPChannel channel1 = new RTPChannel(false, IPAddress.IPv6Loopback);

            bool testResult = false;
            ManualResetEventSlim testCompleteEvent = new ManualResetEventSlim(false);

            RTPChannel channel2 = new RTPChannel(false, IPAddress.IPv6Loopback);
            channel2.OnRTPDataReceived += (lep, rep, pkt) =>
            {
                logger.LogDebug("RTP data receive packet length {Length}.", pkt.Length);
                testResult = true;
                testCompleteEvent.Set();
            };

            channel1.Start();
            channel2.Start();

            // Give the socket receive tasks time to fire up.
            await Task.Delay(1000);

            IPEndPoint channel2Dst = new IPEndPoint(IPAddress.IPv6Loopback, channel2.RTPPort);

            logger.LogDebug("Attempting to send packet from {LocalEndPoint} to {RemoteEndPoint}.", channel1.RTPLocalEndPoint, channel2Dst);

            var sendResult = channel1.Send(RTPChannelSocketsEnum.RTP, channel2Dst, new byte[] { 0x02 }); // 0x00 & 0x01 are STUN packets.

            logger.LogDebug("Send result {SendResult}.", sendResult);

            testCompleteEvent.Wait(TimeSpan.FromSeconds(TEST_TIMEOUT_SECONDS));

            Assert.True(testResult);

            channel1.Close("normal");
            channel2.Close("normal");

            logger.LogDebug("Test complete.");
        }

        /// <summary>
        /// A channel that sends from several threads while it receives has to deliver every packet once and unchanged. Send starts the
        /// receive loop when it is not running, and the loop used to say so for a moment after every packet. A send in that moment
        /// started a second loop on the same buffer, for good: one packet was written over another before it was copied, so one was
        /// lost and its neighbour arrived twice, with no socket error.
        /// </summary>
        /// <remarks>
        /// The threads here do only what <see cref="RTPChannel.Send(RTPChannelSocketsEnum, IPEndPoint, byte[])"/> does before it sends.
        /// They used to send as fast as they could, and Windows 10 then drops packets on loopback by itself: two plain sockets
        /// without any of this code lost as many, so the test failed there every time.
        /// </remarks>
        [Fact]
        public async Task StartingTheReceiveLoopWhileReceivingLosesNoPacket()
        {
            const int count = 20000, burst = 32, size = 1200;
            var seen = new int[count];
            int received = 0, damaged = 0;

            using Socket receiving = NetServices.CreateBoundUdpSocket(0, IPAddress.Loopback);
            using Socket sending = NetServices.CreateBoundUdpSocket(0, IPAddress.Loopback);
            receiving.ReceiveBufferSize = 1000000;
            var receiver = new UdpReceiver(receiving);
            receiver.OnPacketReceived += (channel, port, from, packet) =>
            {
                int n = packet.Length == size ? BitConverter.ToInt32(packet, 1) : -1;
                if (n < 0 || n >= count || BitConverter.ToInt32(packet, size - 4) != n)
                {
                    Interlocked.Increment(ref damaged);
                    return;
                }
                Interlocked.Increment(ref seen[n]);
                Interlocked.Increment(ref received);
            };
            receiver.BeginReceiveFrom();

            using var stop = new CancellationTokenSource();
            var starting = new Task[3];
            for (int i = 0; i < starting.Length; i++)
            {
                starting[i] = Task.Factory.StartNew(() =>
                {
                    while (!stop.IsCancellationRequested)
                    {
                        if (!receiver.IsRunningReceive && !receiver.IsClosed)
                        {
                            receiver.BeginReceiveFrom();
                        }
                    }
                }, TaskCreationOptions.LongRunning);
            }

            int gaveUp = 0;
            for (int n = 0; n < count && gaveUp < 20; n++)
            {
                var packet = new byte[size];
                packet[0] = 0x80;
                BitConverter.GetBytes(n).CopyTo(packet, 1);
                BitConverter.GetBytes(n).CopyTo(packet, size - 4);
                sending.SendTo(packet, receiving.LocalEndPoint);

                // Never more on the way than the socket's buffer holds, so nothing may be lost there.
                int sent = n + 1;
                if (sent % burst == 0 && !SpinWait.SpinUntil(() => Volatile.Read(ref received) >= sent, 500))
                {
                    gaveUp++;
                    Interlocked.Add(ref received, sent - Volatile.Read(ref received));
                }
            }
            await Task.Delay(200);
            stop.Cancel();
            await Task.WhenAll(starting);
            receiver.Close("normal");

            int lost = 0, twice = 0;
            foreach (int times in seen)
            {
                lost += times == 0 ? 1 : 0;
                twice += times > 1 ? 1 : 0;
            }
            string said = $"{lost} lost, {twice} more than once, {damaged} damaged, gave up waiting {gaveUp} times";
            logger.LogDebug("{Said}", said);
            Assert.True(lost == 0 && twice == 0 && damaged == 0, said);
        }
    }
}
