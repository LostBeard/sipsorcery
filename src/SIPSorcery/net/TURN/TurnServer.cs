//-----------------------------------------------------------------------------
// Filename: TurnServer.cs
//
// Description: Implements a TURN Server as defined in RFC 5766.
//
// Provides relay-based NAT traversal for clients that cannot use direct
// peer-to-peer connectivity. Supports both TCP and UDP control channels,
// long-term credentials (RFC 5389 Section 10.2), permissions, and
// channel bindings.
//
// Author(s):
// SIPSorcery Contributors
//
// License:
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//-----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using SIPSorcery.Sys;

namespace SIPSorcery.Net
{
    /// <summary>
    /// Configuration for <see cref="TurnServer"/>.
    /// </summary>
    public class TurnServerConfig
    {
        /// <summary>
        /// The address to listen on for client connections. Default is <see cref="IPAddress.Loopback"/>.
        /// </summary>
        public IPAddress ListenAddress { get; set; } = IPAddress.Loopback;

        /// <summary>
        /// The port to listen on. Default is 3478 (standard STUN/TURN port).
        /// </summary>
        public int Port { get; set; } = 3478;

        /// <summary>
        /// Whether to accept TCP control connections. Default is true.
        /// </summary>
        public bool EnableTcp { get; set; } = true;

        /// <summary>
        /// Whether to accept UDP control datagrams. Default is true.
        /// </summary>
        public bool EnableUdp { get; set; } = true;

        /// <summary>
        /// The address advertised in XOR-RELAYED-ADDRESS responses. Set to a public IP
        /// when the server is behind NAT. Defaults to <see cref="ListenAddress"/>.
        /// </summary>
        public IPAddress RelayAddress { get; set; }

        /// <summary>
        /// Long-term credential username (RFC 5389 Section 10.2).
        /// </summary>
        public string Username { get; set; } = "turn-user";

        /// <summary>
        /// Long-term credential password.
        /// </summary>
        public string Password { get; set; } = "turn-pass";

        /// <summary>
        /// The REALM value for authentication challenges.
        /// </summary>
        public string Realm { get; set; } = "sipsorcery";

        /// <summary>
        /// Default allocation lifetime in seconds. Default is 600 (10 minutes).
        /// </summary>
        public int DefaultLifetimeSeconds { get; set; } = 600;

        /// <summary>
        /// The longest lifetime a client may ask for in a Refresh, in seconds (RFC 8656 Section 7.2: the server caps the
        /// requested LIFETIME). Default 3600, coturn's <c>max-allocate-lifetime</c>. A value below
        /// <see cref="DefaultLifetimeSeconds"/> is treated as <see cref="DefaultLifetimeSeconds"/>.
        /// </summary>
        public int MaxLifetimeSeconds { get; set; } = 3600;

        /// <summary>
        /// Optional: per-request HMAC-SHA1 key resolver for ephemeral / rotating /
        /// REST-API-issued credentials (RFC 8489 Section 9.2, the "TURN REST API"
        /// pattern used by Twilio, Cloudflare, coturn's <c>--use-auth-secret</c>).
        /// <para>
        /// When set, the server looks up the HMAC key for each incoming request's
        /// STUN <c>USERNAME</c> attribute by invoking the delegate with that
        /// username string. Returning <c>null</c> rejects the request with 401
        /// Unauthorized. Returning a 20-byte (or other length) key validates
        /// MESSAGE-INTEGRITY against it; the same key signs the outbound response.
        /// </para>
        /// <para>
        /// When <c>null</c> (default), the server falls back to the classic RFC 5389
        /// long-term-credential path using the static <see cref="Username"/> /
        /// <see cref="Realm"/> / <see cref="Password"/> triple configured above
        /// (existing behavior is unchanged).
        /// </para>
        /// <para>
        /// Typical use: the app backend hands out time-limited credentials of the
        /// form <c>(username=&quot;{expiry}:{userId}&quot;, password=Base64(HMAC-SHA1(secret, username)))</c>.
        /// The TURN server is configured with a resolver that computes the same
        /// HMAC from its shared secret and returns <c>MD5(username:realm:password)</c>
        /// - the long-term-credential key SipSorcery's MESSAGE-INTEGRITY path
        /// requires - or returns <c>null</c> if the expiry has passed.
        /// </para>
        /// </summary>
#nullable enable
        public Func<string, byte[]?>? ResolveHmacKey { get; set; }
#nullable restore

        /// <summary>
        /// Inclusive lower bound for the relay-socket port range. Per-allocation
        /// relay sockets are bound within
        /// [<see cref="RelayPortRangeStart"/>, <see cref="RelayPortRangeEnd"/>]
        /// instead of the OS-assigned ephemeral range. Set both ends to make
        /// relay ports predictable for NAT port-forwarding deployments. When every
        /// port is taken, a new allocation is refused with 508 Insufficient Capacity.
        /// <para>
        /// Default 0 means "no range configured - use OS ephemeral" (existing
        /// behavior; relay socket is bound to <c>IPAddress.Any:0</c>).
        /// </para>
        /// </summary>
        public int RelayPortRangeStart { get; set; } = 0;

        /// <summary>
        /// Inclusive upper bound for the relay-socket port range. See
        /// <see cref="RelayPortRangeStart"/>. Must be >= Start when both are set.
        /// Default 0 means "no range configured".
        /// </summary>
        public int RelayPortRangeEnd { get; set; } = 0;

        /// <summary>
        /// A TCP control connection without an allocation (never made, deleted or expired) is closed when no complete message came
        /// over it for this many seconds. Default 60. Without a limit, clients that vanished without closing kept theirs for hours.
        /// </summary>
        public int TcpIdleTimeoutSeconds { get; set; } = 60;
    }

    /// <summary>
    /// Represents a TURN allocation — the server-side state for a single client's relay session.
    /// </summary>
    public class TurnAllocation : IDisposable
    {
        /// <summary>Unique identifier (typically the client's remote endpoint string).</summary>
        public string Id { get; set; } = string.Empty;

        /// <summary>The UDP socket used to relay data to/from peers.</summary>
        public UdpClient RelaySocket { get; set; }

        /// <summary>The relay endpoint (IP + port) advertised to the client.</summary>
        public IPEndPoint RelayEndPoint { get; set; }

        /// <summary>When this allocation expires (UTC).</summary>
        public DateTime Expiry { get; set; }

        /// <summary>
        /// The USERNAME the allocation was created with. Refresh, CreatePermission and ChannelBind must be authenticated with
        /// the same one (RFC 8656 Section 5: otherwise 441 Wrong Credentials).
        /// </summary>
        public string Username { get; set; }

        /// <summary>
        /// Installed permissions: peer IP address → expiry time.
        /// Per RFC 5766 Section 8, permissions expire after 300 seconds.
        /// </summary>
        public ConcurrentDictionary<string, DateTime> Permissions { get; } = new ConcurrentDictionary<string, DateTime>();

        /// <summary>Channel number → peer endpoint mapping.</summary>
        public ConcurrentDictionary<ushort, IPEndPoint> ChannelBindings { get; } = new ConcurrentDictionary<ushort, IPEndPoint>();

        /// <summary>Peer endpoint string → channel number (reverse lookup).</summary>
        public ConcurrentDictionary<string, ushort> ReverseChannelBindings { get; } = new ConcurrentDictionary<string, ushort>();

        // Internal: TCP stream for sending relay data back to the client (null for UDP clients).
        internal NetworkStream TcpStream { get; set; }

        // Internal: UDP client endpoint for sending relay data back (null for TCP clients).
        internal IPEndPoint UdpClientEndPoint { get; set; }

        // Internal: reference to the server's UDP control socket for sending responses.
        internal UdpClient UdpControlSocket { get; set; }

