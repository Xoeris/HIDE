using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Tasks;

namespace HIDE.Services.ResourcesExplorer
{
    public class DomainCheckResult
    {
        public string Domain { get; set; } = "";
        public string Status { get; set; } = "pending"; // success / fail
        public string ServerIp { get; set; } = "-";
        public string NetError { get; set; } = "-";
        public string Protocol { get; set; } = "-";
        public long RequestTimeMs { get; set; }
        public long ConnectTimeMs { get; set; }
        // Expanded details
        public long DnsResolveTimeMs { get; set; }
        public long TlsHandshakeTimeMs { get; set; }
        public int HttpStatusCode { get; set; }
        public string CertIssuer { get; set; } = "-";
        public string CertSubject { get; set; } = "-";
        public string CertValidFrom { get; set; } = "-";
        public string CertValidTo { get; set; } = "-";
        public long SentBytes { get; set; }
        public long ReceivedBytes { get; set; }
        public string DnsResolvedIp { get; set; } = "-";
        public bool Expanded { get; set; }
    }

    public static class NetworkDiagnosticsService
    {
        public static readonly List<string> HIDEDomains = new()
        {
            "coresg-normal.trae.ai",
            "api.hide.dev",
            "models.hide.dev",
            "update.hide.dev",
            "telemetry.hide.dev",
        };

        private static readonly HttpClient _http = new(new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (msg, cert, chain, errs) => true // we still capture cert info separately
        }) { Timeout = TimeSpan.FromSeconds(8) };

        public static async Task<List<DomainCheckResult>> DiagnoseAllAsync()
        {
            var results = new List<DomainCheckResult>();
            foreach (var domain in HIDEDomains)
            {
                var r = await DiagnoseOneAsync(domain);
                results.Add(r);
            }
            return results;
        }

        public static async Task<DomainCheckResult> DiagnoseOneAsync(string domain)
        {
            var res = new DomainCheckResult { Domain = domain };
            var swTotal = Stopwatch.StartNew();
            string host = domain.Contains(":") ? domain.Split(':')[0] : domain;
            int port = 443;
            if (domain.Contains(":") && int.TryParse(domain.Split(':')[1], out var p)) port = p;
            // DNS
            var swDns = Stopwatch.StartNew();
            try
            {
                var addrs = await Dns.GetHostAddressesAsync(host);
                swDns.Stop();
                res.DnsResolveTimeMs = swDns.ElapsedMilliseconds;
                if (addrs.Length > 0) { res.ServerIp = $"{addrs[0]}:{port}"; res.DnsResolvedIp = addrs[0].ToString(); }
                else { res.ServerIp = "-"; }
            }
            catch (Exception ex)
            {
                swDns.Stop();
                res.DnsResolveTimeMs = swDns.ElapsedMilliseconds;
                res.Status = "fail";
                res.NetError = ex.Message;
                return res;
            }
            // TCP connect
            var swConn = Stopwatch.StartNew();
            try
            {
                using var tcp = new TcpClient();
                var connTask = tcp.ConnectAsync(host, port);
                var completed = await Task.WhenAny(connTask, Task.Delay(5000));
                if (completed != connTask) throw new TimeoutException("Connect timeout");
                await connTask;
                swConn.Stop();
                res.ConnectTimeMs = swConn.ElapsedMilliseconds;
            }
            catch (Exception ex)
            {
                swConn.Stop();
                res.ConnectTimeMs = swConn.ElapsedMilliseconds;
                res.Status = "fail";
                res.NetError = ex.Message;
                return res;
            }
            // TLS + HTTP
            var swTls = Stopwatch.StartNew();
            try
            {
                string url = $"https://{host}/";
                var swReq = Stopwatch.StartNew();
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                var resp = await _http.SendAsync(req);
                swReq.Stop();
                res.RequestTimeMs = swReq.ElapsedMilliseconds;
                res.HttpStatusCode = (int)resp.StatusCode;
                res.Protocol = resp.Version.ToString();
                // Try get cert info via Tcp+SslStream? Simplified: use X509 from resp? We already bypassed validation, so we try direct
                try
                {
                    using var tcp2 = new TcpClient();
                    await tcp2.ConnectAsync(host, port);
                    using var ssl = new System.Net.Security.SslStream(tcp2.GetStream(), false, (a,b,c,d)=>true);
                    await ssl.AuthenticateAsClientAsync(host);
                    var cert = ssl.RemoteCertificate as X509Certificate2 ?? (ssl.RemoteCertificate != null ? new X509Certificate2(ssl.RemoteCertificate) : null);
                    if (cert != null)
                    {
                        res.CertIssuer = cert.Issuer ?? "-";
                        res.CertSubject = cert.Subject ?? "-";
                        res.CertValidFrom = cert.NotBefore.ToString("yyyy/MM/dd HH:mm:ss");
                        res.CertValidTo = cert.NotAfter.ToString("yyyy/MM/dd HH:mm:ss");
                    }
                }
                catch { }
                swTls.Stop();
                res.TlsHandshakeTimeMs = Math.Max(0, swTls.ElapsedMilliseconds - res.RequestTimeMs);
                // Bytes
                try
                {
                    var content = await resp.Content.ReadAsByteArrayAsync();
                    res.ReceivedBytes = content.Length;
                    res.SentBytes = 256; // approximate
                }
                catch { }
                res.Status = resp.IsSuccessStatusCode ? "success" : "fail";
                if (!resp.IsSuccessStatusCode) res.NetError = $"HTTP {res.HttpStatusCode}";
                else res.NetError = "-";
            }
            catch (Exception ex)
            {
                swTls.Stop();
                res.Status = "fail";
                res.NetError = ex.Message;
            }
            swTotal.Stop();
            return res;
        }
    }
}
