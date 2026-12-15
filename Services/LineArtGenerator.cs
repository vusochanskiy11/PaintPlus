using SkiaSharp;

namespace ColoringStudio.Services;

/// <summary>
/// Photo to coloring-book outlines, entirely in memory:
/// decode, resize, grayscale (plus color difference), edge-preserving smoothing, difference of Gaussians,
/// hysteresis threshold, speck removal, closing lines into shapes, line thickening, PNG.
/// </summary>
public sealed class LineArtGenerator(LineArtOptions options)
{
    private const int MinSourceSide = 16;

    // Small photos are enlarged so the outlines are still smooth when printed.
    private const int MinOutputSide = 1000;

    // Filter sizes below are tuned at this resolution and scaled from it.
    private const float ReferenceSide = 1600f;

    public byte[] Generate(byte[] source, LineArtSettings settings, CancellationToken ct = default)
    {
        var (gray, red, blue) = Load(source);
        ct.ThrowIfCancellationRequested();

        var scale = Math.Max(gray.Width, gray.Height) / ReferenceSide;
        var detail = Math.Clamp(settings.Detail, 0, 100) / 100f;
        StretchContrast(gray);

        var smoothRadius = Math.Max(2, (int)MathF.Round(6 * scale));
        var epsilon = LogLerp(0.006f, 0.0003f, detail);
        // Color differences span a much smaller range than brightness, so less counts as a real edge.
        var colorEpsilon = epsilon * 0.15f;
        var sigma = MathF.Max(0.7f, Lerp(2.6f, 1.0f, detail) * scale);

        var edges = new Plane[3];
        Parallel.For(0, 3, i => edges[i] = i switch
        {
            0 => DarkSide(GuidedSmooth(gray, smoothRadius, epsilon), sigma),
            // JPEG stores color more coarsely than brightness, so look at it a little more broadly.
            1 => DarkSide(GuidedSmooth(red, smoothRadius, colorEpsilon), sigma * 1.3f),
            _ => DarkSide(GuidedSmooth(blue, smoothRadius, colorEpsilon), sigma * 1.3f),
        });
        ct.ThrowIfCancellationRequested();

        var strong = LogLerp(0.022f, 0.005f, detail);
        var minArea = (int)(LogLerp(900, 90, detail) * scale * scale);
        var edge = AddColorEdges(edges[0], edges[1], edges[2], sigma);
        var lines = FindLines(edge, strong, strong * 0.3f, minArea);
        ct.ThrowIfCancellationRequested();

        var borders = RegionBuilder.FindBorders(edge.Data, lines, gray.Width, gray.Height,
            // A long faint edge still makes a border, even where it is too weak to be drawn by itself.
            strong: strong * 0.4f,
            gap: Math.Max(2, (int)MathF.Round(16 * scale)),
            minArea: (int)(LogLerp(4000, 400, detail) * scale * scale),
            minEvidence: 0.35f);
        for (var i = 0; i < lines.Length; i++) lines[i] |= borders[i];
        ct.ThrowIfCancellationRequested();

        var radius = MathF.Max(0.7f, (float)(Math.Clamp(settings.Thickness, 1, 5) - 0.4) * 0.9f * scale);
        return EncodePng(Ink(lines, gray.Width, gray.Height, radius));
    }

    // ---------------------------------------------------------------- decoding

    private Channels Load(byte[] source)
    {
        using var data = SKData.CreateCopy(source);
        using var codec = SKCodec.Create(data);
        if (codec is null)
            throw new InvalidImageException("This file isn't a readable image. Please use a JPEG, PNG or WEBP photo.");

        if (codec.EncodedFormat is not (SKEncodedImageFormat.Jpeg or SKEncodedImageFormat.Png or SKEncodedImageFormat.Webp))
            throw new InvalidImageException("Only JPEG, PNG and WEBP photos are supported.");

        var (w, h) = (codec.Info.Width, codec.Info.Height);
        if (w < MinSourceSide || h < MinSourceSide)
            throw new InvalidImageException("This image is too small to turn into outlines.");
        if ((long)w * h > options.MaxSourcePixels)
            throw new InvalidImageException($"This image has too many pixels (limit: {options.MaxSourcePixels / 1_000_000} megapixels).");

        var longSide = Math.Max(w, h);
        var targetSide = Math.Clamp(longSide, Math.Min(MinOutputSide, options.MaxOutputSide), options.MaxOutputSide);
        var ratio = (float)targetSide / longSide;

        // JPEG can decode straight to a reduced size, which saves most of the memory on phone photos.
        var decodeSize = ratio < 1 ? codec.GetScaledDimensions(ratio) : new SKSizeI(w, h);
        if (Math.Max(decodeSize.Width, decodeSize.Height) < targetSide)
            decodeSize = new SKSizeI(w, h);

        using var decoded = new SKBitmap(new SKImageInfo(decodeSize.Width, decodeSize.Height, SKColorType.Rgba8888, SKAlphaType.Premul));
        if (codec.GetPixels(decoded.Info, decoded.GetPixels()) != SKCodecResult.Success)
            throw new InvalidImageException("This image is damaged or incomplete and couldn't be read.");

        var resizedInfo = decoded.Info.WithSize(
            Math.Max(1, (int)MathF.Round(w * ratio)),
            Math.Max(1, (int)MathF.Round(h * ratio)));
        using var resized = decoded.Resize(resizedInfo, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))
            ?? throw new InvalidOperationException("Resize failed.");

