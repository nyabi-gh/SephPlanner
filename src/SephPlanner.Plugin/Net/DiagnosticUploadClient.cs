#nullable enable
using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Threading;
using System.Threading.Tasks;
using SephPlanner.Core.Runtime;
using SephPlanner.Core.Text;

namespace SephPlanner.Plugin.Net
{
    public sealed class DiagnosticUploadClient : IDisposable
    {
        public const string DefaultEndpoint = "https://sephplanner.nyabi.me/api/v1/reports";
        private readonly HttpClient _http;

        public DiagnosticUploadClient() : this(new HttpClientHandler { AllowAutoRedirect = false }) { }

        public DiagnosticUploadClient(HttpMessageHandler handler)
        {
            _http = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        }

        // 보내는 항목이 바뀌면 올린다. 동의 열쇠가 바뀌어 이미 동의한 사람에게도 다시 묻는다
        // (docs/DIAGNOSTIC-UPLOAD.md). 서버가 보는 SchemaVersion 과 따로 두어 파일 구성이 같으면 서버는 그대로다.
        public const string DisclosureVersion = "extension-notes";

        public static string ConsentKey(Uri endpoint) =>
            DisclosureVersion + "|" + DiagnosticArchive.SchemaVersion + "|" + endpoint.AbsoluteUri;

        // 동의 여부는 매 프레임 묻는다. 그때마다 Uri 와 열쇠 문자열을 짓지 않게 한 번만 만든다.
        public static readonly Uri DefaultEndpointUri = new Uri(DefaultEndpoint);
        public static readonly string DefaultConsentKey = ConsentKey(DefaultEndpointUri);

        public Task<string> SendAsync(Uri endpoint, string consent, Guid reportId, byte[] archive, CancellationToken cancellation) =>
            SendCoreAsync(endpoint, consent, ConsentKey(endpoint), reportId, archive, cancellation);

        public Task<string> SendAutomaticAsync(Uri endpoint, string automaticConsent, Guid reportId, byte[] archive, CancellationToken cancellation) =>
            SendCoreAsync(endpoint, automaticConsent, AutomaticDiagnosticPolicy.ConsentKey(endpoint), reportId, archive, cancellation);

        private async Task<string> SendCoreAsync(Uri endpoint, string consent, string expectedConsent, Guid reportId, byte[] archive, CancellationToken cancellation)
        {
            if (endpoint.Scheme != Uri.UriSchemeHttps || endpoint.UserInfo.Length != 0 || endpoint.Fragment.Length != 0 ||
                endpoint.Query.Length != 0 || consent != expectedConsent)
                throw new Phrase("진단 수신 주소에 대한 전송 동의가 없습니다.").As(message => new InvalidOperationException(message));
            if (reportId == Guid.Empty || archive.Length == 0 || archive.Length > DiagnosticArchive.MaximumArchiveBytes)
                throw new Phrase("전송할 진단 자료가 올바르지 않습니다.").As(message => new InvalidDataException(message));
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint);
            request.Headers.Add("X-SephPlanner-Report-Id", reportId.ToString("N"));
            request.Headers.Add("X-SephPlanner-SHA256", DiagnosticArchive.Hash(archive));
            request.Content = new ByteArrayContent(archive);
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellation).ConfigureAwait(false);
            if (response.StatusCode != HttpStatusCode.Created && response.StatusCode != HttpStatusCode.OK)
                throw new Phrase("진단 서버가 전송을 받지 못했습니다. HTTP {0}", (int)response.StatusCode).As(message => new HttpRequestException(message));
            using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            var bytes = new byte[33];
            var count = 0;
            while (count < bytes.Length)
            {
                var read = await stream.ReadAsync(bytes.AsMemory(count, bytes.Length - count), cancellation).ConfigureAwait(false);
                if (read == 0) break;
                count += read;
            }
            var receipt = System.Text.Encoding.ASCII.GetString(bytes, 0, count);
            if (receipt != reportId.ToString("N")) throw new Phrase("진단 접수 번호가 일치하지 않습니다.").As(message => new InvalidDataException(message));
            return receipt;
        }

        public void Dispose() => _http.Dispose();
    }
}
