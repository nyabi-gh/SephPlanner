using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using SephPlanner.Core.Runtime;

namespace SephPlanner.Diagnostics;

public static class DiagnosticServer
{
    public static WebApplication Build(string[] args, DiagnosticServerOptions? settings = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        var options = settings ?? builder.Configuration.GetSection("Diagnostics").Get<DiagnosticServerOptions>() ?? new DiagnosticServerOptions();
        options.Validate();
        var adminToken = File.ReadAllText(options.AdminTokenFile).Trim();
        if (adminToken.Length < 32) throw new InvalidOperationException("관리자 토큰 파일에 충분한 길이의 무작위 비밀값이 필요합니다.");
        var adminHash = SHA256.HashData(Encoding.UTF8.GetBytes(adminToken));
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Limits.MaxRequestBodySize = DiagnosticArchive.MaximumArchiveBytes;
            // 기본값(초당 240바이트)이면 그만큼만 흘리는 연결이 업로드 시간 제한 내내 서버 전체의 동시 처리 몫을 쥔다.
            server.Limits.MinRequestBodyDataRate = new MinDataRate(
                options.MinimumUploadBytesPerSecond, TimeSpan.FromSeconds(options.MinimumUploadRateGraceSeconds));
        });
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<DiagnosticStore>();
        builder.Services.AddSingleton<DiagnosticHealth>();
        builder.Services.AddHostedService<DiagnosticRetention>();
        builder.Services.Configure<ForwardedHeadersOptions>(forward =>
        {
            forward.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            forward.ForwardLimit = 1;
            forward.KnownIPNetworks.Clear();
            forward.KnownProxies.Clear();
            foreach (var proxy in options.TrustedProxies)
            {
                var address = System.Net.IPAddress.Parse(proxy);
                forward.KnownProxies.Add(address);
                if (address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                    forward.KnownProxies.Add(address.MapToIPv6());
            }
        });
        builder.Services.AddRateLimiter(limits =>
        {
            limits.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // 동시 처리는 보낸 곳마다 세고 서버 전체로도 센다. 곳마다만 세면 주소를 여럿 쓰는 쪽이 업로드를 끝없이 겹쳐 메모리와
            // 디스크를 다 쓰고, 전체로만 세면 느리게 흘리는 연결 둘이 모두의 업로드를 막는다. 빈도는 곳마다만 센다 - 서버 전체
            // 빈도는 몇 곳의 값싼 잘못된 요청으로도 다 써 버려 정상 제보를 막는다. 일감은 전체 동시 처리가, 디스크는 보관 상한이
            // 묶는다. 동시 처리를 앞에 두어, 동시 처리에서 거절된 요청은 빈도 몫을 쓰지 않는다.
            // 업로드 경로와 관리자 경로만 파티션을 만들어 없는 경로 POST 로 파티션 표가 부풀지 않게 한다.
            limits.GlobalLimiter = PartitionedRateLimiter.CreateChained(
                Uploads(context => RateLimitPartition.GetConcurrencyLimiter(SourceOf(context), _ => new ConcurrencyLimiterOptions
                { PermitLimit = options.ConcurrentUploads, QueueLimit = 0 })),
                Uploads(_ => RateLimitPartition.GetConcurrencyLimiter("", _ => new ConcurrencyLimiterOptions
                { PermitLimit = options.TotalConcurrentUploads, QueueLimit = 0 })),
                Uploads(context => RateLimitPartition.GetFixedWindowLimiter(SourceOf(context), _ => new FixedWindowRateLimiterOptions
                { PermitLimit = options.UploadsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })),
                Admin(context => RateLimitPartition.GetConcurrencyLimiter(SourceOf(context), _ => new ConcurrencyLimiterOptions
                { PermitLimit = options.ConcurrentAdminRequests, QueueLimit = 0 })),
                Admin(context => RateLimitPartition.GetFixedWindowLimiter(SourceOf(context), _ => new FixedWindowRateLimiterOptions
                { PermitLimit = options.AdminRequestsPerMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })));
        });
        var app = builder.Build();
        app.UseForwardedHeaders();
        app.Use(async (context, next) =>
        {
            context.Response.Headers.CacheControl = "no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            if (context.Request.Path != "/health" && !context.Request.IsHttps)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            await next(context);
        });
        app.UseRateLimiter();
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/admin"))
            {
                var authorization = context.Request.Headers.Authorization.ToString();
                if (!authorization.StartsWith("Bearer ", StringComparison.Ordinal) ||
                    !CryptographicOperations.FixedTimeEquals(adminHash, SHA256.HashData(Encoding.UTF8.GetBytes(authorization[7..]))))
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }
            await next(context);
        });
        app.MapGet("/health", (DiagnosticHealth health) => health.Failure is { } failure
            ? Results.Text(failure, statusCode: StatusCodes.Status503ServiceUnavailable)
            : Results.Text("ok"));
        app.MapPost("/api/v1/reports", Receive);
        app.MapGet("/admin/reports", async (int? offset, DiagnosticStore store, CancellationToken cancellation) =>
            offset is < 0 ? Results.BadRequest() : Results.Ok(await store.ListAsync(offset ?? 0, cancellation)));
        app.MapGet("/admin/reports/{id}", async (string id, DiagnosticStore store, CancellationToken cancellation) =>
        {
            if (!Guid.TryParseExact(id, "N", out var reportId) || reportId == Guid.Empty) return Results.BadRequest();
            var stream = await store.ReadStreamAsync(reportId, cancellation);
            return stream is null ? Results.NotFound() : Results.File(stream, "application/zip", id + ".zip");
        });
        app.MapDelete("/admin/reports/{id}", async (string id, DiagnosticStore store, CancellationToken cancellation) =>
        {
            if (!Guid.TryParseExact(id, "N", out var reportId) || reportId == Guid.Empty) return Results.BadRequest();
            return await store.DeleteAsync(reportId, cancellation) ? Results.NoContent() : Results.NotFound();
        });
        return app;
    }

    private static async Task<IResult> Receive(HttpContext context, DiagnosticStore store, DiagnosticServerOptions options)
    {
        var request = context.Request;
        if (!MediaTypeHeaderValue.TryParse(request.ContentType, out var mediaType) ||
            !string.Equals(mediaType.MediaType, "application/zip", StringComparison.OrdinalIgnoreCase) ||
            !Guid.TryParseExact(request.Headers["X-SephPlanner-Report-Id"], "N", out var reportId) || reportId == Guid.Empty)
            return Results.BadRequest();
        var hash = request.Headers["X-SephPlanner-SHA256"].ToString();
        if (hash.Length != 64 || hash.Any(character => character is not (>= '0' and <= '9') and not (>= 'a' and <= 'f')))
            return Results.BadRequest();
        if (request.ContentLength > DiagnosticArchive.MaximumArchiveBytes) return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.UploadTimeoutSeconds));
        try
        {
            var saved = await store.SaveAsync(reportId, hash, request.Body, SourceOf(context), timeout.Token);
            return saved switch
            {
                DiagnosticSaveResult.Created => Results.Text(reportId.ToString("N"), "text/plain", statusCode: StatusCodes.Status201Created),
                DiagnosticSaveResult.Duplicate => Results.Text(reportId.ToString("N"), "text/plain"),
                DiagnosticSaveResult.Conflict => Results.Conflict(),
                DiagnosticSaveResult.Full => Results.StatusCode(StatusCodes.Status507InsufficientStorage),
                DiagnosticSaveResult.SourceFull => Results.StatusCode(StatusCodes.Status429TooManyRequests),
                _ => throw new InvalidOperationException("처리하지 못한 진단 저장 결과입니다."),
            };
        }
        catch (InvalidDataException) { return Results.BadRequest(); }
        catch (JsonException) { return Results.BadRequest(); }
        catch (DecoderFallbackException) { return Results.BadRequest(); }
        catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
        {
            return Results.Empty;
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested)
        {
            return Results.StatusCode(StatusCodes.Status408RequestTimeout);
        }
    }

    // 라우팅은 메서드를 대소문자 없이 맞추고 후행 슬래시도 같은 경로로 받는다. 업로드 경로와 관리자 경로만 각각 제한한다.
    private static PartitionedRateLimiter<HttpContext> Uploads(Func<HttpContext, RateLimitPartition<string>> partition) =>
        PartitionedRateLimiter.Create<HttpContext, string>(context =>
            HttpMethods.IsPost(context.Request.Method) &&
            string.Equals(context.Request.Path.Value?.TrimEnd('/'), "/api/v1/reports", StringComparison.OrdinalIgnoreCase)
                ? partition(context)
                : RateLimitPartition.GetNoLimiter("other"));

    private static PartitionedRateLimiter<HttpContext> Admin(Func<HttpContext, RateLimitPartition<string>> partition) =>
        PartitionedRateLimiter.Create<HttpContext, string>(context =>
            context.Request.Path.StartsWithSegments("/admin")
                ? partition(context)
                : RateLimitPartition.GetNoLimiter("other"));

    /// <summary>
    /// 한도와 몫을 나누는 단위. 전달 헤더를 푼 뒤의 주소다. IPv6 는 한 회선이 /64 를 통째로 받는 것이 보통이라
    /// 주소마다 나누면 한 사람이 몫을 무한히 늘린다.
    /// </summary>
    internal static string SourceOf(HttpContext context)
    {
        var address = context.Connection.RemoteIpAddress;
        if (address is null) return "";
        if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (address.AddressFamily != System.Net.Sockets.AddressFamily.InterNetworkV6) return address.ToString();
        return Convert.ToHexStringLower(address.GetAddressBytes(), 0, 8) + "/64";
    }
}
