namespace FaceRecognition.Api;

/// <summary>
/// A single detected face: bounding box, key landmarks and a passive-liveness
/// score in the range 0.0 (spoof) .. 1.0 (genuine live face).
/// </summary>
public sealed record Face(
    int X,
    int Y,
    int Width,
    int Height,
    float LivenessScore,
    IReadOnlyList<Landmark> Landmarks);

/// <summary>A 2D facial landmark point (e.g. eye/nose/mouth corner).</summary>
public sealed record Landmark(float X, float Y);

/// <summary>Result of a 1:1 verification between two images.</summary>
public sealed record MatchResult(
    float Similarity,
    bool IsMatch,
    float Threshold);

/// <summary>A ranked identification candidate from a 1:N gallery search.</summary>
public sealed record Candidate(
    string SubjectId,
    float Similarity,
    int Rank);

/// <summary>Response body for POST /v1/detect.</summary>
public sealed record DetectResponse(IReadOnlyList<Face> Faces);

/// <summary>Response body for POST /v1/identify.</summary>
public sealed record IdentifyResponse(
    bool LivenessPassed,
    float ProbeLivenessScore,
    IReadOnlyList<Candidate> Candidates);

/// <summary>An enrolled gallery subject (template extracted once at startup).</summary>
public sealed record GallerySubject(string SubjectId, byte[] Template);
