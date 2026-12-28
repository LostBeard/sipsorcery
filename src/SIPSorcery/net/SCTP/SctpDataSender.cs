//-----------------------------------------------------------------------------
// Filename: SctpDataSender.cs
//
// Description: This class manages sending data chunks to an association's
// remote peer.
//
// Remarks: Most of the logic for this class is specified in
// https://tools.ietf.org/html/rfc4960#section-6.1.
//
// Author(s):
// Aaron Clauson (aaron@sipsorcery.com)
// 
// History:
// Easter Sunday 2021	Aaron Clauson	Created, Dublin, Ireland.
//
// License: 
// BSD 3-Clause "New" or "Revised" License, see included LICENSE.md file.
//-----------------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Extensions.Logging;

namespace SIPSorcery.Net
{
    public class SctpDataSender
    {
        public const ushort DEFAULT_SCTP_MTU = 1300;

        /// <summary>
        /// The congestion window at the start, in packets. RFC 4960 7.2.1 has 4380 bytes; this is what browsers (dcsctp) and TCP (RFC 6928) use.
        /// </summary>
        public const uint INITIAL_WINDOW_PACKETS = 10;

        /// <summary>
        /// The default for <see cref="_maxBurst"/>. RFC 4960 6.1 D.
        /// </summary>
        public const int MAX_BURST = 4;

        /// <summary>
        /// How many chunks may be sent in answer to one SACK, and in one burst period while none arrives. See <see cref="SctpAssociation.MaxBurst"/>.
        /// </summary>
        internal int _maxBurst = MAX_BURST;

        /// <summary>
        /// Milliseconds to wait between bursts if no SACK chunks are received in the interim.
        /// Eventually if no SACK chunks are received the congestion or receiver windows
        /// will reach zero and enforce a longer period.
        /// </summary>
        public const int BURST_PERIOD_MILLISECONDS = 50;

        /// <summary>
        /// Retransmission timeout until there is a round trip time. This, the minimum and the variance are those of the browsers (dcsctp). With
        /// the 3 seconds of RFC 4960 one packet lost while a connection starts held it up for that long, and two in a row for twice that.
        /// </summary>
        public const int RTO_INITIAL_MILLISECONDS = 500;

        /// <summary>
        /// The minimum value for the Retransmission timeout. Longer than a peer may hold back a SACK, 200 ms.
        /// </summary>
        public const int RTO_MIN_MILLISECONDS = 400;

        /// <summary>
        /// What the retransmission timeout leaves on top of the smoothed round trip time at least. On a steady line the measured variance goes to
        /// zero, and then a SACK that is held back for a moment would look like a loss.
        /// </summary>
        private const double RTO_MIN_VARIANCE_MILLISECONDS = 220;

        /// <summary>
        /// The maximum value for the Retransmission timeout.
        /// </summary>
        public const int RTO_MAX_SECONDS = 60;

        private static ILogger logger = LogFactory.CreateLogger<SctpDataSender>();

        /// <summary>
        /// Callback method that sends data chunks.
        /// </summary>
        internal Action<SctpDataChunk> _sendDataChunk;

        private string _associationID;
        private ushort _defaultMTU;
        private uint _initialTSN;
        private bool _gotFirstSACK;
        private bool _isStarted;
        private volatile bool _isClosed;
        private Thread _sendThread;

        /// <summary>Whether the send thread is alive (tests).</summary>
        internal bool IsRunning => _sendThread?.IsAlive == true;

        /// <summary>User data bytes that the SACK being processed acknowledged for the first time.</summary>
        private uint _newlyAckedBytes;

        /// <summary>Whether data was left waiting for the congestion window when the send thread was last through.</summary>
        private volatile bool _isWindowFull;

        /// <summary>The shortest round trip so far and the last one, in milliseconds.</summary>
        private double _minRoundTripTime = double.MaxValue, _lastRoundTripTime;

        /// <summary>
        /// Whether packets wait on the way: the last round trip took clearly longer than the shortest one. The margin is that of HyStart (RFC 9406),
        /// an eighth, between 4 and 16 ms.
        /// </summary>
        private bool IsQueueing => _lastRoundTripTime > _minRoundTripTime + Math.Min(16, Math.Max(4, _minRoundTripTime / 8));

        /// <summary>The window that losses without a queue lead back to, a tenth less with each. Zero when the last loss was of another kind.</summary>
        private uint _windowBeforeLoss;

        /// <summary>RFC4960 7.2.2, "partial_bytes_acked".</summary>
        private uint _partialBytesAcked;
        private bool _inRetransmitMode;
        private bool _inFastRecoveryMode;
        private uint _fastRecoveryExitPoint;
        private ManualResetEventSlim _senderMre = new ManualResetEventSlim();

        /// <summary>The time. UTC: the local time jumps by an hour twice a year, and the retransmission timer with it. Tests set their own.</summary>
        internal Func<DateTime> _clock = () => DateTime.UtcNow;

        /// <summary>SACKs that have arrived since the send thread last looked.</summary>
        private int _sacksToAnswer;

        /// <summary>
        /// Congestion control window (cwnd, in bytes), which is adjusted by
        /// the sender based on observed network conditions.
        /// </summary>
        internal uint _congestionWindow;

        /// <summary>
        /// The current Advertised Receiver Window Credit for the remote peer.
        /// This value represents the dedicated  buffer space on the remote peer, 
        /// in number of bytes, that will be used for the receive buffer for DATA 
        /// chunks sent to it.
        /// </summary>
        internal uint _receiverWindow;

