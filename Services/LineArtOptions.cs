namespace ColoringStudio.Services;

public sealed class LineArtOptions
{
    public long MaxUploadBytes { get; set; } = 10 * 1024 * 1024;

    /// <summary>Checked from the image header, before any pixels are decoded.</summary>
    public long MaxSourcePixels { get; set; } = 60_000_000;

    public int MaxOutputSide { get; set; } = 1600;

    public int MaxConcurrentJobs { get; set; } = 2;
}

public sealed class RateLimitOptions
{
    public int RequestsPerMinute { get; set; } = 20;

    /// <summary>Uploads are buffered in memory, so this bounds total buffer size.</summary>
    public int MaxConcurrentUploads { get; set; } = 16;

    /// <summary>Header holding the real client address when behind a proxy. Empty = use the socket address.</summary>
    public string ClientIpHeader { get; set; } = "";
}

/// <param name="Detail">0 (only the main shapes) to 100 (fine texture).</param>
/// <param name="Thickness">1 (hairline) to 5 (marker).</param>
public readonly record struct LineArtSettings(int Detail, double Thickness)
{
    public static bool TryFromPreset(string? name, out LineArtSettings settings)
    {
        (var known, settings) = name?.Trim().ToLowerInvariant() switch
        {
            "soft" => (true, new LineArtSettings(75, 1)),
            null or "" or "balanced" => (true, new LineArtSettings(50, 2)),
            "bold" => (true, new LineArtSettings(20, 3.5)),
            _ => (false, default),
        };
        return known;
    }
}

/// <summary>The upload can't be used; the message is safe to show to the user.</summary>
public sealed class InvalidImageException(string message) : Exception(message);