        // Internal: cancellation for the relay loop.
        internal CancellationTokenSource Cts { get; set; } = new CancellationTokenSource();

        public void Dispose()
        {
            try { Cts.Cancel(); } catch { }
            try { Cts.Dispose(); } catch { }
            try { RelaySocket?.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// A lightweight TURN relay server (RFC 5766) supporting TCP and UDP control channels.
    /// Provides NAT traversal by relaying UDP traffic between clients and peers.
    /// Intended for development, testing, and small-scale/embedded scenarios — not for
    /// production use at scale (use coturn or similar for that).
    /// </summary>
    /// <remarks>
    /// <para><strong>Known limitations (contributions welcome):</strong></para>
    /// <list type="bullet">
    ///   <item>Single static credential (one username/password pair) — no per-user credential
    ///         database or REST API-based ephemeral credentials (RFC 8489 Section 9.2).</item>
    ///   <item>No nonce validation/expiry — nonces are generated but never verified on subsequent
    ///         requests, so replay attacks are possible within the allocation lifetime.</item>
    ///   <item>No rate limiting or per-IP allocation caps — a misbehaving client can exhaust
    ///         server resources.</item>
    ///   <item>No TLS/DTLS for the control channel — credentials are sent in the clear unless the
    ///         transport is already secured.</item>
    ///   <item>UDP-only relay — the relay leg is always UDP; no TCP relay (RFC 6062) or
    ///         TURN-over-TLS (RFC 5766 Section 6).</item>
    ///   <item>No REQUESTED-TRANSPORT validation — the attribute is ignored entirely.</item>
    ///   <item>No EVEN-PORT / RESERVATION-TOKEN support.</item>
    ///   <item>IPv4 only (no IPv6 relay addresses).</item>
    ///   <item>Allocation lifetime is not capped — clients can request arbitrarily long lifetimes.</item>
    ///   <item>No ALTERNATE-SERVER support.</item>
    /// </list>
    /// <para><strong>Security considerations:</strong></para>
    /// <list type="bullet">
    ///   <item>Default credentials (<c>turn-user</c> / <c>turn-pass</c>) — callers MUST configure
    ///         real credentials; defaults are intentionally weak to encourage replacement.</item>
    ///   <item>Default listen address is loopback — safe by default, but if bound to a public
    ///         interface without TLS, credentials travel in cleartext.</item>
    ///   <item>The manual HMAC verification and error-code construction are workarounds for bugs in
    ///         <c>STUNMessage.CheckIntegrity()</c> (#1510) and <c>STUNErrorCodeAttribute</c>
    ///         (#1509); once those are merged, TurnServer should be updated to use the fixed
    ///         library methods.</item>
    ///   <item>No input validation on allocation count or relay port range — in production you
    ///         would want to bound these.</item>
    /// </list>
    /// </remarks>
    /// <example>
    /// <code>
    /// var server = new TurnServer(new TurnServerConfig
    /// {
    ///     ListenAddress = IPAddress.Loopback,
    ///     Port = 3478,
    ///     Username = "user",
    ///     Password = "pass",
    ///     Realm = "example.com"
    /// });
    /// server.Start();
    /// // ... server is running ...
    /// server.Dispose(); // or server.Stop();
    /// </code>
    /// </example>
    public class TurnServer : IDisposable
    {
        private const int PERMISSION_LIFETIME_SECONDS = 300; // RFC 5766 Section 8
        private const int CLEANUP_INTERVAL_SECONDS = 30;

        private static readonly ILogger logger = LogFactory.CreateLogger<TurnServer>();

        private readonly TurnServerConfig _config;
        private readonly byte[] _hmacKey;
        private readonly IPAddress _relayAddress;

        // Live allocations by relay port, so data addressed to one of this server's own relayed addresses
        // (RelayAddress:port) is delivered internally (see TryRelayInternally). Entries are validated on lookup.
        private readonly ConcurrentDictionary<int, TurnAllocation> _allocationsByRelayPort = new ConcurrentDictionary<int, TurnAllocation>();

        // One write lock per TCP control stream: responses and relayed data (now also from other allocations' threads,
        // via internal delivery) are written to the same stream, and interleaved writes would corrupt the framing.
        private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<NetworkStream, SemaphoreSlim> _tcpWriteLocks =
            new System.Runtime.CompilerServices.ConditionalWeakTable<NetworkStream, SemaphoreSlim>();

        private TcpListener _tcpListener;

        // The open TCP control connections, for the idle timeout and for Stop.
        private readonly ConcurrentDictionary<TcpClient, TcpControl> _tcpControls = new ConcurrentDictionary<TcpClient, TcpControl>();
        private sealed class TcpControl
        {
            public DateTime LastMessage = DateTime.UtcNow;
            public volatile TurnAllocation Allocation;
        }
        private UdpClient _udpSocket;
        private Timer _cleanupTimer;
        private volatile bool _running;

        private readonly ConcurrentDictionary<string, TurnAllocation> _allocations =
            new ConcurrentDictionary<string, TurnAllocation>();

        /// <summary>
        /// Gets a read-only view of current allocations.
        /// </summary>
        public IReadOnlyDictionary<string, TurnAllocation> Allocations => _allocations;

        /// <summary>
        /// Creates a new TURN server with the specified configuration.
        /// </summary>
        /// <param name="config">Server configuration.</param>
        public TurnServer(TurnServerConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _relayAddress = config.RelayAddress ?? config.ListenAddress;

            // Long-term credential: HMAC key = MD5(username:realm:password)
#if NET5_0_OR_GREATER
            _hmacKey = MD5.HashData(
                Encoding.UTF8.GetBytes($"{_config.Username}:{_config.Realm}:{_config.Password}"));
#else
            using (var md5 = MD5.Create())
            {
                _hmacKey = md5.ComputeHash(
                    Encoding.UTF8.GetBytes($"{_config.Username}:{_config.Realm}:{_config.Password}"));
            }
#endif
        }

        /// <summary>
        /// Starts listening for client connections and datagrams.
        /// </summary>
        public void Start()
        {
            if (_running)
            {
                return;
            }

            _running = true;

            if (_config.EnableTcp)
            {
                _tcpListener = new TcpListener(_config.ListenAddress, _config.Port);
                _tcpListener.Start();
                _ = AcceptTcpClientsAsync();
                logger.LogDebug("TURN server TCP listener started on {Address}:{Port}.",
                    _config.ListenAddress, _config.Port);
            }

            if (_config.EnableUdp)
            {
                _udpSocket = WithoutConnReset(new UdpClient(new IPEndPoint(_config.ListenAddress, _config.Port)));
                _ = ReceiveUdpAsync();
                logger.LogDebug("TURN server UDP listener started on {Address}:{Port}.",
                    _config.ListenAddress, _config.Port);
            }

            var cleanupInterval = TimeSpan.FromSeconds(Math.Max(1, Math.Min(CLEANUP_INTERVAL_SECONDS, _config.TcpIdleTimeoutSeconds)));
            _cleanupTimer = new Timer(CleanExpiredAllocations, null, cleanupInterval, cleanupInterval);

            logger.LogInformation("TURN server started on {Address}:{Port} (TCP={Tcp}, UDP={Udp}).",
                _config.ListenAddress, _config.Port, _config.EnableTcp, _config.EnableUdp);
        }

        /// <summary>
        /// Stops the server and disposes all allocations.
        /// </summary>
        public void Stop()
        {
            if (!_running)
            {
                return;
            }

            _running = false;

            _cleanupTimer?.Dispose();
            _cleanupTimer = null;

            try { _tcpListener?.Stop(); } catch { }
            try { _udpSocket?.Dispose(); } catch { }
            foreach (var control in _tcpControls.Keys)
            {
                try { control.Dispose(); } catch { }
            }

            foreach (var kvp in _allocations)
            {
                kvp.Value.Dispose();
            }
            _allocations.Clear();

            logger.LogInformation("TURN server stopped.");
        }

        public void Dispose()
        {
            Stop();
        }

        #region TCP handling

        private async Task AcceptTcpClientsAsync()
        {
            var failures = 0;
            try
            {
                while (_running)
                {
                    TcpClient client;
                    try
                    {
                        client = await _tcpListener.AcceptTcpClientAsync().ConfigureAwait(false);
                        failures = 0;
                    }
                    catch (ObjectDisposedException) { break; }
                    catch (SocketException ex) when (_running)
                    {
                        // One client's connection (it gave up before it was accepted), or no more file handles for now: the others go on.
                        if (failures++ == 0) logger.LogWarning("TURN TCP accept failed ({Error}), going on.", ex.SocketErrorCode);
                        if (failures > 1) await Task.Delay(Math.Min(1000, 10 << Math.Min(failures, 7))).ConfigureAwait(false);
                        continue;
                    }
                    catch (SocketException) { break; }

                    logger.LogDebug("TURN TCP client connected from {Remote}.", client.Client.RemoteEndPoint);
                    _ = HandleTcpClientAsync(client);
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "TURN TCP accept loop error. {ErrorMessage}", ex.Message);
            }
        }

        private async Task HandleTcpClientAsync(TcpClient tcpClient)
        {
            var clientId = "unknown";
            TurnAllocation allocation = null;
            var control = new TcpControl();
            _tcpControls[tcpClient] = control;

            try
            {
                var clientEndPoint = tcpClient.Client.RemoteEndPoint as IPEndPoint;
                clientId = clientEndPoint?.ToString() ?? clientId;
                var stream = tcpClient.GetStream();
                while (_running && tcpClient.Connected)
                {
                    // TCP framing: read first 4 bytes to determine STUN message vs ChannelData.
                    var header = new byte[4];
                    if (!await ReadExactAsync(stream, header, 0, 4).ConfigureAwait(false))
                        break;

                    // Expired or removed meanwhile: this client may allocate again.
                    if (allocation != null && !IsLive(allocation)) control.Allocation = allocation = null;

                    if ((header[0] & 0xC0) == 0x40)
                    {
                        // ChannelData: first 2 bytes = channel number, next 2 = data length
                        var channelNumber = (ushort)((header[0] << 8) | header[1]);
                        var dataLength = (ushort)((header[2] << 8) | header[3]);

                        var data = new byte[dataLength];
                        if (dataLength > 0 && !await ReadExactAsync(stream, data, 0, dataLength).ConfigureAwait(false))
                            break;

                        // Pad to 4-byte boundary (consume padding bytes from TCP stream)
                        var padding = (4 - (dataLength % 4)) % 4;
                        if (padding > 0)
                        {
                            var padBuf = new byte[padding];
                            await ReadExactAsync(stream, padBuf, 0, padding).ConfigureAwait(false);
                        }

                        HandleChannelData(allocation, channelNumber, data);
                        control.LastMessage = DateTime.UtcNow;
                    }
                    else
                    {
                        // STUN message: bytes 2-3 = attributes length
                        var msgLength = (ushort)((header[2] << 8) | header[3]);
                        var remaining = 16 + msgLength; // magic cookie(4) + txnId(12) + attributes
                        var fullMsg = new byte[4 + remaining];
                        Buffer.BlockCopy(header, 0, fullMsg, 0, 4);

                        if (remaining > 0 && !await ReadExactAsync(stream, fullMsg, 4, remaining).ConfigureAwait(false))
                            break;

                        var stunMsg = STUNMessage.ParseSTUNMessage(fullMsg, fullMsg.Length);
                        if (stunMsg == null)
                        {
                            logger.LogWarning("Failed to parse STUN message from TCP client {Client}.", clientId);
                            continue;
                        }

                        ProcessMessage(stunMsg, fullMsg, clientId,
                            (responseBytes) => SendTcpResponseAsync(stream, responseBytes),
                            ref allocation,
                            stream, null, null, clientEndPoint);
                        control.Allocation = allocation;
                        control.LastMessage = DateTime.UtcNow;
                    }
                }
            }
            catch (OperationCanceledException) { }
            catch (System.IO.IOException) { }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "TURN TCP client handler error for {Client}. {ErrorMessage}", clientId, ex.Message);
            }
            finally
            {
                if (allocation != null)
                {
                    _allocations.TryRemove(allocation.Id, out _);
                    allocation.Dispose();
                    logger.LogDebug("Cleaned up TCP allocation for {Client}.", clientId);
                }
                _tcpControls.TryRemove(tcpClient, out _);
                tcpClient.Dispose();
            }
        }

        private bool IsLive(TurnAllocation allocation) =>
            _allocations.TryGetValue(allocation.Id, out var current) && ReferenceEquals(current, allocation);

        private static async Task SendTcpResponseAsync(NetworkStream stream, byte[] data)
        {
            var writeLock = _tcpWriteLocks.GetValue(stream, _ => new SemaphoreSlim(1, 1));
            await writeLock.WaitAsync().ConfigureAwait(false);
            try
            {
                await stream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
                await stream.FlushAsync().ConfigureAwait(false);
            }
            finally { writeLock.Release(); }
        }

        private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int offset, int count)
        {
            var totalRead = 0;
            while (totalRead < count)
            {
                var read = await stream.ReadAsync(buffer, offset + totalRead, count - totalRead).ConfigureAwait(false);
                if (read == 0) return false; // Connection closed
                totalRead += read;
            }
            return true;
        }

