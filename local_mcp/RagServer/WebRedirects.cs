using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace RagServer
{
    /// <summary>
    /// Follows the redirects of a web page, but never from a public address to one inside the own network: a page on the
    /// internet must not make Skippy read the router or a server at home and show it as its own text.
    /// </summary>
    internal sealed class WebRedirects : DelegatingHandler
    {
        private const int MaxRedirects = 10;
        /// <summary>Tests: what an address counts as.</summary>
        internal static Func<Uri, bool> IsInternalForTest;

        public WebRedirects(HttpMessageHandler inner) : base(inner) { }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var resp = await base.SendAsync(request, ct).ConfigureAwait(false);
            for (int i = 0; ; i++)
            {
                int code = (int)resp.StatusCode;
                Uri to = resp.Headers.Location;
                if (to == null || !(code == 301 || code == 302 || code == 303 || code == 307 || code == 308)) return resp;
                Uri from = request.RequestUri;
                if (!to.IsAbsoluteUri) to = new Uri(from, to);
                resp.Dispose();
                if (i >= MaxRedirects) throw new HttpRequestException(RagFiles.Msg("転送が多すぎるため、ページを読み込めません。", "The page redirects too many times."));
                if ((to.Scheme != Uri.UriSchemeHttp && to.Scheme != Uri.UriSchemeHttps) || (from.Scheme == Uri.UriSchemeHttps && to.Scheme == Uri.UriSchemeHttp))
                    throw new HttpRequestException(RagFiles.Msg("安全でないアドレスへ転送されるため、読み込みを中止しました: ", "Stopped: the page redirects to an address that is not safe: ") + to.GetLeftPart(UriPartial.Authority));
                if (!IsInternal(from) && IsInternal(to))
                    throw new HttpRequestException(RagFiles.Msg("公開ページから社内・家庭内ネットワークのアドレスへ転送されるため、読み込みを中止しました: ",
                        "Stopped: a public page redirects to an address inside your own network: ") + to.GetLeftPart(UriPartial.Authority));
                var next = new HttpRequestMessage(HttpMethod.Get, to);
                foreach (var h in request.Headers) if (h.Key != "Host") next.Headers.TryAddWithoutValidation(h.Key, h.Value);
                request = next;
                resp = await base.SendAsync(request, ct).ConfigureAwait(false);
            }
        }

        private static readonly ConcurrentDictionary<string, bool> Known = new ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>True for this PC and private networks, by the name or by the address behind it.</summary>
        internal static bool IsInternal(Uri u) => IsInternalForTest != null ? IsInternalForTest(u) : Known.GetOrAdd(u.DnsSafeHost, Look);

        private static bool Look(string host)
        {
            host = host.TrimEnd('.');
            if (IPAddress.TryParse(host, out var ip)) return IsInternal(ip);
            if (host.IndexOf('.') < 0) return true;
            if (new[] { ".local", ".lan", ".internal", ".intranet", ".corp", ".home", ".home.arpa", ".localhost" }.Any(s => host.EndsWith(s, StringComparison.OrdinalIgnoreCase))) return true;
            try { return Dns.GetHostAddresses(host).Any(IsInternal); }
            catch { return false; }   // no name server (a proxy looks names up itself): the name decides
        }

        internal static bool IsInternal(IPAddress ip)
        {
            if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
            if (IPAddress.IsLoopback(ip) || ip.Equals(IPAddress.Any) || ip.Equals(IPAddress.IPv6Any)) return true;
            byte[] b = ip.GetAddressBytes();
            if (ip.AddressFamily == AddressFamily.InterNetworkV6) return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC;
            return b[0] == 0 || b[0] == 10 || b[0] == 127 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168)
                || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        }
    }
}
