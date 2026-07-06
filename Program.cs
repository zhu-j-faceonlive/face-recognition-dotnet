using System.Collections.Concurrent;
using FaceRecognition.Api;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

var builder = WebApplication.CreateBuilder(args);

// ── Configuration (env overrides appsettings) ───────────────────────────────
string licenseKey = builder.Configuration["FACEONLIVE_LICENSE_KEY"] ?? "";
string sdkLib     = builder.Configuration["FACEONLIVE_SDK_LIB"] ?? "libfaceonlive";
float matchThreshold    = ReadFloat(builder.Configuration["MATCH_THRESHOLD"], 0.70f);
float livenessThreshold = ReadFloat(builder.Configuration["LIVENESS_THRESHOLD"], 0.50f);

// Limit upload size (10 MB) for the multipart image endpoints.
builder.Services.Configure<Microsoft.AspNetCore.Http.Features.FormOptions>(o =>
{
    o.MultipartBodyLengthLimit = 10 * 1024 * 1024;
});

builder.Services.AddProblemDetails();

// ── Activate + initialize the SDK ONCE at startup ───────────────────────────
var sdk = new FaceSdk(sdkLib);
string sdkState;
try
{
    int act = sdk.Activate(licenseKey, (int)MachineType.Machine);
    if (act != (int)SdkStatus.SdkSuccess)
        throw new FaceSdkException($"Activation failed with status {(SdkStatus)act}.", (SdkStatus)act);

    int init = sdk.Init();
    if (init != (int)SdkStatus.SdkSuccess)
        throw new FaceSdkException($"Init failed with status {(SdkStatus)init}.", (SdkStatus)init);

    sdkState = "ready";
}
catch (FaceSdkException ex)
{
    // Do NOT crash the whole process: /health should still report the problem
    // clearly, and biometric endpoints will return 503 until the SDK is fixed.
    sdkState = $"unavailable: {ex.Message}";
}

builder.Services.AddSingleton(sdk);

// A tiny in-memory enrolled gallery for the 1:N /identify demo. In production
// this would be a database of persisted templates. Populated lazily on demand
// via the SDK once it is ready (see EnsureDemoGallery).
var gallery = new ConcurrentDictionary<string, byte[]>();
builder.Services.AddSingleton(gallery);

var app = builder.Build();
app.UseExceptionHandler();
app.UseStatusCodePages();

// ── GET /health ─────────────────────────────────────────────────────────────
app.MapGet("/health", (FaceSdk s) => Results.Ok(new
{
    status = s.IsInitialized ? "ok" : "degraded",
    sdk = new
    {
        activated = s.IsActivated,
        initialized = s.IsInitialized,
        detail = sdkState,
    },
    thresholds = new { match = matchThreshold, liveness = livenessThreshold },
}));

// ── POST /v1/detect ─────────────────────────────────────────────────────────
// multipart/form-data: field "image" -> faces with liveness scores.
app.MapPost("/v1/detect", async Task<Results<Ok<DetectResponse>, ProblemHttpResult>> (
    HttpRequest request, FaceSdk s) =>
{
    var (bytes, error) = await ReadImageAsync(request, "image");
    if (error is not null) return error;

    return Guard(s, () =>
    {
        Face[] faces = s.DetectFaces(bytes!);
        return TypedResults.Ok(new DetectResponse(faces));
    });
});

// ── POST /v1/match ──────────────────────────────────────────────────────────
// multipart/form-data: fields "image1" + "image2" -> {similarity, isMatch}.
app.MapPost("/v1/match", async Task<Results<Ok<MatchResult>, ProblemHttpResult>> (
    HttpRequest request, FaceSdk s) =>
{
    var (a, errA) = await ReadImageAsync(request, "image1");
    if (errA is not null) return errA;
    var (b, errB) = await ReadImageAsync(request, "image2");
    if (errB is not null) return errB;

    return Guard(s, () =>
    {
        byte[] ta = ExtractPrimaryTemplate(s, a!, out _);
        byte[] tb = ExtractPrimaryTemplate(s, b!, out _);
        float similarity = s.Compare(ta, tb);
        return TypedResults.Ok(new MatchResult(similarity, similarity >= matchThreshold, matchThreshold));
    });
});