        #endregion

        #region UDP handling

        private async Task ReceiveUdpAsync()
        {
            try
            {
                while (_running)
                {
                    UdpReceiveResult result;
                    try
                    {
                        result = await _udpSocket.ReceiveAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException) { break; }
                    catch (SocketException ex) when (_running && IsTransientUdpError(ex))
                    {
                        // A client went away: the ICMP "port unreachable" for something we sent it comes back as an error on this
                        // shared socket (Windows). It concerns that one client; the server keeps serving everyone else.
                        logger.LogDebug("TURN UDP receive: transient {Error}, continuing.", ex.SocketErrorCode);
                        continue;
                    }
                    catch (SocketException) { break; }

                    // One bad datagram must never end the loop: that would stop the server for every client.
                    try { HandleUdpDatagram(result.Buffer, result.RemoteEndPoint); }
                    catch (Exception ex) { logger.LogWarning(ex, "TURN: dropped a datagram from {Remote} that failed to process. {ErrorMessage}", result.RemoteEndPoint, ex.Message); }
                }
            }
            catch (ObjectDisposedException) { }
            catch (Exception ex)
            {
                logger.LogError(ex, "TURN UDP receive loop error. {ErrorMessage}", ex.Message);
            }
        }

        private void HandleUdpDatagram(byte[] data, IPEndPoint remoteEndPoint)
        {
            var clientId = remoteEndPoint.ToString();

            if (data.Length >= 4 && (data[0] & 0xC0) == 0x40)
            {
                // ChannelData message
                var channelNumber = (ushort)((data[0] << 8) | data[1]);
                var dataLength = (ushort)((data[2] << 8) | data[3]);

                if (data.Length >= 4 + dataLength)
                {
                    var payload = new byte[dataLength];
                    Buffer.BlockCopy(data, 4, payload, 0, dataLength);

                    // Find the allocation for this client
                    if (_allocations.TryGetValue(clientId, out var allocation))
                    {
                        HandleChannelData(allocation, channelNumber, payload);
                    }
                }
                return;
            }

            var stunMsg = STUNMessage.ParseSTUNMessage(data, data.Length);
            if (stunMsg == null)
            {
                logger.LogWarning("Failed to parse STUN message from UDP client {Client}.", clientId);
                return;
            }

            TurnAllocation udpAllocation = null;
            _allocations.TryGetValue(clientId, out udpAllocation);

            ProcessMessage(stunMsg, data, clientId,
                (responseBytes) => SendUdpResponseAsync(remoteEndPoint, responseBytes),
                ref udpAllocation,
                null, remoteEndPoint, _udpSocket, remoteEndPoint);

            // Update the dictionary if a new allocation was created
            if (udpAllocation != null && !_allocations.ContainsKey(clientId))
            {
                _allocations[clientId] = udpAllocation;
            }
        }

