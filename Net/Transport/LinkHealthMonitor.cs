using System;

namespace SailwindCoop.Net
{
    public enum LinkIssueKind : byte
    {
        None = 0,
        HighPing = 1,
        PacketLoss = 2,
        HostSilent = 3,
        UnansweredServerChecks = 4,
    }

    /// <summary>
    /// Tracks sustained connection degradation (high ping, packet loss, or >3s silence) with
    /// hysteresis so brief spikes never flicker the UI. Pure C# so RuntimeSmoke can exercise it.
    /// </summary>
    public sealed class LinkHealthMonitor
    {
        private const float SilenceWarnMs = 3000f;
        private const float SilenceClearMs = 500f;
        private const double LossWindowSec = 4.0;
        private const long LossMinPackets = 8;
        private const double LossWarnPct = 8.0;
        private const double LossSeverePct = 18.0;
        private const long LossSevereMinLost = 3;
        private const double LossClearPct = 3.0;
        private const double PingWarnMs = 280.0;
        private const double PingClearMs = 220.0;
        private const double PingHoldSec = 2.5;
        private const double ToastCooldownSec = 25.0;

        private bool _silentActive;
        private bool _lossActive;
        private double _lastLossPct;
        private int _lossConsecutive;
        private bool _hasBaseline;
        private int _prevPeerSetKey;
        private long _prevSent;
        private long _prevLost;
        private double _windowStartAt;
        private bool _pingActive;
        private double _pingOverSince = -1.0;
        private string _pendingToast;
        private readonly double[] _lastToastAt = { -999.0, -999.0, -999.0, -999.0, -999.0 };
        private bool _usesServerChecks;
        private int _checkedServerProbes;

        public LinkIssueKind Issue { get; private set; }
        public int Metric { get; private set; }

        public void Advance(
            double nowSec,
            bool active,
            double rttMs,
            float silenceMs,
            long packetsSent,
            long packetsLost,
            bool loadingOrTransfer,
            string peerLabel = null,
            int peerSetKey = 0)
            => AdvanceCore(nowSec, active, rttMs, silenceMs, loadingOrTransfer, peerLabel,
                false, default, packetsSent, packetsLost, peerSetKey);

        internal void AdvanceDedicated(double nowSec, bool active, double rttMs, float silenceMs,
            bool loadingOrTransfer, string peerLabel, DedicatedProbeStatus probes)
            => AdvanceCore(nowSec, active, rttMs, silenceMs, loadingOrTransfer, peerLabel,
                true, probes, 0, 0, 0);

        private void AdvanceCore(double nowSec, bool active, double rttMs, float silenceMs,
            bool loadingOrTransfer, string peerLabel, bool usesServerChecks, DedicatedProbeStatus probes,
            long packetsSent, long packetsLost, int peerSetKey)
        {
            LinkIssueKind prevIssue = Issue;
            if (!active || loadingOrTransfer)
            {
                Issue = LinkIssueKind.None;
                Metric = 0;
                ResetDetectors();
                return;
            }

            if (_usesServerChecks != usesServerChecks)
            {
                ResetDetectors();
                _usesServerChecks = usesServerChecks;
            }
            _checkedServerProbes = probes.Checked;

            float safeSilence = float.IsNaN(silenceMs) || float.IsInfinity(silenceMs) || silenceMs < 0f ? 0f : silenceMs;
            if (!_silentActive && safeSilence >= SilenceWarnMs)
                _silentActive = true;
            else if (_silentActive && safeSilence < SilenceClearMs)
                _silentActive = false;

            if (!usesServerChecks) AdvanceClassicLoss(nowSec, packetsSent, packetsLost, peerSetKey);

            double safeRtt = double.IsNaN(rttMs) || double.IsInfinity(rttMs) || rttMs < 0.0 ? 0.0 : rttMs;
            if (!_pingActive)
            {
                if (safeRtt >= PingWarnMs)
                {
                    if (_pingOverSince < 0.0) _pingOverSince = nowSec;
                    else if (nowSec - _pingOverSince >= PingHoldSec) _pingActive = true;
                }
                else
                {
                    _pingOverSince = -1.0;
                }
            }
            else if (safeRtt < PingClearMs)
            {
                _pingActive = false;
                _pingOverSince = -1.0;
            }

            if (_silentActive)
            {
                Issue = LinkIssueKind.HostSilent;
                Metric = Math.Max(3, (int)Math.Floor(safeSilence / 1000f));
            }
            else if (usesServerChecks && probes.Degraded)
            {
                Issue = LinkIssueKind.UnansweredServerChecks;
                Metric = probes.Unanswered;
            }
            else if (!usesServerChecks && _lossActive)
            {
                Issue = LinkIssueKind.PacketLoss;
                Metric = Math.Max(1, (int)Math.Round(_lastLossPct));
            }
            else if (_pingActive)
            {
                Issue = LinkIssueKind.HighPing;
                Metric = (int)Math.Round(safeRtt);
            }
            else
            {
                Issue = LinkIssueKind.None;
                Metric = 0;
            }

            if (Issue != LinkIssueKind.None &&
                Issue != prevIssue &&
                nowSec - _lastToastAt[(int)Issue] >= ToastCooldownSec)
            {
                _lastToastAt[(int)Issue] = nowSec;
                _pendingToast = FormatBadge(peerLabel);
            }
        }

