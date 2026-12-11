using System;
using System.Runtime.CompilerServices;
using TechnitiumLibrary.Net.Dns;

namespace DnsServerCore.ApplicationCommon
{
    /// <summary>
    /// Preserves incoming-request identity across server-created datagram representations.
    /// Associations do not authenticate requests and must be established before app callbacks.
    /// </summary>
    public static class DnsRequestContext
    {
        static readonly ConditionalWeakTable<DnsDatagram, DnsDatagram> _originalRequests = new();

        public static DnsDatagram GetOriginalRequest(DnsDatagram request)
        {
            ArgumentNullException.ThrowIfNull(request);
            return _originalRequests.TryGetValue(request, out DnsDatagram? original) ? original : request;
        }

        public static void Associate(DnsDatagram derivedRequest, DnsDatagram originalRequest)
        {
            ArgumentNullException.ThrowIfNull(derivedRequest);
            ArgumentNullException.ThrowIfNull(originalRequest);
            DnsDatagram original = GetOriginalRequest(originalRequest);
            if (ReferenceEquals(derivedRequest, original))
                throw new ArgumentException("A derived request must differ from its original.", nameof(derivedRequest));

            _originalRequests.Add(derivedRequest, original);
        }
    }
}