        private async Task SendUdpResponseAsync(IPEndPoint remoteEndPoint, byte[] data)
        {
            try
            {
                await _udpSocket.SendAsync(data, data.Length, remoteEndPoint).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to send UDP response to {Endpoint}. {ErrorMessage}", remoteEndPoint, ex.Message);
            }
        }

        #endregion

        #region Message processing

        private void ProcessMessage(
            STUNMessage msg,
            byte[] rawBytes,
            string clientId,
            Func<byte[], Task> sendResponse,
            ref TurnAllocation allocation,
            NetworkStream tcpStream,
            IPEndPoint udpClientEndPoint,
            UdpClient udpControlSocket,
            IPEndPoint clientEndPoint)
        {
            var msgType = msg.Header.MessageType;
            logger.LogDebug("TURN {Type} from {Client}.", msgType, clientId);

            // Resolve the per-request HMAC key. For classic long-term credentials
            // (default) this returns the precomputed _hmacKey. When a caller has
            // plugged in TurnServerConfig.ResolveHmacKey, the resolver is invoked
            // with the request's USERNAME attribute to support ephemeral /
            // rotating / REST-API-issued credentials. A null result is treated
            // below as "reject with 401 Unauthorized".
            var hmacKey = ResolveHmacKeyForRequest(msg);

            switch (msgType)
            {
                case STUNMessageTypesEnum.BindingRequest:
                    {
                        // Binding requests are unauthenticated per RFC 5389.
                        var response = HandleBindingRequest(msg, clientEndPoint);
                        var bytes = response.ToByteBuffer(null, false);
                        _ = sendResponse(bytes);
                    }
                    break;

                case STUNMessageTypesEnum.Allocate:
                    {
                        var (response, needsAuth) = HandleAllocate(msg, rawBytes, clientId, hmacKey,
                            tcpStream, udpClientEndPoint, udpControlSocket, clientEndPoint,
                            ref allocation);
                        // Sign outbound with the same key we validated inbound against.
                        // When needsAuth is false (initial 401 challenge or 400 error)
                        // we don't include MESSAGE-INTEGRITY in the response.
                        var bytes = needsAuth && hmacKey != null
                            ? response.ToByteBuffer(hmacKey, true)
                            : response.ToByteBuffer(null, false);
                        _ = sendResponse(bytes);
                    }
                    break;

                case STUNMessageTypesEnum.Refresh:
                    {
                        var denied = AuthenticateExisting(msg, rawBytes, clientId, hmacKey, allocation, STUNMessageTypesEnum.RefreshErrorResponse);
                        if (denied != null) { _ = sendResponse(denied.ToByteBuffer(null, false)); break; }
                        var response = HandleRefresh(msg, clientId, ref allocation);
                        var bytes = hmacKey != null
                            ? response.ToByteBuffer(hmacKey, true)
                            : response.ToByteBuffer(null, false);
                        _ = sendResponse(bytes);
                    }
                    break;

                case STUNMessageTypesEnum.CreatePermission:
                    {
                        var denied = AuthenticateExisting(msg, rawBytes, clientId, hmacKey, allocation, STUNMessageTypesEnum.CreatePermissionErrorResponse);
                        if (denied != null) { _ = sendResponse(denied.ToByteBuffer(null, false)); break; }
                        var response = HandleCreatePermission(msg, allocation);
                        var bytes = hmacKey != null
                            ? response.ToByteBuffer(hmacKey, true)
                            : response.ToByteBuffer(null, false);
                        _ = sendResponse(bytes);
                    }
                    break;

                case STUNMessageTypesEnum.ChannelBind:
                    {
                        var denied = AuthenticateExisting(msg, rawBytes, clientId, hmacKey, allocation, STUNMessageTypesEnum.ChannelBindErrorResponse);
                        if (denied != null) { _ = sendResponse(denied.ToByteBuffer(null, false)); break; }
                        var response = HandleChannelBind(msg, allocation);
                        var bytes = hmacKey != null
                            ? response.ToByteBuffer(hmacKey, true)
                            : response.ToByteBuffer(null, false);
                        _ = sendResponse(bytes);
                    }
                    break;

                case STUNMessageTypesEnum.SendIndication:
                    HandleSendIndication(msg, allocation);
                    break; // Indications get no response

                default:
                    logger.LogWarning("Unhandled STUN message type: {Type}.", msgType);
                    break;
            }
        }

        /// <summary>
        /// Resolve the HMAC-SHA1 key used to validate MESSAGE-INTEGRITY on this
        /// request and sign its response. When <see cref="TurnServerConfig.ResolveHmacKey"/>
        /// is null, returns the static long-term-credential key precomputed at
        /// construction. When a resolver is configured, extracts the USERNAME
        /// attribute and passes it to the resolver. Returns null if no USERNAME
        /// is present or the resolver rejects it - callers should treat null as
        /// an unauthenticated state.
        /// </summary>
#nullable enable
        private byte[]? ResolveHmacKeyForRequest(STUNMessage request)
        {
            if (_config.ResolveHmacKey == null) return _hmacKey;

            var usernameAttr = request.Attributes.FirstOrDefault(
                a => a.AttributeType == STUNAttributeTypesEnum.Username);
            if (usernameAttr == null || usernameAttr.Value == null) return null;

            var username = Encoding.UTF8.GetString(usernameAttr.Value);
            return _config.ResolveHmacKey(username);
        }
#nullable restore

        /// <summary>
        /// Create a UDP relay socket honoring <see cref="TurnServerConfig.RelayPortRangeStart"/>
        /// / <see cref="TurnServerConfig.RelayPortRangeEnd"/>. When the range is
        /// unset (both = 0), falls back to port 0 (OS ephemeral assignment) for
        /// legacy behavior. When set, walks the range from a random starting
        /// offset and binds on the first free port; if all are in use, falls
        /// back to OS ephemeral rather than fail the Allocate.
        /// </summary>
        /// <summary>
        /// Errors a UDP receive reports about ONE remote that went away (an ICMP "port unreachable" for something sent to it, which
        /// Windows surfaces on the shared socket as ConnectionReset), as opposed to the socket itself failing.
        /// </summary>
        private static bool IsTransientUdpError(SocketException ex) =>
            ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused or SocketError.HostUnreachable
                or SocketError.NetworkUnreachable or SocketError.MessageSize;

        /// <summary>
        /// Stops Windows from reporting an ICMP "port unreachable" as ConnectionReset on a UDP socket's next receive (SIO_UDP_CONNRESET),
        /// so a client that went away cannot disturb the socket shared with everyone. Harmless elsewhere (Linux does not report them
        /// on unconnected sockets). The receive loops also treat these errors as transient.
        /// </summary>
        private static UdpClient WithoutConnReset(UdpClient udp)
        {
            if (System.Runtime.InteropServices.RuntimeInformation.IsOSPlatform(System.Runtime.InteropServices.OSPlatform.Windows))
            {
                const int SIO_UDP_CONNRESET = -1744830452;
                try { udp.Client.IOControl(SIO_UDP_CONNRESET, new byte[] { 0, 0, 0, 0 }, null); } catch { }
            }
            return udp;
        }