        /// <summary>The window the remote peer advertised last. What is outstanding has to fit in it.</summary>
        private uint _remoteARwnd;

        /// <summary>
        /// Slow-start threshold (ssthresh, in bytes), which is used by the
        /// sender to distinguish slow-start and congestion avoidance phases.
        /// </summary>
        private uint _slowStartThreshold;

        /// <summary>
        /// The initial Advertised Receiver Window Credit for the remote peer.
        /// This value represents the dedicated  buffer space on the remote peer, 
        /// in number of bytes, that will be used for the receive buffer for DATA 
        /// chunks sent to it.
        /// </summary>
        private uint _initialRemoteARwnd;

        internal int _burstPeriodMilliseconds = BURST_PERIOD_MILLISECONDS;
        /// <summary>
        /// Retransmission timeout. 
        /// See https://datatracker.ietf.org/doc/html/rfc4960#section-6.3.1
        /// </summary>
        internal double _rto = RTO_INITIAL_MILLISECONDS;
        internal int _rtoInitialMilliseconds = RTO_INITIAL_MILLISECONDS;
        internal int _rtoMinimumMilliseconds = RTO_MIN_MILLISECONDS;
        internal int _rtoMaximumMilliseconds = RTO_MAX_SECONDS * 1000;
        private bool _hasRoundTripTime;
        private double _smoothedRoundTripTime; // "SRTT"
        private double _roundTripTimeVariation; // "RTTVAR"
        private DateTime _oldestSentAt; // of the chunks the retransmission timer runs for, when it last looked
        private double _rtoAlpha = 0.125; // Suggested value in rfc4960#section-15
        private double _rtoBeta = 0.25; // Suggested value in rfc4960#section-15

        /// <summary>
        /// A count of the bytes currently in-flight to the remote peer.
        /// </summary>
        internal uint _outstandingBytes => (uint)Math.Max(0, Interlocked.Read(ref _unconfirmedBytes));

        /// <summary>
        /// Running total of the user data in <see cref="_unconfirmedChunks"/>. It is asked for several times for every SACK and every round of the
        /// send thread, and the window of a browser holds 4,000 chunks.
        /// </summary>
        private long _unconfirmedBytes;

        /// <summary>The miss count at which a chunk is due to be sent again (RFC 4960 7.2.4, the third miss indication).</summary>
        private const int RETRANSMIT_MISS_COUNT = 3;

        /// <summary>
        /// The bytes that count against the congestion window: <see cref="_outstandingBytes"/> without the chunks marked for
        /// retransmission. Those are taken as lost, so they are no longer on their way (RFC 4960 6.3.3 and 7.2.4).
        /// </summary>
        private uint GetBytesInFlight()
        {
            long lost = 0;
            foreach (var missing in _missingChunks)
            {
                if (missing.Value >= RETRANSMIT_MISS_COUNT && _unconfirmedChunks.TryGetValue(missing.Key, out var chunk))
                {
                    lost += chunk.UserData.Length;
                }
            }
            return (uint)Math.Max(0, _outstandingBytes - lost);
        }

        /// <summary>
        /// The TSN that the remote peer has acknowledged.
        /// </summary>
        private uint _cumulativeAckTSN;

        /// <summary>The highest TSN sent so far. Written by the send thread, before the chunk goes out.</summary>
        private volatile uint _highestSentTSN;

        /// <summary>
        /// Keeps track of the sequence numbers for each of the streams being
        /// used by the association.
        /// </summary>
        private Dictionary<ushort, ushort> _streamSeqnums = new Dictionary<ushort, ushort>();

        /// <summary>
        /// Queue to hold SCTP frames that are waiting to be sent to the remote peer.
        /// </summary>
        private ConcurrentQueue<SctpDataChunk> _sendQueue = new ConcurrentQueue<SctpDataChunk>();

        /// <summary>
        /// Chunks that have been sent to the remote peer but have yet to be acknowledged.
        /// </summary>
        private ConcurrentDictionary<uint, SctpDataChunk> _unconfirmedChunks = new ConcurrentDictionary<uint, SctpDataChunk>();

        /// <summary>
        /// Chunks that have been flagged by a gap report from the remote peer as missing
        /// and that need to be re-sent.
        /// </summary>
        internal ConcurrentDictionary<uint, int> _missingChunks = new ConcurrentDictionary<uint, int>();

        /// <summary>
        /// The total size (in bytes) of queued user data that will be sent to the peer.
        /// </summary>
        public ulong BufferedAmount => (ulong)Math.Max(0, Interlocked.Read(ref _bufferedBytes));

        /// <summary>
        /// Running total of the user data in <see cref="_sendQueue"/>. <see cref="BufferedAmount"/> used to SUM the queue on every
        /// read (LINQ over every chunk), and it is read on every send by anything applying backpressure: at a few MB buffered that
        /// is thousands of chunks per read (SpawnDev, 2026-12-14).
        /// </summary>
        private long _bufferedBytes;

        /// <summary>
        /// Raised on the send thread after a burst has taken queued chunks off <see cref="_sendQueue"/>, i.e. whenever
        /// <see cref="BufferedAmount"/> has gone down. <see cref="RTCDataChannel.onbufferedamountlow"/> is built on it. Keep handlers
        /// short: they run on the send loop.
        /// </summary>
        internal Action OnBufferedAmountDecreased;