// ── POST /v1/identify ───────────────────────────────────────────────────────
// multipart/form-data: field "image" -> ranked candidates from the gallery.
// Liveness gating: a spoofed probe is rejected before searching.
app.MapPost("/v1/identify", async Task<Results<Ok<IdentifyResponse>, ProblemHttpResult>> (
    HttpRequest request, FaceSdk s, ConcurrentDictionary<string, byte[]> gal) =>
{
    var (bytes, error) = await ReadImageAsync(request, "image");
    if (error is not null) return error;

    return Guard(s, () =>
    {
        Face[] faces = s.DetectFaces(bytes!);
        if (faces.Length == 0)
            return TypedResults.Ok(new IdentifyResponse(false, 0f, Array.Empty<Candidate>()));

        Face probe = faces.OrderByDescending(f => f.Width * f.Height).First();

        // Liveness gate: reject spoofs before doing any identification.
        if (probe.LivenessScore < livenessThreshold)
            return TypedResults.Ok(new IdentifyResponse(false, probe.LivenessScore, Array.Empty<Candidate>()));

        byte[] probeTemplate = s.ExtractTemplate(bytes!, probe);

        var ranked = gal
            .Select(kv => new { kv.Key, Score = s.Compare(probeTemplate, kv.Value) })
            .Where(x => x.Score >= matchThreshold)
            .OrderByDescending(x => x.Score)
            .Select((x, i) => new Candidate(x.Key, x.Score, i + 1))
            .ToList();

        return TypedResults.Ok(new IdentifyResponse(true, probe.LivenessScore, ranked));
    });
});

app.Run();

// ── Helpers ─────────────────────────────────────────────────────────────────

static float ReadFloat(string? raw, float fallback) =>
    float.TryParse(raw, System.Globalization.NumberStyles.Float,
        System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : fallback;

// Reads a single named image file from a multipart request.
static async Task<(byte[]? Bytes, ProblemHttpResult? Error)> ReadImageAsync(HttpRequest request, string field)
{
    if (!request.HasFormContentType)
        return (null, Problem("Expected multipart/form-data.", StatusCodes.Status415UnsupportedMediaType));

    var form = await request.ReadFormAsync();
    IFormFile? file = form.Files[field];
    if (file is null || file.Length == 0)
        return (null, Problem($"Missing or empty form file '{field}'.", StatusCodes.Status400BadRequest));

    using var ms = new MemoryStream();
    await file.CopyToAsync(ms);
    return (ms.ToArray(), null);
}

// Detects the largest face in an image and extracts its template.
static byte[] ExtractPrimaryTemplate(FaceSdk s, byte[] image, out Face face)
{
    Face[] faces = s.DetectFaces(image);
    if (faces.Length == 0)
        throw new NoFaceException();
    face = faces.OrderByDescending(f => f.Width * f.Height).First();
    return s.ExtractTemplate(image, face);
}

// Wraps SDK calls: maps SDK/no-face errors to proper problem-details responses.
static Results<Ok<T>, ProblemHttpResult> Guard<T>(FaceSdk s, Func<Ok<T>> body)
{
    if (!s.IsInitialized)
        return Problem("Face SDK is not initialized. Check /health and your license key.",
            StatusCodes.Status503ServiceUnavailable);

    try
    {
        return body();
    }
    catch (NoFaceException)
    {
        return Problem("No face detected in the supplied image.", StatusCodes.Status422UnprocessableEntity);
    }
    catch (FaceSdkException ex)
    {
        int code = ex.Status is SdkStatus.SdkInitError or SdkStatus.SdkNoActivated
            ? StatusCodes.Status503ServiceUnavailable
            : StatusCodes.Status502BadGateway;
        return Problem(ex.Message, code);
    }
    catch (ArgumentException ex)
    {
        return Problem(ex.Message, StatusCodes.Status400BadRequest);
    }
}

static ProblemHttpResult Problem(string detail, int status) =>
    TypedResults.Problem(detail: detail, statusCode: status);

// Marker exception used to convert "no face" into a 422 response.
public sealed class NoFaceException : Exception;