        // A socket for a new allocation, or null when a range is configured and every port in it is taken.
        private UdpClient CreateRelaySocket()
        {
            var start = _config.RelayPortRangeStart;
            var end = _config.RelayPortRangeEnd;

            if (start <= 0 || end <= 0 || end < start)
            {
                // No range configured or invalid range - fall back to OS ephemeral.
                return WithoutConnReset(new UdpClient(new IPEndPoint(IPAddress.Any, 0)));
            }

            var socket = FreeSocketInRange(start, end);
            if (socket == null)
            {
                // Expired allocations keep their ports until the timer's next round: now they are needed.
                CleanExpiredAllocations(null);
                socket = FreeSocketInRange(start, end);
            }
            if (socket == null && DateTime.UtcNow - _rangeFullLogged > TimeSpan.FromMinutes(1))
            {
                _rangeFullLogged = DateTime.UtcNow;
                logger.LogWarning("TURN: all relay ports {Start}-{End} are in use ({Allocations} allocations), new ones are refused with 508.",
                    start, end, _allocations.Count);
            }
            return socket;
        }

        private DateTime _rangeFullLogged = DateTime.MinValue;

        private UdpClient FreeSocketInRange(int start, int end)
        {
            // Walk the range from a random offset so concurrent allocations don't
            // always collide on the low end. Limited to rangeSize attempts total.
            var rangeSize = end - start + 1;
            var startOffset = _rng.Next(rangeSize);
            for (int i = 0; i < rangeSize; i++)
            {
                var port = start + ((startOffset + i) % rangeSize);
                try
                {
                    return WithoutConnReset(new UdpClient(new IPEndPoint(IPAddress.Any, port)));
                }
                catch (SocketException)
                {
                    // Port in use - try the next one.
                }
            }

            return null;
        }

        private readonly Random _rng = new Random();

        // The address the client's message came from: what a binding request asks for, and what lets two clients behind different routers
        // connect without the relay. Until 10.0.25 it was the server's own address.
        private STUNXORAddressAttribute MappedAddress(IPEndPoint client, byte[] transactionId)
        {
            var own = ClientAddress(client, _relayAddress);
            return new STUNXORAddressAttribute(STUNAttributeTypesEnum.XORMappedAddress, own.Port, own.Address, transactionId);
        }

        /// <summary>
        /// The address to tell a client: the one its message came from. A client in the server's own network that uses the server's public
        /// name arrives with a private address, often the router's, which is no use to anybody outside. It shares the server's public
        /// address, and most routers keep the port, so it is told the relay's address (when that is public) with the port that was seen.
        /// </summary>
        public static IPEndPoint ClientAddress(IPEndPoint client, IPAddress relayAddress)
        {
            var address = client.Address.IsIPv4MappedToIPv6 ? client.Address.MapToIPv4() : client.Address;
            var relayIsPublic = relayAddress.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(relayAddress)
                && !relayAddress.Equals(IPAddress.Any) && !IsPrivateIPv4(relayAddress);
            return new IPEndPoint(relayIsPublic && IsPrivateIPv4(address) ? relayAddress : address, client.Port);
        }

        // RFC 1918, and 169.254/16 (link-local).
        private static bool IsPrivateIPv4(IPAddress address)
        {
            if (address.AddressFamily != AddressFamily.InterNetwork) return false;
            var b = address.GetAddressBytes();
            return b[0] == 10 || (b[0] == 172 && (b[1] & 0xF0) == 16) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254);
        }