        /// <summary>
        /// The Transaction Sequence Number (TSN) that will be used in the next DATA chunk sent.
        /// </summary>
        public uint TSN { get; internal set; }

        public SctpDataSender(
            string associationID,
            Action<SctpDataChunk> sendDataChunk,
            ushort defaultMTU,
            uint initialTSN,
            uint remoteARwnd)
        {
            _associationID = associationID;
            _sendDataChunk = sendDataChunk;
            _defaultMTU = defaultMTU > 0 ? defaultMTU : DEFAULT_SCTP_MTU;
            _initialTSN = initialTSN;
            TSN = initialTSN;
            _highestSentTSN = unchecked(initialTSN - 1);
            _initialRemoteARwnd = remoteARwnd;
            _receiverWindow = remoteARwnd;
            _remoteARwnd = remoteARwnd;

            _congestionWindow = INITIAL_WINDOW_PACKETS * _defaultMTU;

            // RFC4960 7.2.1 (point 3)
            _slowStartThreshold = _initialRemoteARwnd;
        }

        public void SetReceiverWindow(uint remoteARwnd)
        {
            _initialRemoteARwnd = remoteARwnd;
            _slowStartThreshold = remoteARwnd;
            _remoteARwnd = remoteARwnd;
            _receiverWindow = remoteARwnd;
        }

        /// <summary>
        /// Handler for SACK chunks received from the remote peer.
        /// </summary>
        /// <param name="sack">The SACK chunk from the remote peer.</param>
        public void GotSack(SctpSackChunk sack)
        {
            if (sack != null)
            {
                if (_inRetransmitMode)
                {
                    logger.LogTrace("SCTP sender exiting retransmit mode.");
                    _inRetransmitMode = false;
                }

                uint cumulativeAckBefore = _cumulativeAckTSN;
                bool isFirstSACK = !_gotFirstSACK;
                _newlyAckedBytes = 0;

                unchecked
                {
                    uint maxTSNDistance = SctpDataReceiver.GetDistance(_cumulativeAckTSN, TSN);
                    bool processGapReports = true;
                    uint cumAckTSNBeforeSackProcessing = _cumulativeAckTSN;

                    if (_unconfirmedChunks.TryGetValue(sack.CumulativeTsnAck, out var result))
                    {
                        // Don't include retransmits in round trip calculation
                        if (result.SendCount == 1)
                        {
                            UpdateRoundTripTime(result);
                        }
                    }

                    if (!_gotFirstSACK)
                    {
                        if (sack.CumulativeTsnAck == _initialTSN - 1)
                        {
                            // The association's first chunk is missing, the gap blocks say what has arrived (RFC 4960 3.3.4).
                            _gotFirstSACK = true;
                            _cumulativeAckTSN = sack.CumulativeTsnAck;
                            cumAckTSNBeforeSackProcessing = _cumulativeAckTSN;
                        }
                        else if (SctpDataReceiver.GetDistance(_initialTSN, sack.CumulativeTsnAck) < maxTSNDistance
                            && SctpDataReceiver.IsNewerOrEqual(_initialTSN, sack.CumulativeTsnAck))
                        {
                            logger.LogTrace("SCTP first SACK remote peer TSN ACK {CumulativeTsnAck} next sender TSN {TSN}, arwnd {ARwnd} (gap reports {GapAckBlocksCount}).", sack.CumulativeTsnAck, TSN, sack.ARwnd, sack.GapAckBlocks.Count);
                            _gotFirstSACK = true;
                            _cumulativeAckTSN = _initialTSN;
                            RemoveAckedUnconfirmedChunks(sack.CumulativeTsnAck);
                        }
                        else
                        {
                            processGapReports = false; // nothing to count the blocks from
                        }
                    }
                    else
                    {
                        if (_cumulativeAckTSN != sack.CumulativeTsnAck)
                        {
                            if (SctpDataReceiver.GetDistance(_cumulativeAckTSN, sack.CumulativeTsnAck) > maxTSNDistance)
                            {
                                logger.LogWarning("SCTP SACK TSN from remote peer of {CumulativeTsnAck} was too distant from the expected {CumulativeAckTSN}, ignoring.", sack.CumulativeTsnAck, _cumulativeAckTSN);
                                processGapReports = false;
                            }
                            else if (!SctpDataReceiver.IsNewer(_cumulativeAckTSN, sack.CumulativeTsnAck))
                            {
                                logger.LogWarning("SCTP SACK TSN from remote peer of {CumulativeTsnAck} was behind expected {CumulativeAckTSN}, ignoring.", sack.CumulativeTsnAck, _cumulativeAckTSN);
                                processGapReports = false;
                            }
                            else
                            {
                                logger.LogTrace("SCTP SACK remote peer TSN ACK {CumulativeTsnAck}, next sender TSN {TSN}, arwnd {ARwnd} (gap reports {GapAckBlocksCount}).", sack.CumulativeTsnAck, TSN, sack.ARwnd, sack.GapAckBlocks.Count);
                                RemoveAckedUnconfirmedChunks(sack.CumulativeTsnAck);
                            }
                        }
                        else
                        {
                            logger.LogTrace("SCTP SACK remote peer TSN ACK no change {CumulativeAckTSN}, next sender TSN {TSN}, arwnd {ARwnd} (gap reports {GapAckBlocksCount}).", _cumulativeAckTSN, TSN, sack.ARwnd, sack.GapAckBlocks.Count);
                            RemoveAckedUnconfirmedChunks(sack.CumulativeTsnAck);
                        }
                    }

                    if (sack.DuplicateTSN.Count > 0)
                    {
                        // The remote is reporting that we have sent a duplicate TSN. 
                        // This is probably because a SACK chunk was dropped. 
                        // Ensure that we stop sending the duplicate.
                        foreach (uint duplicateTSN in sack.DuplicateTSN)
                        {
                            RemoveAckedChunk(duplicateTSN);
                        }
                    }


                    // Check gap reports. Only process them if the cumulative ACK TSN was acceptable.
                    if (processGapReports && sack.GapAckBlocks.Count > 0)
                    {
                        bool didIncrementCumAckTSN = SctpDataReceiver.IsNewer(cumAckTSNBeforeSackProcessing, _cumulativeAckTSN);
                        ProcessGapReports(sack.GapAckBlocks, didIncrementCumAckTSN);
                    }

                    // rfc4960 6.2.1 D iv
                    // If the Cumulative TSN Ack matches or exceeds the Fast Recovery exitpoint(Section 7.2.4), Fast Recovery is exited.
                    if (_inFastRecoveryMode && SctpDataReceiver.IsNewerOrEqual(_fastRecoveryExitPoint, _cumulativeAckTSN))
                    {
                        logger.LogTrace("SCTP sender exiting fast recovery at TSN {FastRecoveryExitPoint}", _fastRecoveryExitPoint);
                        _inFastRecoveryMode = false;
                    }
                }

                _remoteARwnd = sack.ARwnd;
                _receiverWindow = CalculateReceiverWindow(sack.ARwnd);
                bool advanced = _gotFirstSACK && (isFirstSACK || _cumulativeAckTSN != cumulativeAckBefore);
                _congestionWindow = CalculateCongestionWindow(_newlyAckedBytes, advanced);

                // SACK's will normally allow more data to be sent.
                Interlocked.Increment(ref _sacksToAnswer);
                _senderMre.Set();
            }
        }

