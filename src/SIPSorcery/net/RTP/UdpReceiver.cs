//-----------------------------------------------------------------------------
// Filename: UdpReceiver.cs
//
// Description: A UDP socket manager that encapsulates the common logic for managing UDP sockets.
// Original use case for managing RTP communications..
//
// Author(s):
// Aaron Clauson (aaron@sipsorcery.com)
// 
// History:
// 14 Sep 2025	Aaron Clauson	Refactored from RTPChannel class.
//
// License: 
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//-----------------------------------------------------------------------------

using System;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;
using SIPSorcery.Sys;

namespace SIPSorcery.Net;

public delegate void PacketReceivedDelegate(UdpReceiver receiver, int localPort, IPEndPoint remoteEndPoint, byte[] packet);

/// <summary>
/// A basic UDP socket manager. The RTP channel may need both an RTP and Control socket. This class encapsulates
/// the common logic for UDP socket management.
/// </summary>
/// <remarks>
/// .NET Framework Socket source:
/// https://referencesource.microsoft.com/#system/net/system/net/Sockets/Socket.cs
/// .NET Core Socket source:
/// https://github.com/dotnet/runtime/blob/master/src/libraries/System.Net.Sockets/src/System/Net/Sockets/Socket.cs
/// Mono Socket source:
/// https://github.com/mono/mono/blob/master/mcs/class/System/System.Net.Sockets/Socket.cs
/// </remarks>
public class UdpReceiver
{
    /// <summary>
    /// MTU is 1452 bytes so this should be heaps [AC 03 Nov 2024: turns out it's not when considering UDP fragmentation can
    /// result in a max UDP payload of 65535 - 8 (header) = 65527 bytes].
    /// An issue was reported with a real World WeBRTC implementation producing UDP packet sizes of 2144 byes #1045. Consequently
    /// updated from 2048 to 3000.
    /// </summary>
    protected const int RECEIVE_BUFFER_SIZE = 3000;

    protected static readonly ILogger logger = LogFactory.CreateLogger<UdpReceiver>();

    protected readonly Socket m_socket;
    protected byte[] m_recvBuffer;
    protected bool m_isClosed;
    protected bool m_isRunningReceive;
    private readonly object m_receiveLock = new object();
    private volatile int m_receiveThread;   // the thread that handles a receive inside ReceiveNext, or 0
    private bool m_receiveAgain;             // set by that thread only
    protected IPEndPoint m_localEndPoint;
    protected AddressFamily m_addressFamily;

    public virtual bool IsClosed
    {
        get
        {
            return m_isClosed;
        }
        protected set
        {
            if (m_isClosed == value)
            {
                return;
            }
            m_isClosed = value;
        }
    }

    public virtual bool IsRunningReceive
    {
        get
        {
            return m_isRunningReceive;
        }
        protected set
        {
            if (m_isRunningReceive == value)
            {
                return;
            }
            m_isRunningReceive = value;
        }
    }

    /// <summary>
    /// Fires when a new packet has been received on the UDP socket.
    /// </summary>
    public event PacketReceivedDelegate OnPacketReceived;

    /// <summary>
    /// Fires when there is an error attempting to receive on the UDP socket.
    /// </summary>
    public event Action<string> OnClosed;

    public UdpReceiver(Socket socket, int mtu = RECEIVE_BUFFER_SIZE)
    {
        m_socket = socket;
        m_localEndPoint = m_socket.LocalEndPoint as IPEndPoint;
        m_recvBuffer = new byte[mtu];
        m_addressFamily = m_socket.LocalEndPoint.AddressFamily;
    }

    /// <summary>
    /// Starts the receive. This method returns immediately. An event will be fired in the corresponding "End" event to
    /// return any data received.
    /// </summary>
    public virtual void BeginReceiveFrom()
    {
        // One loop only. There is a single receive buffer: with two receives pending, one packet is written over another before it is
        // copied, so one is lost and the other delivered twice. RTPChannel.Send calls this from any thread when the loop is not
        // running, and the loop used to clear the flag for a moment after every packet.
        lock (m_receiveLock)
        {
            if (m_isRunningReceive || !CanReceive)
            {
                return;
            }
            m_isRunningReceive = true;
        }
        ReceiveNext();
    }

    /// <summary>Whether the socket is in a state to receive on.</summary>
    protected virtual bool CanReceive => !m_isClosed;