        private STUNMessage HandleBindingRequest(STUNMessage request, IPEndPoint clientEndPoint)
        {
            var response = new STUNMessage(STUNMessageTypesEnum.BindingSuccessResponse);
            response.Header.TransactionId = request.Header.TransactionId;
            response.Attributes.Add(MappedAddress(clientEndPoint, request.Header.TransactionId));
            return response;
        }

#nullable enable
        /// <summary>
        /// Authenticates a request that acts on an existing allocation (Refresh, CreatePermission, ChannelBind) the way
        /// Allocate is authenticated: MESSAGE-INTEGRITY must be present (else 401 with REALM and NONCE), the USERNAME must
        /// resolve to a key (else 401: unknown, expired, or a resolver such as a tracker gate refusing it now), the integrity
        /// must verify (else 401), and the USERNAME must be the one the allocation was made with (else 441). Returns the
        /// error response to send, or null when the request may proceed. Without this, a client could keep a relay forever
        /// after its credentials expired or its gate closed, by refreshing it.
        /// </summary>
        private STUNMessage? AuthenticateExisting(STUNMessage request, byte[] rawBytes, string clientId, byte[]? hmacKey,
            TurnAllocation? allocation, STUNMessageTypesEnum errorType)
        {
            STUNMessage Error(int code, string reason, bool challenge)
            {
                var err = new STUNMessage(errorType);
                err.Header.TransactionId = request.Header.TransactionId;
                err.Attributes.Add(BuildErrorCodeAttribute(code, reason));
                if (challenge)
                {
                    err.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Realm, Encoding.UTF8.GetBytes(_config.Realm)));
                    err.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Nonce, Encoding.UTF8.GetBytes(GenerateNonce())));
                }
                return err;
            }

            if (!request.Attributes.Any(a => a.AttributeType == STUNAttributeTypesEnum.MessageIntegrity))
                return Error(401, "Unauthorized", true);
            if (hmacKey == null)
            {
                logger.LogWarning("TURN {Type}: no HMAC key resolved for {Client} (unknown, expired or refused username).", request.Header.MessageType, clientId);
                return Error(401, "Unauthorized", true);
            }
            if (!VerifyMessageIntegrity(rawBytes, hmacKey))
            {
                logger.LogWarning("TURN {Type}: integrity check failed from {Client}.", request.Header.MessageType, clientId);
                return Error(401, "Unauthorized", true);
            }
            if (allocation?.Username != null)
            {
                var usernameAttr = request.Attributes.FirstOrDefault(a => a.AttributeType == STUNAttributeTypesEnum.Username);
                var username = usernameAttr?.Value == null ? null : Encoding.UTF8.GetString(usernameAttr.Value);
                if (!string.Equals(username, allocation.Username, StringComparison.Ordinal))
                {
                    logger.LogWarning("TURN {Type}: username differs from the allocation's for {Client}.", request.Header.MessageType, clientId);
                    return Error(441, "Wrong Credentials", false);
                }
            }
            return null;
        }

        private (STUNMessage response, bool needsAuth) HandleAllocate(
            STUNMessage request,
            byte[] rawBytes,
            string clientId,
            byte[]? hmacKey,
            NetworkStream tcpStream,
            IPEndPoint udpClientEndPoint,
            UdpClient udpControlSocket,
            IPEndPoint clientEndPoint,
            ref TurnAllocation allocation)
        {
#nullable restore
            // Check for MESSAGE-INTEGRITY — first request won't have it
            var hasIntegrity = request.Attributes.Any(
                a => a.AttributeType == STUNAttributeTypesEnum.MessageIntegrity);

            if (!hasIntegrity)
            {
                // Send 401 Unauthorized with REALM and NONCE (unsigned)
                var errResponse = new STUNMessage(STUNMessageTypesEnum.AllocateErrorResponse);
                errResponse.Header.TransactionId = request.Header.TransactionId;
                errResponse.Attributes.Add(BuildErrorCodeAttribute(401, "Unauthorized"));
                errResponse.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Realm,
                    Encoding.UTF8.GetBytes(_config.Realm)));
                errResponse.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Nonce,
                    Encoding.UTF8.GetBytes(GenerateNonce())));
                return (errResponse, false);
            }

            // Reject if the resolver returned no key — unknown / expired / unauthorized username.
            // Applies both to the static long-term path (when _hmacKey was somehow null) and to
            // the dynamic ResolveHmacKey path (ephemeral credentials, REST-API auth, etc.).
            if (hmacKey == null)
            {
                logger.LogWarning("TURN Allocate: no HMAC key resolved for {Client} (unknown/expired username).", clientId);
                var errResponse = new STUNMessage(STUNMessageTypesEnum.AllocateErrorResponse);
                errResponse.Header.TransactionId = request.Header.TransactionId;
                errResponse.Attributes.Add(BuildErrorCodeAttribute(401, "Unauthorized"));
                return (errResponse, false);
            }

            // Verify MESSAGE-INTEGRITY manually on the raw bytes.
            // SIPSorcery's CheckIntegrity() requires a valid FINGERPRINT as the last attribute
            // (isFingerprintValid guard), which browsers may not send for TURN messages.
            // See: https://github.com/sipsorcery-org/sipsorcery/pull/1510
            if (!VerifyMessageIntegrity(rawBytes, hmacKey))
            {
                logger.LogWarning("TURN Allocate: integrity check failed from {Client}.", clientId);
                var errResponse = new STUNMessage(STUNMessageTypesEnum.AllocateErrorResponse);
                errResponse.Header.TransactionId = request.Header.TransactionId;
                errResponse.Attributes.Add(BuildErrorCodeAttribute(401, "Unauthorized"));
                return (errResponse, false);
            }

            // Check if there's already an allocation for this client
            if (allocation != null)
            {
                var errResponse = new STUNMessage(STUNMessageTypesEnum.AllocateErrorResponse);
                errResponse.Header.TransactionId = request.Header.TransactionId;
                errResponse.Attributes.Add(BuildErrorCodeAttribute(437, "Allocation Mismatch"));
                return (errResponse, true);
            }

            // Create UDP relay socket. When RelayPortRangeStart/End are set, pick
            // a port from that range instead of the OS ephemeral range - needed
            // for NAT port-forwarding deployments where only a known range is
            // forwarded to the host.
            var relaySocket = CreateRelaySocket();
            if (relaySocket == null)
            {
                // RFC 8656 Section 7.2: no relayed address is available. A port outside the range would look like one and reach nobody.
                var errResponse = new STUNMessage(STUNMessageTypesEnum.AllocateErrorResponse);
                errResponse.Header.TransactionId = request.Header.TransactionId;
                errResponse.Attributes.Add(BuildErrorCodeAttribute(508, "Insufficient Capacity"));
                return (errResponse, true);
            }
            var relayEndpoint = (IPEndPoint)relaySocket.Client.LocalEndPoint;

            allocation = new TurnAllocation
            {
                Id = clientId,
                RelaySocket = relaySocket,
                RelayEndPoint = relayEndpoint,
                Expiry = DateTime.UtcNow.AddSeconds(_config.DefaultLifetimeSeconds),
                Username = request.Attributes.FirstOrDefault(a => a.AttributeType == STUNAttributeTypesEnum.Username)?.Value is { } un
                    ? Encoding.UTF8.GetString(un) : null,
                TcpStream = tcpStream,
                UdpClientEndPoint = udpClientEndPoint,
                UdpControlSocket = udpControlSocket,
            };

            _allocations[clientId] = allocation;
            _allocationsByRelayPort[relayEndpoint.Port] = allocation;

            // Start relaying UDP → client
            _ = RelayUdpToClientAsync(allocation);

            logger.LogInformation("TURN allocation created for {Client}: relay port {Port}.",
                clientId, relayEndpoint.Port);

            // Build success response
            var response = new STUNMessage(STUNMessageTypesEnum.AllocateSuccessResponse);
            response.Header.TransactionId = request.Header.TransactionId;

            // XOR-RELAYED-ADDRESS
            response.Attributes.Add(new STUNXORAddressAttribute(
                STUNAttributeTypesEnum.XORRelayedAddress,
                relayEndpoint.Port,
                _relayAddress,
                request.Header.TransactionId));

            // XOR-MAPPED-ADDRESS
            response.Attributes.Add(MappedAddress(clientEndPoint, request.Header.TransactionId));

            // LIFETIME
            response.Attributes.Add(new STUNAttribute(
                STUNAttributeTypesEnum.Lifetime, (uint)_config.DefaultLifetimeSeconds));

            return (response, true);
        }

        private STUNMessage HandleRefresh(STUNMessage request, string clientId, ref TurnAllocation allocation)
        {
            if (allocation == null)
            {
                var errResponse = new STUNMessage(STUNMessageTypesEnum.RefreshErrorResponse);
                errResponse.Header.TransactionId = request.Header.TransactionId;
                errResponse.Attributes.Add(BuildErrorCodeAttribute(437, "Allocation Mismatch"));
                return errResponse;
            }

            // Extract requested lifetime
            var lifetimeAttr = request.Attributes.FirstOrDefault(
                a => a.AttributeType == STUNAttributeTypesEnum.Lifetime);
            uint lifetime = (uint)_config.DefaultLifetimeSeconds;
            if (lifetimeAttr?.Value != null && lifetimeAttr.Value.Length >= 4)
            {
                lifetime = (uint)((lifetimeAttr.Value[0] << 24) | (lifetimeAttr.Value[1] << 16) |
                                  (lifetimeAttr.Value[2] << 8) | lifetimeAttr.Value[3]);
            }

            if (lifetime != 0)
            {
                // RFC 8656 Section 7.2: the smaller of the requested and the server's maximum, but not below the default.
                var max = (uint)Math.Max(_config.MaxLifetimeSeconds, _config.DefaultLifetimeSeconds);
                lifetime = Math.Max((uint)_config.DefaultLifetimeSeconds, Math.Min(lifetime, max));
            }

            if (lifetime == 0)
            {
                _allocations.TryRemove(allocation.Id, out _);
                allocation.Dispose();
                allocation = null;
                logger.LogInformation("TURN allocation deleted by refresh (lifetime=0) for {Client}.", clientId);
            }
            else
            {
                allocation.Expiry = DateTime.UtcNow.AddSeconds(lifetime);
            }

            var response = new STUNMessage(STUNMessageTypesEnum.RefreshSuccessResponse);
            response.Header.TransactionId = request.Header.TransactionId;
            response.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Lifetime, lifetime));
            return response;
        }

        private STUNMessage HandleCreatePermission(STUNMessage request, TurnAllocation allocation)
        {
            if (allocation == null)
            {
                var errResponse = new STUNMessage(STUNMessageTypesEnum.CreatePermissionErrorResponse);
                errResponse.Header.TransactionId = request.Header.TransactionId;
                errResponse.Attributes.Add(BuildErrorCodeAttribute(437, "Allocation Mismatch"));
                return errResponse;
            }

            foreach (var attr in request.Attributes.Where(
                a => a.AttributeType == STUNAttributeTypesEnum.XORPeerAddress))
            {
                var xorAddr = new STUNXORAddressAttribute(
                    STUNAttributeTypesEnum.XORPeerAddress,
                    attr.Value, request.Header.TransactionId);
                var peerIp = xorAddr.Address.ToString();
                allocation.Permissions[peerIp] = DateTime.UtcNow.AddSeconds(PERMISSION_LIFETIME_SECONDS);
                logger.LogDebug("TURN permission added: {Address} (expires in {Seconds}s).",
                    peerIp, PERMISSION_LIFETIME_SECONDS);
            }

            var response = new STUNMessage(STUNMessageTypesEnum.CreatePermissionSuccessResponse);
            response.Header.TransactionId = request.Header.TransactionId;
            return response;
        }

        private STUNMessage HandleChannelBind(STUNMessage request, TurnAllocation allocation)
        {
            if (allocation == null)
            {
                var errResponse = new STUNMessage(STUNMessageTypesEnum.ChannelBindErrorResponse);
                errResponse.Header.TransactionId = request.Header.TransactionId;
                errResponse.Attributes.Add(BuildErrorCodeAttribute(437, "Allocation Mismatch"));
                return errResponse;
            }

            var channelAttr = request.Attributes.FirstOrDefault(
                a => a.AttributeType == STUNAttributeTypesEnum.ChannelNumber);
            if (channelAttr?.Value == null || channelAttr.Value.Length < 2)
            {
                var errResponse = new STUNMessage(STUNMessageTypesEnum.ChannelBindErrorResponse);
                errResponse.Header.TransactionId = request.Header.TransactionId;
                errResponse.Attributes.Add(BuildErrorCodeAttribute(400, "Bad Request"));
                return errResponse;
            }

            var channelNumber = (ushort)((channelAttr.Value[0] << 8) | channelAttr.Value[1]);

            var peerAttr = request.Attributes.FirstOrDefault(
                a => a.AttributeType == STUNAttributeTypesEnum.XORPeerAddress);
            if (peerAttr?.Value == null)
            {
                var errResponse = new STUNMessage(STUNMessageTypesEnum.ChannelBindErrorResponse);
                errResponse.Header.TransactionId = request.Header.TransactionId;
                errResponse.Attributes.Add(BuildErrorCodeAttribute(400, "Bad Request"));
                return errResponse;
            }

            var peerAddr = new STUNXORAddressAttribute(
                STUNAttributeTypesEnum.XORPeerAddress,
                peerAttr.Value, request.Header.TransactionId);
            var peerEndpoint = new IPEndPoint(peerAddr.Address, peerAddr.Port);

            allocation.ChannelBindings[channelNumber] = peerEndpoint;
            allocation.ReverseChannelBindings[peerEndpoint.ToString()] = channelNumber;
            // RFC 8656 Section 12: binding a channel, and refreshing the binding, also creates or refreshes the permission for the peer. Chrome
            // depends on it: it refreshes the permission itself once, after 240 s, and from then on only the channel. Without this
            // line every relayed connection of a browser went silent after 240 + 300 = 540 s.
            allocation.Permissions[peerAddr.Address.ToString()] = DateTime.UtcNow.AddSeconds(PERMISSION_LIFETIME_SECONDS);

            logger.LogDebug("TURN channel bind: 0x{Channel:X4} -> {Peer}.", channelNumber, peerEndpoint);

            var response = new STUNMessage(STUNMessageTypesEnum.ChannelBindSuccessResponse);
            response.Header.TransactionId = request.Header.TransactionId;
            return response;
        }

        private void HandleSendIndication(STUNMessage msg, TurnAllocation allocation)
        {
            if (allocation == null) return;

            var peerAttr = msg.Attributes.FirstOrDefault(
                a => a.AttributeType == STUNAttributeTypesEnum.XORPeerAddress);
            var dataAttr = msg.Attributes.FirstOrDefault(
                a => a.AttributeType == STUNAttributeTypesEnum.Data);

            if (peerAttr?.Value == null || dataAttr?.Value == null) return;

            var peerAddr = new STUNXORAddressAttribute(
                STUNAttributeTypesEnum.XORPeerAddress,
                peerAttr.Value, msg.Header.TransactionId);
            var peerEndpoint = new IPEndPoint(peerAddr.Address, peerAddr.Port);

            // Check permission before relaying
            if (!HasPermission(allocation, peerEndpoint.Address.ToString()))
            {
                logger.LogDebug("TURN SendIndication dropped: no permission for {Peer}.", peerEndpoint);
                return;
            }

            try
            {
                if (!TryRelayInternally(allocation, peerEndpoint, dataAttr.Value))
                    allocation.RelaySocket.Send(dataAttr.Value, dataAttr.Value.Length, peerEndpoint);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "Failed to relay UDP to {Peer}. {ErrorMessage}", peerEndpoint, ex.Message);
            }
        }

        private void HandleChannelData(TurnAllocation allocation, ushort channelNumber, byte[] data)
        {
            if (allocation == null) return;

            if (allocation.ChannelBindings.TryGetValue(channelNumber, out var peer))
            {
                try
                {
                    if (!TryRelayInternally(allocation, peer, data))
                        allocation.RelaySocket.Send(data, data.Length, peer);
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "Failed to relay channel data to {Peer}. {ErrorMessage}", peer, ex.Message);
                }
            }
        }

        #endregion

        #region Relay (peer → client)

        private async Task RelayUdpToClientAsync(TurnAllocation allocation)
        {
            try
            {
                while (!allocation.Cts.IsCancellationRequested)
                {
                    UdpReceiveResult result;
                    try
                    {
                        result = await allocation.RelaySocket.ReceiveAsync().ConfigureAwait(false);
                    }
                    catch (ObjectDisposedException) { break; }
                    catch (SocketException ex) when (!allocation.Cts.IsCancellationRequested && IsTransientUdpError(ex)) { continue; } // a peer went away
                    catch (SocketException) { break; }

                    await DeliverFromPeerAsync(allocation, result.RemoteEndPoint, result.Buffer).ConfigureAwait(false);
                }
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "UDP relay loop ended for allocation {Id}. {ErrorMessage}",
                    allocation.Id, ex.Message);
            }
        }

        /// <summary>
        /// Delivers a payload that arrived for <paramref name="allocation"/> from <paramref name="from"/> to its client: dropped
        /// without a permission for the sender's IP (RFC 5766 Section 8), as ChannelData when the sender is channel-bound, else
        /// as a Data indication. Used for packets received on the relay socket and for internal delivery between allocations.
        /// </summary>
        private async Task DeliverFromPeerAsync(TurnAllocation allocation, IPEndPoint from, byte[] payload)
        {
            var senderKey = from.ToString();
            if (!HasPermission(allocation, from.Address.ToString()))
            {
                logger.LogDebug("TURN relay dropped packet from {Sender}: no permission.", senderKey);
                return;
            }

            if (allocation.ReverseChannelBindings.TryGetValue(senderKey, out var channelNum))
            {
                await SendToClientAsync(allocation, BuildChannelData(channelNum, payload)).ConfigureAwait(false);
            }
            else
            {
                var indication = new STUNMessage(STUNMessageTypesEnum.DataIndication);
                indication.AddXORPeerAddressAttribute(from.Address, from.Port);
                indication.Attributes.Add(new STUNAttribute(STUNAttributeTypesEnum.Data, payload));
                await SendToClientAsync(allocation, indication.ToByteBuffer(null, false)).ConfigureAwait(false);
            }
        }

        /// <summary>
        /// When <paramref name="destination"/> is one of this server's own relayed addresses (RelayAddress and the relay port of
        /// a live allocation), hands <paramref name="data"/> straight to that allocation as if it had arrived on its relay socket
        /// from the sender's relayed address, and returns true. Sending it would put it on the wire to RelayAddress, which behind
        /// a NAT is the router's public IP: without UDP hairpinning it never comes back, so two clients relayed by the same
        /// server (both behind symmetric NATs, or a relay-only policy) could not reach each other. Found live on the hub by Geordi.
        /// </summary>
        private bool TryRelayInternally(TurnAllocation sender, IPEndPoint destination, byte[] data)
        {
            if (!destination.Address.Equals(_relayAddress)) return false;
            if (!_allocationsByRelayPort.TryGetValue(destination.Port, out var target)) return false;
            if (target.Cts.IsCancellationRequested || !_allocations.TryGetValue(target.Id, out var live) || !ReferenceEquals(live, target))
            {
                // Remove only if it still maps to this stale allocation (net48 has no TryRemove(KeyValuePair)).
                ((ICollection<KeyValuePair<int, TurnAllocation>>)_allocationsByRelayPort).Remove(new KeyValuePair<int, TurnAllocation>(destination.Port, target));
                return false;
            }
            var from = new IPEndPoint(_relayAddress, sender.RelayEndPoint.Port);
            _ = DeliverFromPeerAsync(target, from, data);
            return true;
        }

        private static async Task SendToClientAsync(TurnAllocation allocation, byte[] data)
        {
            try
            {
                if (allocation.TcpStream != null)
                {
                    var writeLock = _tcpWriteLocks.GetValue(allocation.TcpStream, _ => new SemaphoreSlim(1, 1));
                    await writeLock.WaitAsync().ConfigureAwait(false);
                    try { await allocation.TcpStream.WriteAsync(data, 0, data.Length).ConfigureAwait(false); }
                    finally { writeLock.Release(); }
                }
                else if (allocation.UdpControlSocket != null && allocation.UdpClientEndPoint != null)
                {
                    await allocation.UdpControlSocket.SendAsync(
                        data, data.Length, allocation.UdpClientEndPoint).ConfigureAwait(false);
                }
            }
            catch { }
        }

        #endregion

        #region Helpers

        private static bool HasPermission(TurnAllocation allocation, string peerIp)
        {
            if (allocation.Permissions.TryGetValue(peerIp, out var expiry))
            {
                return DateTime.UtcNow < expiry;
            }
            return false;
        }

        /// <summary>
        /// Build an ERROR-CODE attribute manually (RFC 5389 Section 15.6).
        /// Workaround: SIPSorcery's STUNErrorCodeAttribute(int, string) constructor has a bug
        /// where it reads the ErrorCode property (which depends on ErrorClass) before ErrorClass
        /// is assigned, and also doesn't populate the base Value field.
        /// See: https://github.com/sipsorcery-org/sipsorcery/pull/1509
        /// </summary>
        internal static STUNAttribute BuildErrorCodeAttribute(int errorCode, string reasonPhrase)
        {
            var reasonBytes = Encoding.UTF8.GetBytes(reasonPhrase);
            var value = new byte[4 + reasonBytes.Length];
            value[2] = (byte)(errorCode / 100);
            value[3] = (byte)(errorCode % 100);
            Buffer.BlockCopy(reasonBytes, 0, value, 4, reasonBytes.Length);
            return new STUNAttribute(STUNAttributeTypesEnum.ErrorCode, value);
        }

        /// <summary>
        /// Verify MESSAGE-INTEGRITY directly on raw STUN bytes per RFC 5389 Section 15.4.
        /// Workaround: SIPSorcery's CheckIntegrity() requires a valid FINGERPRINT attribute,
        /// which browsers may not send for TURN messages.
        /// See: https://github.com/sipsorcery-org/sipsorcery/pull/1510
        /// </summary>
        internal bool VerifyMessageIntegrity(byte[] rawBytes, byte[] hmacKey)
        {
            if (rawBytes.Length < 24) return false; // minimum: 20-byte header + 4-byte attr header

            // Walk attributes in the raw bytes to find MESSAGE-INTEGRITY (type 0x0008)
            int offset = 20; // skip STUN header
            int totalLength = rawBytes.Length;

            while (offset + 4 <= totalLength)
            {
                ushort attrType = (ushort)((rawBytes[offset] << 8) | rawBytes[offset + 1]);
                ushort attrLength = (ushort)((rawBytes[offset + 2] << 8) | rawBytes[offset + 3]);
                int paddedLength = (attrLength + 3) & ~3;

                if (attrType == 0x0008) // MESSAGE-INTEGRITY
                {
                    if (attrLength != 20) return false; // HMAC-SHA1 is always 20 bytes
                    if (offset + 4 + 20 > totalLength) return false;

                    // Extract the stored HMAC value
                    var storedHmac = new byte[20];
                    Buffer.BlockCopy(rawBytes, offset + 4, storedHmac, 0, 20);

                    // Build the pre-image: raw bytes up to MESSAGE-INTEGRITY
                    var preImage = new byte[offset];
                    Buffer.BlockCopy(rawBytes, 0, preImage, 0, offset);

                    // Patch MessageLength field: must reflect message as if MI were the last attribute
                    ushort adjustedLength = (ushort)(offset - 20 + 24);
                    preImage[2] = (byte)(adjustedLength >> 8);
                    preImage[3] = (byte)(adjustedLength & 0xFF);

                    // Compute HMAC-SHA1
#if NET6_0_OR_GREATER
                    byte[] computed = HMACSHA1.HashData(hmacKey, preImage);
#else
                    byte[] computed;
                    using (var hmac = new HMACSHA1(hmacKey))
                    {
                        computed = hmac.ComputeHash(preImage);
                    }
#endif

                    // Constant-time comparison
#if NETSTANDARD2_1_OR_GREATER || NET5_0_OR_GREATER
                    bool match = CryptographicOperations.FixedTimeEquals(computed, storedHmac);
#else
                    if (computed.Length != storedHmac.Length) return false;
                    int diff = 0;
                    for (int i = 0; i < computed.Length; i++)
                    {
                        diff |= computed[i] ^ storedHmac[i];
                    }
                    bool match = diff == 0;
#endif

                    if (!match)
                    {
                        logger.LogDebug("TURN integrity mismatch.");
                    }

                    return match;
                }

                offset += 4 + paddedLength;
            }

            return false; // No MESSAGE-INTEGRITY attribute found
        }

        private static byte[] BuildChannelData(ushort channelNumber, byte[] data)
        {
            var dataLen = data.Length;
            var padding = (4 - (dataLen % 4)) % 4;
            var buf = new byte[4 + dataLen + padding];
            buf[0] = (byte)(channelNumber >> 8);
            buf[1] = (byte)(channelNumber & 0xFF);
            buf[2] = (byte)(dataLen >> 8);
            buf[3] = (byte)(dataLen & 0xFF);
            Buffer.BlockCopy(data, 0, buf, 4, dataLen);
            return buf;
        }

        private static string GenerateNonce()
        {
            var nonceBytes = new byte[16];
#if NETSTANDARD2_1_OR_GREATER || NET5_0_OR_GREATER
            RandomNumberGenerator.Fill(nonceBytes);
#else
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(nonceBytes);
            }