        /// <summary>
        /// Sends a DATA chunk to the remote peer.
        /// </summary>
        /// <param name="streamID">The stream ID to sent the data on.</param>
        /// <param name="ppid">The payload protocol ID for the data.</param>
        /// <param name="data">The byte data to send.</param>
        public void SendData(ushort streamID, uint ppid, byte[] data)
        {
            lock (_sendQueue)
            {
                ushort seqnum = 0;

                if (_streamSeqnums.ContainsKey(streamID))
                {
                    unchecked
                    {
                        _streamSeqnums[streamID] = (ushort)(_streamSeqnums[streamID] + 1);
                        seqnum = _streamSeqnums[streamID];
                    }
                }
                else
                {
                    _streamSeqnums.Add(streamID, 0);
                }

                for (int index = 0; index * _defaultMTU < data.Length; index++)
                {
                    int offset = (index == 0) ? 0 : (index * _defaultMTU);
                    int payloadLength = (offset + _defaultMTU < data.Length) ? _defaultMTU : data.Length - offset;

                    // Future TODO: Replace with slice when System.Memory is introduced as a dependency.
                    byte[] payload = new byte[payloadLength];
                    Buffer.BlockCopy(data, offset, payload, 0, payloadLength);

                    bool isBegining = index == 0;
                    bool isEnd = ((offset + payloadLength) >= data.Length) ? true : false;

                    SctpDataChunk dataChunk = new SctpDataChunk(
                        false,
                        isBegining,
                        isEnd,
                        TSN,
                        streamID,
                        seqnum,
                        ppid,
                        payload);

                    _sendQueue.Enqueue(dataChunk);
                    Interlocked.Add(ref _bufferedBytes, payloadLength);

                    TSN = (TSN == UInt32.MaxValue) ? 0 : TSN + 1;
                }

                _senderMre.Set();
            }
        }

        /// <summary>
        /// Start the sending thread to process the new DATA chunks from the application and
        /// any retransmits or timed out chunks.
        /// </summary>
        public void StartSending()
        {
            if (!_isStarted)
            {
                _isStarted = true;
                _sendThread = new Thread(DoSend);
                _sendThread.IsBackground = true;
                _sendThread.Start();
            }
        }

        /// <summary>
        /// Stops the sending thread.
        /// </summary>
        public void Close()
        {
            _isClosed = true;
            // The thread may be waiting for as long as the retransmission timer, up to a minute.
            _senderMre.Set();
        }