        return Split(resized, codec.EncodedOrigin);
    }

    /// <summary>Brightness and color difference over white, with the camera's EXIF rotation applied.</summary>
    private static Channels Split(SKBitmap bitmap, SKEncodedOrigin origin)
    {
        int w = bitmap.Width, h = bitmap.Height, stride = bitmap.RowBytes;
        var pixels = bitmap.GetPixelSpan();
        var swap = origin is SKEncodedOrigin.LeftTop or SKEncodedOrigin.RightTop
            or SKEncodedOrigin.RightBottom or SKEncodedOrigin.LeftBottom;
        var gray = new Plane(swap ? h : w, swap ? w : h);
        var red = new Plane(gray.Width, gray.Height);
        var blue = new Plane(gray.Width, gray.Height);

        for (var y = 0; y < h; y++)
        {
            var row = pixels.Slice(y * stride, w * 4);
            for (var x = 0; x < w; x++)
            {
                var p = row.Slice(x * 4, 4);
                // Premultiplied, so adding the missing alpha composites over white.
                var paper = 255 - p[3];
                float r = (p[0] + paper) / 255f, g = (p[1] + paper) / 255f, b = (p[2] + paper) / 255f;
                var value = 0.299f * r + 0.587f * g + 0.114f * b;
                var (dx, dy) = origin switch
                {
                    SKEncodedOrigin.TopRight => (w - 1 - x, y),
                    SKEncodedOrigin.BottomRight => (w - 1 - x, h - 1 - y),
                    SKEncodedOrigin.BottomLeft => (x, h - 1 - y),
                    SKEncodedOrigin.LeftTop => (y, x),
                    SKEncodedOrigin.RightTop => (h - 1 - y, x),
                    SKEncodedOrigin.RightBottom => (h - 1 - y, w - 1 - x),
                    SKEncodedOrigin.LeftBottom => (y, w - 1 - x),
                    _ => (x, y),
                };
                var target = dy * gray.Width + dx;
                gray.Data[target] = value;
                red.Data[target] = 0.713f * (r - value);
                blue.Data[target] = 0.564f * (b - value);
            }
        }
        return new Channels(gray, red, blue);
    }

    private static byte[] EncodePng(Plane ink)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(ink.Width, ink.Height, SKColorType.Gray8, SKAlphaType.Opaque));
        var pixels = bitmap.GetPixelSpan();
        for (var y = 0; y < ink.Height; y++)
        {
            var row = pixels.Slice(y * bitmap.RowBytes, ink.Width);
            for (var x = 0; x < ink.Width; x++)
                row[x] = (byte)(255.5f - 255f * ink.Data[y * ink.Width + x]);
        }
        using var png = bitmap.Encode(SKEncodedImageFormat.Png, 100);
        return png.ToArray();
    }

    // --------------------------------------------------------------- filtering

    /// <summary>Maps the 1st-99th percentile to 0-1 so dim or hazy photos get outlines too.</summary>
    private static void StretchContrast(Plane p)
    {
        var histogram = new int[256];
        foreach (var v in p.Data) histogram[(int)(Math.Clamp(v, 0, 1) * 255)]++;

        var cut = p.Data.Length / 100;
        int low = 0, high = 255;
        for (var n = histogram[0]; n <= cut && low < 255; n += histogram[low]) low++;
        for (var n = histogram[255]; n <= cut && high > 0; n += histogram[high]) high--;

        // A nearly flat image only has noise to amplify, so limit the gain to 4x.
        var range = Math.Max(high - low, 64) / 255f;
        var offset = low / 255f;
        for (var i = 0; i < p.Data.Length; i++)
            p.Data[i] = Math.Clamp((p.Data[i] - offset) / range, 0, 1);
    }

    /// <summary>Self-guided filter: flattens texture weaker than epsilon (a variance) and keeps real edges sharp.</summary>
    private static Plane GuidedSmooth(Plane image, int radius, float epsilon)
    {
        var src = image.Data;
        var a = new float[src.Length];
        for (var i = 0; i < src.Length; i++) a[i] = src[i] * src[i];

        var mean = BoxBlur(image, radius).Data;
        a = BoxBlur(image with { Data = a }, radius).Data;
        var b = new float[src.Length];
        for (var i = 0; i < src.Length; i++)
        {
            var variance = MathF.Max(0, a[i] - mean[i] * mean[i]);
            a[i] = variance / (variance + epsilon);
            b[i] = mean[i] * (1 - a[i]);
        }

        a = BoxBlur(image with { Data = a }, radius).Data;
        b = BoxBlur(image with { Data = b }, radius).Data;
        for (var i = 0; i < src.Length; i++) b[i] += a[i] * src[i];
        return image with { Data = b };
    }

    /// <summary>Difference of Gaussians: positive in a thin band on the lower-valued side of every edge.</summary>
    private static Plane DarkSide(Plane image, float sigma)
    {
        var narrow = GaussianBlur(image, sigma).Data;
        var result = GaussianBlur(image, sigma * 1.6f);
        for (var i = 0; i < narrow.Length; i++) result.Data[i] -= narrow[i];
        return result;
    }

    /// <summary>
    /// Adds edges between colors of equal brightness, which grayscale alone can't see. Each channel is held
    /// back next to edges already found in the ones before it, where it would only double the line.
    /// </summary>
    private static Plane AddColorEdges(Plane gray, Plane red, Plane blue, float sigma)
    {
        const float colorWeight = 2f;
        var result = gray with { Data = [.. gray.Data] };
        var found = gray with { Data = Array.ConvertAll(gray.Data, MathF.Abs) };

        foreach (var channel in new[] { red, blue })
        {
            var nearby = GaussianBlur(found, sigma * 2.5f).Data;
            for (var i = 0; i < nearby.Length; i++)
            {
                var value = colorWeight * channel.Data[i];
                result.Data[i] = MathF.Max(result.Data[i], value - 4 * nearby[i]);
                found.Data[i] = MathF.Max(found.Data[i], MathF.Abs(value));
            }
        }
        return result;
    }

    /// <summary>Joins edge pixels into lines, keeping faint stretches only where they continue a strong one.</summary>
    private static bool[] FindLines(Plane image, float strong, float weak, int minArea)
    {
        var edge = image.Data;
        int w = image.Width, h = image.Height;

        var lines = new bool[edge.Length];
        var visited = new bool[edge.Length];
        var queue = new int[edge.Length];

        for (var start = 0; start < edge.Length; start++)
        {
            if (visited[start] || edge[start] < weak) continue;

            // Collect one connected (8-way) group of line pixels.
            int head = 0, count = 0;
            var hasStrong = false;
            queue[count++] = start;
            visited[start] = true;
            while (head < count)
            {
                var i = queue[head++];
                hasStrong |= edge[i] >= strong;
                int x = i % w, y = i / w;
                for (var ny = Math.Max(0, y - 1); ny <= Math.Min(h - 1, y + 1); ny++)
                for (var nx = Math.Max(0, x - 1); nx <= Math.Min(w - 1, x + 1); nx++)
                {
                    var n = ny * w + nx;
                    if (visited[n] || edge[n] < weak) continue;
                    visited[n] = true;
                    queue[count++] = n;
                }
            }

            if (!hasStrong || count < minArea) continue;
            for (var k = 0; k < count; k++) lines[queue[k]] = true;
        }
        return lines;
    }

    /// <summary>Grows the lines by a (fractional) radius and anti-aliases them. 1 = black, 0 = paper.</summary>
    private static Plane Ink(bool[] lines, int w, int h, float radius)
    {
        var ink = new Plane(w, h);
        var reach = (int)MathF.Ceiling(radius + 0.5f);

        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            if (!lines[y * w + x]) continue;
            ink.Data[y * w + x] = 1;
            if (radius <= 0 || IsInterior(lines, w, h, x, y)) continue;

            for (var ny = Math.Max(0, y - reach); ny <= Math.Min(h - 1, y + reach); ny++)
            for (var nx = Math.Max(0, x - reach); nx <= Math.Min(w - 1, x + reach); nx++)
            {
                float dx = nx - x, dy = ny - y;
                var coverage = Math.Clamp(radius + 0.5f - MathF.Sqrt(dx * dx + dy * dy), 0, 1);
                ref var cell = ref ink.Data[ny * w + nx];
                if (coverage > cell) cell = coverage;
            }
        }

        // Blur then steepen: rounds off pixel staircases while leaving solid black and pure white.
        var result = GaussianBlur(ink, 0.9f);
        for (var i = 0; i < result.Data.Length; i++)
            result.Data[i] = Math.Clamp((result.Data[i] - 0.22f) / 0.5f, 0, 1);
        return result;
    }

    private static bool IsInterior(bool[] lines, int w, int h, int x, int y)
    {
        var i = y * w + x;
        return x > 0 && y > 0 && x < w - 1 && y < h - 1
            && lines[i - 1] && lines[i + 1] && lines[i - w] && lines[i + w];
    }

    // ------------------------------------------------------------------- blurs

    private static Plane GaussianBlur(Plane source, float sigma)
    {
        var radius = (int)MathF.Ceiling(sigma * 3);
        var kernel = new float[radius * 2 + 1];
        var sum = 0f;
        for (var i = 0; i < kernel.Length; i++)
            sum += kernel[i] = MathF.Exp(-(i - radius) * (i - radius) / (2 * sigma * sigma));
        for (var i = 0; i < kernel.Length; i++) kernel[i] /= sum;

        int w = source.Width, h = source.Height;
        var temp = new float[w * h];
        var result = new Plane(w, h);

        for (var y = 0; y < h; y++)
        {
            var row = source.Data.AsSpan(y * w, w);
            for (var x = 0; x < w; x++)
            {
                var total = 0f;
                for (var k = 0; k < kernel.Length; k++)
                    total += kernel[k] * row[Math.Clamp(x + k - radius, 0, w - 1)];
                temp[y * w + x] = total;
            }
        }

        for (var y = 0; y < h; y++)
        {
            var target = result.Data.AsSpan(y * w, w);
            for (var k = 0; k < kernel.Length; k++)
            {
                var row = temp.AsSpan(Math.Clamp(y + k - radius, 0, h - 1) * w, w);
                var weight = kernel[k];
                for (var x = 0; x < w; x++) target[x] += weight * row[x];
            }
        }
        return result;
    }

    /// <summary>Running-sum box blur; the window shrinks at the borders.</summary>
    private static Plane BoxBlur(Plane source, int radius)
    {
        int w = source.Width, h = source.Height;
        var temp = new float[w * h];
        var result = new Plane(w, h);

        for (var y = 0; y < h; y++)
        {
            var row = source.Data.AsSpan(y * w, w);
            double sum = 0;
            var count = 0;
            for (var x = 0; x < Math.Min(radius, w); x++) { sum += row[x]; count++; }
            for (var x = 0; x < w; x++)
            {
                if (x + radius < w) { sum += row[x + radius]; count++; }
                if (x - radius - 1 >= 0) { sum -= row[x - radius - 1]; count--; }
                temp[y * w + x] = (float)(sum / count);
            }
        }

        var sums = new double[w];
        var rows = 0;
        for (var y = 0; y < Math.Min(radius, h); y++) { AddRow(y, 1); rows++; }
        for (var y = 0; y < h; y++)
        {
            if (y + radius < h) { AddRow(y + radius, 1); rows++; }
            if (y - radius - 1 >= 0) { AddRow(y - radius - 1, -1); rows--; }
            for (var x = 0; x < w; x++) result.Data[y * w + x] = (float)(sums[x] / rows);
        }
        return result;

        void AddRow(int y, int sign)
        {
            var row = temp.AsSpan(y * w, w);
            for (var x = 0; x < w; x++) sums[x] += sign * row[x];
        }
    }

    private static float Lerp(float from, float to, float t) => from + (to - from) * t;

    private static float LogLerp(float from, float to, float t) => from * MathF.Pow(to / from, t);

    private sealed record Channels(Plane Gray, Plane Red, Plane Blue);

    private sealed record Plane(int Width, int Height)
    {
        public float[] Data { get; init; } = new float[Width * Height];
    }
}