    /// <summary>
    /// Starts the next receive of the running loop, or ends the loop when the socket can no longer receive. Only the loop itself and
    /// <see cref="BeginReceiveFrom"/>, which starts it, may call this.
    /// </summary>
    /// <remarks>
    /// A receive that completes at once is handled here, in a loop. The system calls the callback inside BeginReceiveFrom then, and
    /// handling it there put each receive on the stack of the one before: a run of them ended the process with a stack overflow.
    /// </remarks>
    protected virtual void ReceiveNext()
    {
        if (m_receiveThread == Environment.CurrentManagedThreadId)
        {
            // Called by EndReceiveFrom out of the loop below.
            m_receiveAgain = true;
            return;
        }

        do
        {
            m_receiveAgain = false;

            if (!CanReceive)
            {
                m_isRunningReceive = false;
                return;
            }

            IAsyncResult ar = StartReceive();
            if (ar == null || !ar.CompletedSynchronously)
            {
                return;
            }

            m_receiveThread = Environment.CurrentManagedThreadId;
            try
            {
                EndReceiveFrom(ar);
            }
            finally
            {
                m_receiveThread = 0;
            }
        }
        while (m_receiveAgain);
    }

    /// <summary>The callback of a receive. One that completed at once is handled by <see cref="ReceiveNext"/>, which started it.</summary>
    private void OnReceiveCompleted(IAsyncResult ar)
    {
        if (!ar.CompletedSynchronously)
        {
            EndReceiveFrom(ar);
        }
    }

    /// <summary>Starts one receive on the socket. Null, and the loop has ended, if that failed.</summary>
    private IAsyncResult StartReceive()
    {
        try
        {
            EndPoint recvEndPoint = m_addressFamily == AddressFamily.InterNetwork ? new IPEndPoint(IPAddress.Any, 0) : new IPEndPoint(IPAddress.IPv6Any, 0);
            int offset = GetReceiveOffset();
            return m_socket.BeginReceiveFrom(m_recvBuffer, offset, m_recvBuffer.Length - offset, SocketFlags.None, ref recvEndPoint, OnReceiveCompleted, null);
        }
        catch (ObjectDisposedException)
        {
            // Thrown when socket is closed. Can be safely ignored.
            m_isRunningReceive = false;
        }
        catch (SocketException sockExcp)
        {
            // A SocketException here (including ConnectionReset / ICMP port unreachable) typically
            // reflects a transient condition on the remote side — for example the remote RTP socket
            // has not been opened yet, or an endpoint change during hold/transfer left a stale route.
            // The local socket remains usable, so we log and allow the next BeginReceiveFrom attempt
            // rather than closing the socket.
            m_isRunningReceive = false;
            logger.LogWarning("Socket error {SocketErrorCode} in {Receiver}.BeginReceiveFrom. {Message}", sockExcp.SocketErrorCode, GetType().Name, sockExcp.Message);
        }
        catch (Exception excp)
        {
            m_isRunningReceive = false;
            // From https://github.com/dotnet/corefx/blob/e99ec129cfd594d53f4390bf97d1d736cff6f860/src/System.Net.Sockets/src/System/Net/Sockets/Socket.cs#L3262
            // the BeginReceiveFrom will only throw if there is an problem with the arguments or the socket has been disposed of. In that
            // case the socket can be considered to be unusable and there's no point trying another receive.
            logger.LogError(excp, "Exception {Receiver}.BeginReceiveFrom. {ErrorMessage}", GetType().Name, excp.Message);
            Close(excp.Message);
        }
        return null;
    }

    /// <summary>Where in the receive buffer the next receive begins: behind what is kept from the last one.</summary>
    protected virtual int GetReceiveOffset() => 0;