        /// <summary>
        /// Updates the sender state for the gap reports received in a SACH chunk from the
        /// remote peer.
        /// </summary>
        /// <param name="sackGapBlocks">The gap reports from the remote peer.</param>
        /// <param name="didSackIncrementTSN">If true, processing of the SACK incremented the <see cref="_cumulativeAckTSN"/></param>
        private void ProcessGapReports(List<SctpTsnGapBlock> sackGapBlocks, bool didSackIncrementTSN)
        {
            // The blocks come from the peer: apart from each other, and nothing past the last chunk sent. The rest of the SACK is ignored from
            // the first one that breaks that. Offsets are counted in an int, because a ushort never gets past a block that ends at 65535.
            sackGapBlocks.Sort((a, b) => a.Start.CompareTo(b.Start));
            uint sent = SctpDataReceiver.IsNewer(_cumulativeAckTSN, _highestSentTSN) ? unchecked(_highestSentTSN - _cumulativeAckTSN) : 0;
            int validBlocks = 0;
            for (int previousEnd = 0; validBlocks < sackGapBlocks.Count; validBlocks++)
            {
                var block = sackGapBlocks[validBlocks];
                if (block.Start <= previousEnd || block.End < block.Start || block.End > sent)
                {
                    logger.LogWarning("SCTP SACK gap block {Start} to {End} after TSN {CumulativeAckTSN} is not valid, {Sent} chunks were sent, ignoring rest of SACK.", block.Start, block.End, _cumulativeAckTSN, sent);
                    break;
                }
                previousEnd = block.End;
            }

            // https://www.rfc-editor.org/rfc/rfc4960#section-7.2.4
            // For each incoming SACK, miss indications are incremented only for missing TSNs prior to the highest TSN newly acknowledged in the SACK.
            uint highestTsnNewlyAcknowledged = _cumulativeAckTSN;

            unchecked
            {
                // Parse the gap report to identify missing chunks that have now been acknowledged in the gap report
                for (int i = 0; i < validBlocks; i++)
                {
                    for (int offset = sackGapBlocks[i].Start; offset <= sackGapBlocks[i].End; offset++)
                    {
                        uint goodTSN = _cumulativeAckTSN + (uint)offset;

                        if (RemoveAckedChunk(goodTSN))
                        {
                            logger.LogTrace("SCTP acknowledged data chunk receipt in gap report for TSN {goodTSN}", goodTSN);
                            highestTsnNewlyAcknowledged = goodTSN;
                        }
                    }
                }

                uint missingTSN = _cumulativeAckTSN + 1;
                for (int i = 0; i < validBlocks; i++)
                {
                    uint goodTSNStart = _cumulativeAckTSN + sackGapBlocks[i].Start;

                    logger.LogTrace("SCTP SACK gap report start TSN {goodTSNStart} gap report end TSN {gapBlockEnd} first missing TSN {missingTSN}.", goodTSNStart, _cumulativeAckTSN + sackGapBlocks[i].End, missingTSN);

                    for (; missingTSN != goodTSNStart; missingTSN++)
                    {
                        if (!_unconfirmedChunks.TryGetValue(missingTSN, out var chunk))
                        {
                            // What to do? Can't retransmit a chunk that's no longer available. 
                            // Hope it's a transient error from a duplicate or out of order SACK.
                            // TODO: Maybe keep count of how many time this occurs and send an ABORT if it
                            // gets to a certain threshold.
                            logger.LogWarning("SCTP SACK gap report reported missing TSN of {MissingTSN} but no matching unconfirmed chunk available.", missingTSN);
                            continue;
                        }

                        if (!_missingChunks.TryGetValue(missingTSN, out int missCount))
                        {
                            logger.LogTrace("SCTP SACK gap adding retransmit entry for TSN {MissingTSN}.", missingTSN);
                            _missingChunks.TryAdd(missingTSN, 1);
                        }
                        else if (
                            // A chunk that went out again is reported missing until its second copy arrives, one round trip later. That is news
                            // only when something sent AFTER that copy has arrived: RFC4960 7.2.4 (5), a chunk is not fast retransmitted
                            // again for the same loss. Counting every SACK sent it up to once for each three packets of the flight.
                            (chunk.SendCount == 1 || SctpDataReceiver.IsNewer(chunk.ResentAfterTSN, highestTsnNewlyAcknowledged)) && (
                            // If an endpoint is in Fast Recovery and a SACK arrives that advances the Cumulative TSN Ack
                            // Point, the miss indications are incremented for all TSNs reported missing in the SACK.
                            (_inFastRecoveryMode && didSackIncrementTSN) ||
                            //  For each incoming SACK, miss indications are incremented only
                            //  for missing TSNs prior to the highest TSN newly acknowledged in the SACK.
                            SctpDataReceiver.IsNewer(missingTSN, highestTsnNewlyAcknowledged)))
                        {
                            _missingChunks.TryUpdate(missingTSN, missCount + 1, missCount);

                            // rfc 7.2.4: When the third consecutive miss indication is received for a TSN(s), the data sender shall do the following...
                            if (missCount + 1 == RETRANSMIT_MISS_COUNT && !_inFastRecoveryMode) // RFC4960 7.2.4 (2)
                            {
                                _inFastRecoveryMode = true;
                                // Everything sent so far belongs to this loss: the window is cut once for all of it.
                                _fastRecoveryExitPoint = _highestSentTSN;

                                logger.LogTrace("SCTP sender entering fast recovery mode due to missing TSN {MissingTSN}. Fast recovery exit point {FastRecoveryExitPoint}.", missingTSN, _fastRecoveryExitPoint);
                                // RFC4960 7.2.3: half the window. One packet is for the timer, when nothing comes back any more.
                                uint half = Math.Max(_congestionWindow / 2, 4u * _defaultMTU);
                                if (IsQueueing)
                                {
                                    // The line is full.
                                    _windowBeforeLoss = 0;
                                    _slowStartThreshold = half;
                                }
                                else
                                {
                                    // Nothing was waiting on the way, so the line was not full, the packet was damaged (radio). The window comes back
                                    // quickly to a little less than it was. Measured beside a sender that always halves: each gets the same share.
                                    _windowBeforeLoss = Math.Max(_congestionWindow, _windowBeforeLoss) / 10 * 9;
                                    _slowStartThreshold = Math.Max(half, _windowBeforeLoss);
                                }
                                _congestionWindow = half;
                                _partialBytesAcked = 0;
                            }
                        }
                    }

                    missingTSN = _cumulativeAckTSN + sackGapBlocks[i].End + 1;
                }
            }
        }