        private void AdvanceClassicLoss(double nowSec, long packetsSent, long packetsLost, int peerSetKey)
        {
            long sent = packetsSent < 0 ? 0 : packetsSent;
            long lost = packetsLost < 0 ? 0 : packetsLost;
            if (!_hasBaseline || peerSetKey != _prevPeerSetKey || sent < _prevSent || lost < _prevLost)
            {
                _prevPeerSetKey = peerSetKey;
                _prevSent = sent;
                _prevLost = lost;
                _windowStartAt = nowSec;
                _lossConsecutive = 0;
                _hasBaseline = true;
            }
            else if (nowSec - _windowStartAt >= LossWindowSec)
            {
                long deltaSent = sent - _prevSent;
                long deltaLost = lost - _prevLost;
                _prevSent = sent;
                _prevLost = lost;
                _windowStartAt = nowSec;

                if (deltaSent >= LossMinPackets)
                {
                    double pct = Math.Min(100.0, (deltaLost * 100.0) / deltaSent);
                    _lastLossPct = pct;
                    if (!_lossActive)
                    {
                        if (pct >= LossSeverePct && deltaLost >= LossSevereMinLost)
                        {
                            _lossActive = true;
                            _lossConsecutive = 0;
                        }
                        else if (pct >= LossWarnPct)
                        {
                            _lossConsecutive++;
                            if (_lossConsecutive >= 2)
                            {
                                _lossActive = true;
                                _lossConsecutive = 0;
                            }
                        }
                        else
                        {
                            _lossConsecutive = 0;
                        }
                    }
                    else if (pct < LossClearPct)
                    {
                        _lossActive = false;
                        _lossConsecutive = 0;
                    }
                }
            }
        }

        public bool TryTakeToast(out string message)
        {
            message = _pendingToast;
            _pendingToast = null;
            return !string.IsNullOrEmpty(message);
        }

        private LinkIssueKind _cachedBadgeIssue = LinkIssueKind.None;
        private int _cachedBadgeMetric = -1;
        private int _cachedBadgeTotal = -1;
        private string _cachedBadgeLabel;
        private string _cachedBadgeText = "";

        public string FormatBadge(string peerLabel = null)
        {
            if (Issue == LinkIssueKind.None) return "";
            string label = string.IsNullOrWhiteSpace(peerLabel) ? "host" : peerLabel.Trim();
            if (Issue == _cachedBadgeIssue && Metric == _cachedBadgeMetric && _checkedServerProbes == _cachedBadgeTotal &&
                string.Equals(label, _cachedBadgeLabel, StringComparison.Ordinal))
                return _cachedBadgeText;

            _cachedBadgeIssue = Issue;
            _cachedBadgeMetric = Metric;
            _cachedBadgeTotal = _checkedServerProbes;
            _cachedBadgeLabel = label;
            switch (Issue)
            {
                case LinkIssueKind.HostSilent:
                    _cachedBadgeText = "No response from " + label + " (" + Metric + "s)";
                    break;
                case LinkIssueKind.PacketLoss:
                    _cachedBadgeText = "Packet loss: " + Metric + "%";
                    break;
                case LinkIssueKind.UnansweredServerChecks:
                    _cachedBadgeText = "Server checks unanswered: " + Metric + "/" + _checkedServerProbes;
                    break;
                case LinkIssueKind.HighPing:
                    _cachedBadgeText = "High ping: " + Metric + " ms";
                    break;
                default:
                    _cachedBadgeText = "";
                    break;
            }
            return _cachedBadgeText;
        }

        public void Reset()
        {
            Issue = LinkIssueKind.None;
            Metric = 0;
            ResetDetectors();
            for (int i = 0; i < _lastToastAt.Length; i++)
                _lastToastAt[i] = -999.0;
        }

        private void ResetDetectors()
        {
            _silentActive = false;
            _lossActive = false;
            _lastLossPct = 0.0;
            _lossConsecutive = 0;
            _hasBaseline = false;
            _prevPeerSetKey = 0;
            _prevSent = 0;
            _prevLost = 0;
            _windowStartAt = 0.0;
            _pingActive = false;
            _pingOverSince = -1.0;
            _pendingToast = null;
            _usesServerChecks = false;
            _checkedServerProbes = 0;
            _cachedBadgeTotal = -1;
            _cachedBadgeIssue = LinkIssueKind.None;
            _cachedBadgeMetric = -1;
            _cachedBadgeLabel = null;
            _cachedBadgeText = "";
        }
    }
}