#endif

#if NET5_0_OR_GREATER
            return Convert.ToHexString(nonceBytes).ToLowerInvariant();
#else
            var sb = new StringBuilder(nonceBytes.Length * 2);
            for (int i = 0; i < nonceBytes.Length; i++)
            {
                sb.Append(nonceBytes[i].ToString("x2"));
            }
            return sb.ToString();
#endif
        }

        private void CleanExpiredAllocations(object state)
        {
            var now = DateTime.UtcNow;
            foreach (var kvp in _allocations)
            {
                var allocation = kvp.Value;

                if (now > allocation.Expiry)
                {
                    if (_allocations.TryRemove(kvp.Key, out var removed))
                    {
                        removed.Dispose();
                        logger.LogInformation("TURN allocation expired and removed: {Id}.", kvp.Key);
                    }
                }
                else
                {
                    // Clean expired permissions
                    foreach (var perm in allocation.Permissions)
                    {
                        if (now > perm.Value)
                        {
                            allocation.Permissions.TryRemove(perm.Key, out _);
                        }
                    }
                }
            }

            foreach (var kvp in _tcpControls)
            {
                var allocation = kvp.Value.Allocation;
                if (allocation != null && IsLive(allocation)) continue;
                if ((now - kvp.Value.LastMessage).TotalSeconds < _config.TcpIdleTimeoutSeconds) continue;
                logger.LogDebug("TURN: closing an idle TCP connection without an allocation.");
                try { kvp.Key.Dispose(); } catch { }
            }
        }

        #endregion
    }
}