        /// <summary>
        /// Removes the chunks waiting for a SACK confirmation from the unconfirmed queue.
        /// </summary>
        /// <param name="sackTSN">The acknowledged TSN received from in a SACK from the remote peer.</param>
        private void RemoveAckedUnconfirmedChunks(uint sackTSN)
        {
            logger.LogTrace("SCTP data sender removing unconfirmed chunks cumulative ACK TSN {CumulativeAckTSN}, SACK TSN {SackTSN}.", _cumulativeAckTSN, sackTSN);

            if (_cumulativeAckTSN == sackTSN)
            {
                // This is normal for the first SACK received.
                RemoveAckedChunk(_cumulativeAckTSN);
            }
            else
            {
                unchecked
                {
                    for (uint offset = 0; offset <= SctpDataReceiver.GetDistance(_cumulativeAckTSN, sackTSN); offset++)
                    {
                        RemoveAckedChunk(_cumulativeAckTSN + offset);
                    }
                    _cumulativeAckTSN = sackTSN;
                }
            }
        }

        /// <returns>True if the chunk was waiting for its acknowledgement.</returns>
        private bool RemoveAckedChunk(uint tsn)
        {
            bool isNew = _unconfirmedChunks.TryRemove(tsn, out var chunk);
            if (isNew)
            {
                Interlocked.Add(ref _unconfirmedBytes, -chunk.UserData.Length);
                _newlyAckedBytes += (uint)chunk.UserData.Length;
            }
            _missingChunks.TryRemove(tsn, out _);
            return isNew;
        }

        /// <summary>
        /// Worker thread to process the send and retransmit queues.
        /// </summary>
        private void DoSend(object state)
        {
            logger.LogDebug("SCTP association data send thread started for association {AssociationID}.", _associationID);

            while (!_isClosed)
            {
                // Reset the sender wake event at the START of each iteration. Resetting
                // AFTER the send work introduces a lost-wakeup race with SACK arrival:
                // a SACK that fires _senderMre.Set() between the last chunk sent and
                // the Reset() gets its signal wiped by Reset(), and the thread then
                // blocks in _senderMre.Wait() for the full BURST_PERIOD_MILLISECONDS
                // even though more work is ready to go. On loopback where SACKs
                // round-trip in microseconds this window is hit almost every burst,
                // capping throughput at the RFC4960 §7.2.2 steady-state of roughly
                // MAX_BURST * MTU / BURST_PERIOD (~104 KB/s for MTU=1300, period=50ms).
                // Resetting first preserves any Set() that happens during send work so
                // Wait() returns immediately on the next iteration.
                _senderMre.Reset();

                int wait = SendDue();

                // Close sets the flag before the event, so an event that the Reset above wiped is not missed.
                if (!_isClosed)
                {
                    _senderMre.Wait(wait);
                }
            }

            logger.LogDebug("SCTP association data send thread stopped for association {AssociationID}.", _associationID);
        }

