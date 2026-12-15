namespace ColoringStudio.Services;

/// <summary>
/// Turns broken edge lines into closed shapes. The picture is flooded from its open areas (a watershed),
/// so areas meet along the edges and straight across any breaks in them. Neighbours whose shared border
/// has little edge under it are then merged, and the borders that remain always form closed outlines.
/// </summary>
internal static class RegionBuilder
{
    private const int Levels = 256;

    /// <param name="edge">Edge strength per pixel; may be negative.</param>
    /// <param name="lines">Pixels already accepted as lines.</param>
    /// <param name="strong">Edge strength that counts as full evidence for a border.</param>
    /// <param name="gap">Openings up to about twice this many pixels are bridged.</param>
    /// <param name="minArea">Shapes below this size need proportionally stronger borders to survive.</param>
    /// <param name="minEvidence">0-1: how much of a border must be backed by an edge.</param>
    /// <returns>The border pixels of the final shapes.</returns>
    public static bool[] FindBorders(
        float[] edge, bool[] lines, int w, int h, float strong, int gap, int minArea, float minEvidence)
    {
        var evidence = new float[edge.Length];
        for (var i = 0; i < edge.Length; i++) evidence[i] = Math.Clamp(edge[i] / strong, 0, 1);

        var labels = PlaceSeeds(evidence, lines, w, h, gap, out var count);
        if (count < 2) return new bool[edge.Length];

        Flood(labels, evidence, w, h);
        Merge(labels, evidence, w, h, count, minArea, minEvidence);
        for (var pass = 0; pass < 4; pass++) labels = SmoothBorders(labels, w, h);

        var borders = new bool[edge.Length];
        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            // Both sides are marked, which gives borders the same weight as the edge lines.
            var i = y * w + x;
            foreach (var n in new Neighbours(i, w, h)) borders[i] |= labels[i] != labels[n];
        }
        return borders;
    }

    /// <summary>Labels (from 1) the open areas that stay separate when every line is widened by the gap.</summary>
    private static int[] PlaceSeeds(float[] evidence, bool[] lines, int w, int h, int gap, out int count)
    {
        var labels = new int[lines.Length];
        var queue = new int[lines.Length];
        var distance = DistanceToLines(lines, w, h, gap + 1, queue);
        var next = 0;

        for (var i = 0; i < labels.Length; i++)
            if (labels[i] == 0 && IsOpen(i)) Label(i, ++next, IsOpen);

        // Pockets too narrow for that still deserve a seed of their own.
        var reached = new bool[lines.Length];
        for (var i = 0; i < labels.Length; i++)
        {
            if (reached[i] || lines[i]) continue;
            int head = 0, tail = 0;
            var seeded = false;
            reached[i] = true;
            queue[tail++] = i;
            while (head < tail)
            {
                var p = queue[head++];
                seeded |= labels[p] != 0;
                foreach (var n in new Neighbours(p, w, h))
                    if (!reached[n] && !lines[n]) { reached[n] = true; queue[tail++] = n; }
            }
            if (seeded) continue;
            next++;
            for (var k = 0; k < tail; k++) labels[queue[k]] = next;
        }
        count = next;
        return labels;

        bool IsOpen(int i) => distance[i] > gap && evidence[i] < 0.1f;

        void Label(int start, int label, Func<int, bool> allowed)
        {
            int head = 0, tail = 0;
            labels[start] = label;
            queue[tail++] = start;
            while (head < tail)
                foreach (var n in new Neighbours(queue[head++], w, h))
                    if (labels[n] == 0 && allowed(n)) { labels[n] = label; queue[tail++] = n; }
        }
    }

    private static int[] DistanceToLines(bool[] lines, int w, int h, int limit, int[] queue)
    {
        var distance = new int[lines.Length];
        Array.Fill(distance, int.MaxValue);
        int head = 0, tail = 0;
        for (var i = 0; i < lines.Length; i++)
            if (lines[i]) { distance[i] = 0; queue[tail++] = i; }
        while (head < tail)
        {
            var i = queue[head++];
            if (distance[i] >= limit) break;
            foreach (var n in new Neighbours(i, w, h))
                if (distance[n] == int.MaxValue) { distance[n] = distance[i] + 1; queue[tail++] = n; }
        }
        return distance;
    }

    /// <summary>Grows all seeds at once, weakest edges first, until every pixel belongs to an area.</summary>
    private static void Flood(int[] labels, float[] evidence, int w, int h)
    {
        var buckets = new Queue<int>[Levels];
        for (var i = 0; i < Levels; i++) buckets[i] = new Queue<int>();
        for (var i = 0; i < labels.Length; i++)
        {
            if (labels[i] == 0) continue;
            foreach (var n in new Neighbours(i, w, h))
                if (labels[n] == 0) { buckets[0].Enqueue(i); break; }
        }

        for (var level = 0; level < Levels; level++)
            while (buckets[level].TryDequeue(out var i))
                foreach (var n in new Neighbours(i, w, h))
                {
                    if (labels[n] != 0) continue;
                    labels[n] = labels[i];
                    buckets[Math.Max(level, (int)(MathF.Sqrt(evidence[n]) * (Levels - 1)))].Enqueue(n);
                }
    }

    private static void Merge(int[] labels, float[] evidence, int w, int h, int count, int minArea, float minEvidence)
    {
        var area = new int[count + 1];
        var parent = new int[count + 1];
        var borders = new Dictionary<int, (double Sum, int Length)>[count + 1];
        for (var i = 0; i <= count; i++) { parent[i] = i; borders[i] = []; }

        for (var y = 0; y < h; y++)
        for (var x = 0; x < w; x++)
        {
            var i = y * w + x;
            area[labels[i]]++;
            if (x < w - 1) Touch(i, i + 1);
            if (y < h - 1) Touch(i, i + w);
        }

        var queue = new PriorityQueue<(int A, int B, double Score), double>();
        for (var a = 1; a <= count; a++)
            foreach (var b in borders[a].Keys)
                if (a < b) Consider(a, b);

        while (queue.TryDequeue(out var pair, out _))
        {
            var (a, b, score) = pair;
            // Skip entries that an earlier merge made out of date; a current one was queued then.
            if (parent[a] != a || parent[b] != b || !borders[a].ContainsKey(b) || Score(a, b) != score) continue;

            if (borders[a].Count < borders[b].Count) (a, b) = (b, a);
            parent[b] = a;
            area[a] += area[b];
            borders[a].Remove(b);
            foreach (var (other, border) in borders[b])
            {
                if (other == a) continue;
                borders[other].Remove(b);
                var known = borders[a].GetValueOrDefault(other);
                borders[a][other] = borders[other][a] = (known.Sum + border.Sum, known.Length + border.Length);
            }
            borders[b].Clear();
            foreach (var other in borders[a].Keys) Consider(a, other);
        }

        for (var i = 0; i < labels.Length; i++) labels[i] = Root(labels[i]);

        void Touch(int i, int n)
        {
            int a = labels[i], b = labels[n];
            if (a == b) return;
            var strength = MathF.Max(evidence[i], evidence[n]);
            var known = borders[a].GetValueOrDefault(b);
            borders[a][b] = borders[b][a] = (known.Sum + strength, known.Length + 1);
        }

        double Score(int a, int b)
        {
            var (sum, length) = borders[a][b];
            return sum / length * Math.Min(1, (double)Math.Min(area[a], area[b]) / minArea);
        }

        void Consider(int a, int b)
        {
            var score = Score(a, b);
            if (score < minEvidence) queue.Enqueue((a, b, score), score);
        }

        int Root(int i)
        {
            while (parent[i] != i) i = parent[i] = parent[parent[i]];
            return i;
        }
    }

    /// <summary>Gives each border pixel the most common label around it, which straightens jagged borders.</summary>
    private static int[] SmoothBorders(int[] labels, int w, int h)
    {
        const int reach = 3;
        var result = (int[])labels.Clone();
        Parallel.For(reach, h - reach, y =>
        {
            Span<int> seen = stackalloc int[(2 * reach + 1) * (2 * reach + 1)];
            for (var x = reach; x < w - reach; x++)
            {
                var i = y * w + x;
                if (labels[i] == labels[i - 1] && labels[i] == labels[i + 1]
                    && labels[i] == labels[i - w] && labels[i] == labels[i + w]) continue;

                var n = 0;
                for (var dy = -reach; dy <= reach; dy++)
                for (var dx = -reach; dx <= reach; dx++)
                    seen[n++] = labels[i + dy * w + dx];
                seen.Sort();

                int best = labels[i], bestCount = 0;
                for (int k = 0, run = 0; k < n; k++)
                {
                    run = k > 0 && seen[k] == seen[k - 1] ? run + 1 : 1;
                    if (run > bestCount) (best, bestCount) = (seen[k], run);
                }
                result[i] = best;
            }
        });
        return result;
    }

    /// <summary>Allocation-free enumeration of the up to four pixels beside one.</summary>
    private struct Neighbours(int index, int w, int h)
    {
        private readonly int _x = index % w;
        private int _step = -1;

        public int Current { get; private set; }

        public readonly Neighbours GetEnumerator() => this;

        public bool MoveNext()
        {
            while (++_step < 4)
            {
                switch (_step)
                {
                    case 0 when _x > 0: Current = index - 1; return true;
                    case 1 when _x < w - 1: Current = index + 1; return true;
                    case 2 when index >= w: Current = index - w; return true;
                    case 3 when index < w * (h - 1): Current = index + w; return true;
                }
            }
            return false;
        }
    }
}
