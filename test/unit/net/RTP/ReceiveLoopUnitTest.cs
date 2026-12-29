//-----------------------------------------------------------------------------
// Filename: ReceiveLoopUnitTest.cs
//
// Description: Receives that complete at once are handled in a loop, not each on
// the stack of the one before, and a TCP connection that the server ended is over.
//
// License:
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//-----------------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Xunit;

namespace SIPSorcery.Net.UnitTests
{
    [Trait("Category", "unit")]
    public class ReceiveLoopUnitTest
    {
        // More would end the test process itself in a version that nests.
        private const int DepthLimit = 200;

        /// <summary>Notes how deep the handling of receives is nested, and closes before that ends the process.</summary>
        private sealed class DepthUdpReceiver : UdpReceiver
        {
            [ThreadStatic] private static int s_depth;
            public int Deepest;
            public int Handled;

            public DepthUdpReceiver(Socket socket) : base(socket) { }

            protected override void EndReceiveFrom(IAsyncResult ar)
            {
                s_depth++;
                Handled++;
                Deepest = Math.Max(Deepest, s_depth);
                if (s_depth > DepthLimit)
                {
                    m_isClosed = true;
                }
                base.EndReceiveFrom(ar);
                s_depth--;
            }
        }

        private sealed class DepthTcpReceiver : RtpIceChannel.IceTcpReceiver
        {
            [ThreadStatic] private static int s_depth;
            public int Deepest;

            public DepthTcpReceiver(Socket socket) : base(socket) { }

            protected override void EndReceiveFrom(IAsyncResult ar)
            {
                s_depth++;
                Deepest = Math.Max(Deepest, s_depth);
                if (s_depth > DepthLimit)
                {
                    m_isClosed = true;
                }
                base.EndReceiveFrom(ar);
                s_depth--;
            }
        }

        [Fact]
        public async Task EmptyPacketsThatWait_AreNotNested()
        {
            using var receiving = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp) { ReceiveBufferSize = 4_000_000 };
            using var sending = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            receiving.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            var to = receiving.LocalEndPoint;

            // They wait in the socket already when the loop starts.
            for (var i = 0; i < 2000; i++)
            {
                sending.SendTo(Array.Empty<byte>(), to);
            }

            var receiver = new DepthUdpReceiver(receiving);
            var got = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            receiver.OnPacketReceived += (r, port, from, packet) => got.TrySetResult(packet);
            receiver.BeginReceiveFrom();

            // The loop goes on behind them.
            byte[] packetSent = { 1, 2, 3 };
            for (var i = 0; i < 50 && !got.Task.IsCompleted; i++)
            {
                sending.SendTo(packetSent, to);
                await Task.WhenAny(got.Task, Task.Delay(100));
            }

            Assert.True(receiver.Handled > 2, $"only {receiver.Handled} receives were handled");
            Assert.True(receiver.Deepest <= 2, $"{receiver.Deepest} receives were nested, of {receiver.Handled}");
            Assert.True(got.Task.IsCompleted, "nothing came after the empty packets");
            Assert.Equal(packetSent, await got.Task);
            receiver.Close(null);
        }

        [Fact]
        public async Task TcpServerEndsTheConnection_TheReceiverCloses()
        {
            var (server, client) = await ConnectAsync();
            var receiver = new DepthTcpReceiver(client);
            var packets = new List<byte[]>();
            var closed = new List<string>();
            var isClosed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            receiver.OnPacketReceived += (r, port, from, packet) => { lock (packets) { packets.Add(packet); } };
            receiver.OnClosed += reason => { lock (closed) { closed.Add(reason); } isClosed.TrySetResult(true); };
            receiver.BeginReceiveFrom();

            // A message just before the end is still delivered.
            var stun = new STUNMessage(STUNMessageTypesEnum.BindingRequest);
            stun.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Username, new byte[] { 1, 2, 3, 4 }));
            var message = stun.ToByteBuffer(null, false);
            server.Send(message);
            server.Shutdown(SocketShutdown.Both);
            server.Close();

            await Task.WhenAny(isClosed.Task, Task.Delay(5000));
            await Task.Delay(200);

            Assert.True(receiver.Deepest <= 2, $"{receiver.Deepest} receives were nested");
            Assert.True(isClosed.Task.IsCompleted, "the end of the connection was not noticed");
            Assert.True(receiver.IsClosed);
            Assert.False(receiver.IsRunningReceive);
            Assert.Single(closed);
            Assert.Equal(message, Assert.Single(packets));
        }

        [Fact]
        public async Task TcpServerResetsTheConnection_TheLoopEnds()
        {
            var (server, client) = await ConnectAsync();
            var receiver = new DepthTcpReceiver(client);
            receiver.BeginReceiveFrom();
            Assert.True(receiver.IsRunningReceive);

            server.LingerState = new LingerOption(true, 0);
            server.Close();

            for (var i = 0; i < 100 && receiver.IsRunningReceive; i++)
            {
                await Task.Delay(50);
            }

            Assert.False(receiver.IsRunningReceive);
            Assert.True(receiver.Deepest <= 2, $"{receiver.Deepest} receives were nested");
            receiver.Close(null);
        }

        private static async Task<(Socket Server, Socket Client)> ConnectAsync()
        {
            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            client.Connect(listener.LocalEndPoint);
            return (await listener.AcceptAsync(), client);
        }
    }
}