        /// <summary>
        /// One round of the send thread: the retransmission timer, then what may go out now.
        /// </summary>
        /// <returns>The milliseconds after which the next round is due if no SACK and no new data comes first.</returns>
        internal int SendDue()
        {
            int sacks = Interlocked.Exchange(ref _sacksToAnswer, 0);

            DateTime now = _clock();

            CheckRetransmitTimer(now);

            var bytesInFlight = GetBytesInFlight();

            bool dequeued = false;
            int burstSize = (_inRetransmitMode || _inFastRecoveryMode || _congestionWindow < bytesInFlight || _receiverWindow == 0) ? 1 : _maxBurst;
            // One burst for each SACK. SACKs that come close together wake this thread once: with one burst for all of them the rest of
            // the open window waited for the burst period, four packets each 50 ms.
            burstSize *= Math.Max(1, sacks);
            int chunksSent = 0;

            //logger.LogTrace($"SCTP sender burst size {burstSize}, in retransmit mode {_inRetransmitMode}, cwnd {_congestionWindow}, arwnd {_receiverWindow}.");

            // Chunks marked for retransmission, by the timer or by SACK gap reports, take priority. Lowest TSN first: the receiver
            // can deliver nothing past it.
            if (_missingChunks.Count > 0)
            {
                foreach (var missingTSN in _missingChunks.Where(x => x.Value >= RETRANSMIT_MISS_COUNT).Select(x => x.Key)
                    .OrderBy(x => unchecked(x - _cumulativeAckTSN)))
                {
                    if (!_unconfirmedChunks.TryGetValue(missingTSN, out var missingChunk))
                    {
                        // Acknowledged in the meantime.
                        _missingChunks.TryRemove(missingTSN, out _);
                        continue;
                    }

                    // RFC4960 7.2.4 (3): a fast retransmit does not wait for the congestion window, everything else does.
                    if (bytesInFlight + missingChunk.UserData.Length > _congestionWindow && !(_inFastRecoveryMode && chunksSent == 0))
                    {
                        break;
                    }

                    missingChunk.LastSentAt = now;
                    missingChunk.ResentAfterTSN = _highestSentTSN;
                    missingChunk.SendCount += 1;
                    // On its way again, so back to counting misses. Before the send: its SACK may arrive during the call.
                    _missingChunks[missingTSN] = 0;
                    if (!_unconfirmedChunks.ContainsKey(missingTSN))
                    {
                        // Acknowledged between the two lines above: leave no entry behind, it would keep this loop awake.
                        _missingChunks.TryRemove(missingTSN, out _);
                        continue;
                    }
                    bytesInFlight += (uint)missingChunk.UserData.Length;

                    logger.LogTrace("SCTP retransmitting data chunk for TSN {TSN}, data length {DataLength}, flags {ChunkFlags:X2}, send count {SendCount}.", missingChunk.TSN, missingChunk.UserData.Length, missingChunk.ChunkFlags, missingChunk.SendCount);

                    _sendDataChunk(missingChunk);
                    chunksSent++;

                    if (chunksSent >= burstSize)
                    {
                        break;
                    }
                }
            }

            // rfc4960 6.1: At any given time, the sender MUST NOT transmit new data to a given transport address
            // if it has cwnd or more bytes of data outstanding to that transport address.

            // Send any new data chunks that have not yet been sent.
            if (chunksSent < burstSize && _sendQueue.Count > 0 && _congestionWindow > bytesInFlight)
            {
                uint outstanding = _outstandingBytes;
                while (chunksSent < burstSize && _sendQueue.TryPeek(out var dataChunk))
                {
                    // RFC4960 6.1 A and B: what is outstanding fits in the peer's window, except for one chunk that asks whether it has
                    // opened again, and new data goes out only while less than the congestion window is under way.
                    if ((outstanding > 0 && outstanding + dataChunk.UserData.Length > _remoteARwnd) || bytesInFlight >= _congestionWindow)
                    {
                        break;
                    }
                    _sendQueue.TryDequeue(out _); // this thread is the only one that takes chunks
                    outstanding += (uint)dataChunk.UserData.Length;
                    bytesInFlight += (uint)dataChunk.UserData.Length;
                    Interlocked.Add(ref _bufferedBytes, -(dataChunk.UserData?.Length ?? 0));
                    dequeued = true;
                    dataChunk.LastSentAt = _clock();
                    dataChunk.SendCount = 1;

                    logger.LogTrace("SCTP sending data chunk for TSN {TSN}, data length {UserDataLength}, flags {ChunkFlags:X2}, send count {SendCount}.", dataChunk.TSN, dataChunk.UserData.Length, dataChunk.ChunkFlags, dataChunk.SendCount);

                    // The count first: the SACK may take the chunk off again before the next line.
                    Interlocked.Add(ref _unconfirmedBytes, dataChunk.UserData.Length);
                    _unconfirmedChunks.TryAdd(dataChunk.TSN, dataChunk);
                    _highestSentTSN = dataChunk.TSN;
                    _sendDataChunk(dataChunk);
                    chunksSent++;
                }
            }

            if (dequeued)
            {
                dequeued = false;
                try { OnBufferedAmountDecreased?.Invoke(); }
                catch (Exception ex) { logger.LogWarning(ex, "SCTP buffered amount handler threw."); }
            }

            _isWindowFull = _sendQueue.Count > 0 && bytesInFlight + _defaultMTU > _congestionWindow;

            return GetSendWaitMilliseconds();
        }

        /// <summary>
        /// The retransmission timer (T3-rtx, RFC 4960 6.3.3). When it expires the timer backs off ONCE and everything outstanding is
        /// marked to be sent again as the congestion window allows. Each lost chunk used to have a timer of its own, and the back off
        /// was guarded by <see cref="_inRetransmitMode"/>, which every SACK clears: a flight of four lost chunks went out again after
        /// about 1, 2, 4 and 8 seconds, with no new data in between.
        /// </summary>
        private void CheckRetransmitTimer(DateTime now)
        {
            double timeout = _hasRoundTripTime ? _rto : _rtoInitialMilliseconds;

            // Nothing is older than the oldest chunk of the last look, so most of the time there is no need for another one.
            if (now.Subtract(_oldestSentAt).TotalMilliseconds <= timeout)
            {
                return;
            }

            DateTime oldest = now;
            foreach (var unconfirmed in _unconfirmedChunks)
            {
                // Chunks already marked are waiting for the congestion window, not for the timer. When they go out they are new again.
                if (unconfirmed.Value.LastSentAt < oldest && !(_missingChunks.TryGetValue(unconfirmed.Key, out int misses) && misses >= RETRANSMIT_MISS_COUNT))
                {
                    oldest = unconfirmed.Value.LastSentAt;
                }
            }
            _oldestSentAt = oldest;

            if (now.Subtract(oldest).TotalMilliseconds <= timeout)
            {
                return;
            }

            logger.LogTrace("SCTP retransmission timer expired after {Timeout}ms, {Count} chunks outstanding.", timeout, _unconfirmedChunks.Count);

            _inRetransmitMode = true;
            _inFastRecoveryMode = false;

            // When the T3-rtx timer expires on an address, SCTP should perform slow start.
            // RFC4960 7.2.3
            _slowStartThreshold = (uint)Math.Max(_congestionWindow / 2, 4 * _defaultMTU);
            _congestionWindow = _defaultMTU;
            _windowBeforeLoss = 0;
            _partialBytesAcked = 0;

            // For the destination address for which the timer expires, set RTO <- RTO * 2("back off the timer")
            // RFC4960 6.3.3 E2
            if (_hasRoundTripTime)
            {
                _rto = Math.Min(_rtoMaximumMilliseconds, _rto * 2);
            }

            // RFC4960 6.3.3 E3
            foreach (var tsn in _unconfirmedChunks.Keys)
            {
                _missingChunks[tsn] = RETRANSMIT_MISS_COUNT;
            }
        }