    /// <summary>
    /// Handler for end of the begin receive call.
    /// </summary>
    /// <param name="ar">Contains the results of the receive.</param>
    protected virtual void EndReceiveFrom(IAsyncResult ar)
    {
        try
        {
            EndPoint remoteEP = m_addressFamily == AddressFamily.InterNetwork ? new IPEndPoint(IPAddress.Any, 0) : new IPEndPoint(IPAddress.IPv6Any, 0);
            // When socket is closed the object will be disposed of in the middle of a receive.
            if (!m_isClosed)
            {
                int bytesRead = m_socket.EndReceiveFrom(ar, ref remoteEP);

                if (bytesRead > 0)
                {
                    // During experiments IPPacketInformation wasn't getting set on Linux. Without it the local IP address
                    // cannot be determined when a listener was bound to IPAddress.Any (or IPv6 equivalent). If the caller
                    // is relying on getting the local IP address on Linux then something may fail.
                    //if (packetInfo != null && packetInfo.Address != null)
                    //{
                    //    localEndPoint = new IPEndPoint(packetInfo.Address, localEndPoint.Port);
                    //}

                    byte[] packetBuffer = new byte[bytesRead];
                    // TODO: When .NET Framework support is dropped switch to using a slice instead of a copy.
                    Buffer.BlockCopy(m_recvBuffer, 0, packetBuffer, 0, bytesRead);
                    CallOnPacketReceivedCallback(m_localEndPoint.Port, remoteEP as IPEndPoint, packetBuffer);
                }
            }
            else
            {
                m_socket.EndReceiveFromClosed(ar, ref remoteEP);
            }

            // If there is still data available it should be read now. This is more efficient than calling
            // BeginReceiveFrom which will incur the overhead of creating the callback and then immediately firing it.
            // It also avoids the situation where if the application cannot keep up with the network then BeginReceiveFrom
            // will be called synchronously (if data is available it calls the callback method immediately) which can
            // create a very nasty stack.
            if (!m_isClosed && m_socket.Available > 0)
            {
                while (!m_isClosed && m_socket.Available > 0)
                {
                    remoteEP = m_addressFamily == AddressFamily.InterNetwork ? new IPEndPoint(IPAddress.Any, 0) : new IPEndPoint(IPAddress.IPv6Any, 0);
                    int bytesReadSync = m_socket.ReceiveFrom(m_recvBuffer, 0, m_recvBuffer.Length, SocketFlags.None, ref remoteEP);

                    if (bytesReadSync > 0)
                    {
                        byte[] packetBufferSync = new byte[bytesReadSync];
                        // TODO: When .NET Framework support is dropped switch to using a slice instead of a copy.
                        Buffer.BlockCopy(m_recvBuffer, 0, packetBufferSync, 0, bytesReadSync);
                        CallOnPacketReceivedCallback(m_localEndPoint.Port, remoteEP as IPEndPoint, packetBufferSync);
                    }
                    else
                    {
                        break;
                    }
                }
            }
        }
        catch (SocketException resetSockExcp) when (resetSockExcp.SocketErrorCode == SocketError.ConnectionReset)
        {
            // ConnectionReset is raised when the OS receives an ICMP "port unreachable" message.
            // On a UDP socket this commonly occurs when:
            //  - The remote party has not yet opened its RTP socket (e.g. during call setup),
            //  - The remote endpoint changed (hold, transfer) and the old port is no longer listening,
            //  - The remote process terminated and the OS rejected a subsequent outgoing packet.
            // In all cases the local socket is still perfectly usable — the error relates to a
            // single outbound send, not to the health of the receive path. The receive loop must
            // continue so that packets arriving from the (possibly new) remote endpoint are not lost.
            logger.LogWarning("SocketException UdpReceiver.EndReceiveFrom ({SocketErrorCode}). {ErrorMessage}", resetSockExcp.SocketErrorCode, resetSockExcp.Message);
        }
        catch (SocketException sockExcp)
        {
            // Other socket errors (e.g. buffer overruns, general network failures) are also non-fatal
            // for a UDP receive path. The same transient scenarios described above apply: the RTP
            // connection may start sending before the remote socket starts listening, or an endpoint
            // change during hold/transfer can briefly produce errors from the old or new socket.
            logger.LogWarning("SocketException UdpReceiver.EndReceiveFrom ({SocketErrorCode}). {ErrorMessage}", sockExcp.SocketErrorCode, sockExcp.Message);
        }
        catch (ObjectDisposedException) // Thrown when socket is closed. Can be safely ignored.
        { }
        catch (Exception excp)
        {
            logger.LogError(excp, "Exception UdpReceiver.EndReceiveFrom. {ErrorMessage}", excp.Message);
            Close(excp.Message);
        }
        finally
        {
            // Still running: the flag must not drop between two receives, see BeginReceiveFrom.
            ReceiveNext();
        }
    }

    /// <summary>
    /// Closes the socket and stops any new receives from being initiated.
    /// </summary>
    public virtual void Close(string reason)
    {
        if (!m_isClosed)
        {
            m_isClosed = true;
            m_socket?.Close();

            OnClosed?.Invoke(reason);
        }
    }

    protected virtual void CallOnPacketReceivedCallback(int localPort, IPEndPoint remoteEndPoint, byte[] packet)
    {
        OnPacketReceived?.Invoke(this, localPort, remoteEndPoint, packet);
    }
}
