using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Threading.RateLimiting;
using ColoringStudio.Services;
using Microsoft.AspNetCore.Http.Features;

var builder = WebApplication.CreateBuilder(args);

var lineArt = builder.Configuration.GetSection("LineArt").Get<LineArtOptions>() ?? new();
var limits = builder.Configuration.GetSection("RateLimit").Get<RateLimitOptions>() ?? new();
var maxUploadText = $"{lineArt.MaxUploadBytes / (1024 * 1024.0):0.#} MB";

// Multipart boundaries and the settings fields need a little room on top of the photo itself.
var maxRequestBytes = lineArt.MaxUploadBytes + 64 * 1024;

builder.WebHost.ConfigureKestrel(kestrel =>
{
    kestrel.AddServerHeader = false;
    kestrel.Limits.MaxRequestBodySize = maxRequestBytes;
});

builder.Services.AddSingleton(lineArt);
builder.Services.AddSingleton<LineArtGenerator>();

builder.Services.AddRateLimiter(limiter =>
{
    limiter.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
        context.Request.Path.StartsWithSegments("/api")
            ? RateLimitPartition.GetConcurrencyLimiter("api", _ => new ConcurrencyLimiterOptions
            {
                PermitLimit = limits.MaxConcurrentUploads,
            })
            : RateLimitPartition.GetNoLimiter(""));

    limiter.AddPolicy("per-client", context =>
        RateLimitPartition.GetSlidingWindowLimiter(ClientKey(context), _ => new SlidingWindowRateLimiterOptions
        {
            PermitLimit = limits.RequestsPerMinute,
            Window = TimeSpan.FromMinutes(1),
            SegmentsPerWindow = 6,
        }));

    limiter.OnRejected = async (context, ct) =>
    {
        context.HttpContext.Response.Headers.RetryAfter = "15";
        await Error(429, "Too many photos in a short time. Please wait a moment and try again.")
            .ExecuteAsync(context.HttpContext);
    };
});

var app = builder.Build();
using var jobs = new SemaphoreSlim(lineArt.MaxConcurrentJobs);

app.Use((context, next) =>
{
    var headers = context.Response.Headers;
    headers.XContentTypeOptions = "nosniff";
    headers["Referrer-Policy"] = "no-referrer";
    headers.ContentSecurityPolicy =
        "default-src 'self'; img-src 'self' blob: data:; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
    return next(context);
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    // Revalidate by ETag, so neither browsers nor Cloudflare serve old scripts after a deploy.
    OnPrepareResponse = file => file.Context.Response.Headers.CacheControl = "no-cache",
});
app.UseRateLimiter();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

app.MapPost("/api/lineart", async (HttpContext context, LineArtGenerator generator, ILogger<Program> logger) =>
{
    var ct = context.RequestAborted;
    context.Response.Headers.CacheControl = "no-store";

    if (!context.Request.HasFormContentType)
        return Error(400, "Send the photo as multipart/form-data in a field named 'file'.");

    IFormCollection form;
    try
    {
        // The threshold keeps the upload in memory; by default larger files spill to a temp file on disk.
        form = await context.Request.ReadFormAsync(new FormOptions
        {
            MemoryBufferThreshold = (int)maxRequestBytes,
            MultipartBodyLengthLimit = maxRequestBytes,
            ValueCountLimit = 16,
        }, ct);
    }
    catch (BadHttpRequestException e) when (e.StatusCode == 413)
    {
        return Error(413, $"This photo is too large. The limit is {maxUploadText}.");
    }
    catch (Exception e) when (e is InvalidDataException or IOException && !ct.IsCancellationRequested)
    {
        return Error(400, "The upload was incomplete or malformed. Please try again.");
    }

    if (form.Files.GetFile("file") is not { Length: > 0 } file)
        return Error(400, "Please choose a photo first.");
    if (file.Length > lineArt.MaxUploadBytes)
        return Error(413, $"This photo is too large. The limit is {maxUploadText}.");

    if (!TryReadSettings(form, out var settings, out var problem))
        return Error(400, problem);

    var bytes = new byte[file.Length];
    await using (var stream = file.OpenReadStream())
        await stream.ReadExactlyAsync(bytes, ct);

    if (!await jobs.WaitAsync(TimeSpan.FromSeconds(20), ct))
        return Error(503, "The studio is busy right now. Please try again in a moment.");
    try
    {
        var started = Stopwatch.GetTimestamp();
        var png = generator.Generate(bytes, settings, ct);
        logger.LogInformation("Line art: {InputBytes} bytes in, {OutputBytes} out, {Elapsed:0} ms",
            bytes.Length, png.Length, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return Results.Bytes(png, "image/png");
    }
    catch (InvalidImageException e)
    {
        return Error(400, e.Message);
    }
    finally
    {
        jobs.Release();
    }
}).RequireRateLimiting("per-client");

app.Run();

static IResult Error(int status, string message) => Results.Json(new { error = message }, statusCode: status);

static bool TryReadSettings(IFormCollection form, out LineArtSettings settings, out string problem)
{
    problem = "";
    if (!LineArtSettings.TryFromPreset(form["preset"], out settings))
    {
        problem = "Unknown preset. Use soft, balanced or bold.";
        return false;
    }
    if (form.TryGetValue("detail", out var detailText))
    {
        if (!int.TryParse(detailText, CultureInfo.InvariantCulture, out var detail) || detail is < 0 or > 100)
        {
            problem = "Detail must be a whole number from 0 to 100.";
            return false;
        }
        settings = settings with { Detail = detail };
    }
    if (form.TryGetValue("thickness", out var thicknessText))
    {
        if (!double.TryParse(thicknessText, CultureInfo.InvariantCulture, out var thickness) || thickness is not (>= 1 and <= 5))
        {
            problem = "Thickness must be a number from 1 to 5.";
            return false;
        }
        settings = settings with { Thickness = thickness };
    }
    return true;
}

string ClientKey(HttpContext context)
{
    var address = context.Connection.RemoteIpAddress;
    if (limits.ClientIpHeader.Length > 0
        && IPAddress.TryParse(context.Request.Headers[limits.ClientIpHeader], out var forwarded))
        address = forwarded;

    if (address is null) return "unknown";
    if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
    if (address.AddressFamily != AddressFamily.InterNetworkV6) return address.ToString();

    // One IPv6 customer owns a whole /64, so limit by that prefix.
    return Convert.ToHexString(address.GetAddressBytes(), 0, 8);
}