        /// <summary>
        /// Determines how many milliseconds the send thread should wait before the next send attempt.
        /// </summary>
        private int GetSendWaitMilliseconds()
        {
            if (_sendQueue.Count > 0 || _missingChunks.Count > 0)
            {
                if (_receiverWindow > 0 && _congestionWindow > GetBytesInFlight())
                {
                    return _burstPeriodMilliseconds;
                }
                else
                {
                    return _rtoMinimumMilliseconds;
                }
            }
            else if (!_unconfirmedChunks.IsEmpty)
            {
                return (int)(_hasRoundTripTime ? _rto : _rtoInitialMilliseconds);
            }
            else
            {
                return _rtoInitialMilliseconds;
            }
        }


        /// <summary>
        /// Updates the round trip time. 
        /// See https://datatracker.ietf.org/doc/html/rfc4960#section-6.3.1
        /// </summary>
        /// <param name="acknowledgedChunk">The last sent and acknowledged chunk used to calculate the round trip time</param>
        private void UpdateRoundTripTime(SctpDataChunk acknowledgedChunk)
        {
            // rfc 4960 6.3.1 C5: RTT measurements MUST NOT be made using packets that were retransmitted
            if (acknowledgedChunk.SendCount > 1)
            {
                return;
            }

            var rttMilliseconds = (_clock() - acknowledgedChunk.LastSentAt).TotalMilliseconds;
            _lastRoundTripTime = rttMilliseconds;
            _minRoundTripTime = Math.Min(_minRoundTripTime, rttMilliseconds);

            if (!_hasRoundTripTime)
            {
                // rfc 4960 6.3.1 C2
                _smoothedRoundTripTime = rttMilliseconds;
                _roundTripTimeVariation = rttMilliseconds / 2;
                _rto = _smoothedRoundTripTime + Math.Max(4 * _roundTripTimeVariation, RTO_MIN_VARIANCE_MILLISECONDS);
                _hasRoundTripTime = true;
            }
            else
            {
                // rfc 4960 6.3.1 C3
                _roundTripTimeVariation = (1 - _rtoBeta) * _roundTripTimeVariation + _rtoBeta * Math.Abs(_smoothedRoundTripTime - rttMilliseconds);
                _smoothedRoundTripTime = (1 - _rtoAlpha) * _smoothedRoundTripTime + _rtoAlpha * rttMilliseconds;
                _rto = _smoothedRoundTripTime + Math.Max(4 * _roundTripTimeVariation, RTO_MIN_VARIANCE_MILLISECONDS);
            }

            // rfc 4960 6.3.1 C6-7
            _rto = Math.Min(Math.Max(_rto, _rtoMinimumMilliseconds), _rtoMaximumMilliseconds);
        }

        /// <summary>
        /// Calculates the receiver window based on the value supplied from a SACK chunk.
        /// Note the receive window in the SACK chunk does not take account for in flight
        /// DATA chunks hence the need for this calculation.
        /// </summary>
        /// <param name="advertisedReceiveWindow">The last receive window value supplied by the remote peer 
        /// either in the INIT handshake or in a SACK chunk.</param>
        /// <remarks>
        /// See https://tools.ietf.org/html/rfc4960#section-6.2.1.
        /// </remarks>
        /// <returns>The new value to use for the receiver window.</returns>
        private uint CalculateReceiverWindow(uint advertisedReceiveWindow)
        {
            return (advertisedReceiveWindow > _outstandingBytes) ? advertisedReceiveWindow - _outstandingBytes : 0;
        }

        /// <summary>
        /// Calculates an updated value for the congestion window, once for each SACK.
        /// </summary>
        /// <param name="newlyAcked">The user data bytes the SACK acknowledged for the first time.</param>
        /// <param name="advanced">Whether the SACK moved the cumulative TSN ack point.</param>
        /// <returns>A congestion window value.</returns>
        private uint CalculateCongestionWindow(uint newlyAcked, bool advanced)
        {
            // RFC4960 7.2.1 and 7.2.4: no growth until the loss is repaired.
            if (_inFastRecoveryMode || !advanced)
            {
                return _congestionWindow;
            }

            // Only a window that is in full use grows. As the send thread found it: during a group of SACKs that come together there is
            // always room, because it has not sent anything in answer yet.
            bool isFull = _isWindowFull;

            if (_congestionWindow <= _slowStartThreshold)
            {
                // Slow start, RFC4960 7.2.1: by what was acknowledged, one MTU at most, so it doubles in a round trip.
                return isFull ? _congestionWindow + Math.Min(newlyAcked, _defaultMTU) : _congestionWindow;
            }

            // Congestion avoidance, RFC4960 7.2.2: one MTU for each window acknowledged, so one in a round trip.
            _partialBytesAcked += newlyAcked;
            if (_partialBytesAcked < _congestionWindow)
            {
                return _congestionWindow;
            }
            _partialBytesAcked = isFull ? _partialBytesAcked - _congestionWindow : 0;
            return isFull ? _congestionWindow + _defaultMTU : _congestionWindow;
        }
    }
}
