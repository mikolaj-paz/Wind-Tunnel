using Unity.Burst;

// Adwekcja i dyfuzja prędkości na siatce MAC (indeksy jak w FluidSim2D).
// uPrevious, vPrevious to bufory robocze: na wejściu dowolne, na wyjściu pole sprzed operacji.
[BurstCompile]
internal static unsafe class VelocityTransport
{
    // ============================================================
    // ADWEKCJA SEMI-LAGRANGIAN
    // ============================================================

    // Ściany x = 0 i x = width ustawia ApplyBoundary, ściany zablokowane trzymają 0.
    [BurstCompile(CompileSynchronously = true)]
    public static void Advect(
        float* u, float* v, float* uPrevious, float* vPrevious,
        bool* uBlocked, bool* vBlocked, bool* obstacle,
        int width, int height, float cellSize, float dt)
    {
        Copy(u, uPrevious, (width + 1) * height);
        Copy(v, vPrevious, width * (height + 1));

        int w = width;
        int h = height;
        int su = w + 1;
        float cellsPerSpeed = dt / cellSize;

        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w; x++)
            {
                int i = x + y * su;
                if (uBlocked[i]) continue;

                // Prędkość w samym punkcie ściany: u wprost, v ze średniej czterech sąsiednich ścian.
                int vi = x + y * w;
                float vx = uPrevious[i];
                float vy = 0.25f * (vPrevious[vi - 1] + vPrevious[vi] + vPrevious[vi - 1 + w] + vPrevious[vi + w]);

                float gx = x;
                float gy = y + 0.5f;
                TraceBackward(uPrevious, vPrevious, w, h, ref gx, ref gy, vx, vy, cellsPerSpeed);

                u[i] = IsPointSolid(obstacle, w, h, gx, gy) ? uPrevious[i] : SampleU(uPrevious, w, h, gx, gy);
            }

        for (int y = 1; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = x + y * w;
                if (vBlocked[i]) continue;

                int ui = x + (y - 1) * su;
                float vx = 0.25f * (uPrevious[ui] + uPrevious[ui + 1] + uPrevious[ui + su] + uPrevious[ui + su + 1]);
                float vy = vPrevious[i];

                float gx = x + 0.5f;
                float gy = y;
                TraceBackward(uPrevious, vPrevious, w, h, ref gx, ref gy, vx, vy, cellsPerSpeed);

                v[i] = IsPointSolid(obstacle, w, h, gx, gy) ? vPrevious[i] : SampleV(vPrevious, w, h, gx, gy);
            }
    }

    // Metoda midpoint: prędkość ze środka drogi poprawia dokładność śledzenia trajektorii.
    private static void TraceBackward(
        float* uPrevious, float* vPrevious, int width, int height,
        ref float gx, ref float gy, float vx, float vy, float cellsPerSpeed)
    {
        float midX = gx - 0.5f * cellsPerSpeed * vx;
        float midY = gy - 0.5f * cellsPerSpeed * vy;

        gx -= cellsPerSpeed * SampleU(uPrevious, width, height, midX, midY);
        gy -= cellsPerSpeed * SampleV(vPrevious, width, height, midX, midY);

        gx = gx < 0f ? 0f : gx > width ? width : gx;
        gy = gy < 0f ? 0f : gy > height ? height : gy;
    }

    // gx, gy już przycięte do [0, width] x [0, height], więc rzutowanie = floor.
    private static bool IsPointSolid(bool* obstacle, int width, int height, float gx, float gy)
    {
        int x = (int)gx;
        int y = (int)gy;
        if (x == width) x--;
        if (y == height) y--;
        return obstacle[x + y * width];
    }

    // Tylko rzędy płynu (bez ścian, gdzie u = 0): ściana tunelu nie hamuje przepływu (free-slip).
    private static float SampleU(float* field, int width, int height, float gx, float gy) =>
        Bilinear(field, width + 1, gx, gy - 0.5f, width, 1f, height - 2);

    private static float SampleV(float* field, int width, int height, float gx, float gy) =>
        Bilinear(field, width, gx - 0.5f, gy, width - 1, 0f, height);

    // Interpolacja w węzłach x = 0..xMax, y = yMin..yMax (pozostałe przycinane do brzegu).
    private static float Bilinear(float* field, int stride, float x, float y, int xMax, float yMin, int yMax)
    {
        x = x < 0f ? 0f : x > xMax ? xMax : x;
        y = y < yMin ? yMin : y > yMax ? yMax : y;

        int x0 = (int)x;
        int y0 = (int)y;
        if (x0 == xMax) x0--;
        if (y0 == yMax) y0--;

        float tx = x - x0;
        float ty = y - y0;

        int i = x0 + y0 * stride;
        float a = field[i] + (field[i + 1] - field[i]) * tx;
        float b = field[i + stride] + (field[i + stride + 1] - field[i + stride]) * tx;
        return a + (b - a) * ty;
    }

    private static void Copy(float* from, float* to, int count)
    {
        for (int i = 0; i < count; i++)
            to[i] = from[i];
    }

    // ============================================================
    // DYFUZJA LEPKOŚCIOWA
    // ============================================================

    // Jedna iteracja Jacobiego układu niejawnego (1 + 4a) u - a * suma(sąsiedzi) = u_poprzednie.
    // Przy lepkości powietrza a ~ 1e-4, więc różnica do rozwiązania dokładnego jest rzędu a^2.
    // Sąsiad na ścianie zablokowanej = 0 (niezmiennik), na wylocie v - zerowy gradient.
    [BurstCompile(CompileSynchronously = true)]
    public static void Diffuse(
        float* u, float* v, float* uPrevious, float* vPrevious,
        bool* uBlocked, bool* vBlocked,
        int width, int height, float a)
    {
        Copy(u, uPrevious, (width + 1) * height);
        Copy(v, vPrevious, width * (height + 1));

        int w = width;
        int h = height;
        int su = w + 1;
        float inverse = 1f / (1f + 4f * a);

        for (int y = 1; y < h - 1; y++)
            for (int x = 1; x < w; x++)
            {
                int i = x + y * su;
                if (uBlocked[i]) continue;

                u[i] = (uPrevious[i] + a * (uPrevious[i - 1] + uPrevious[i + 1] + uPrevious[i - su] + uPrevious[i + su])) * inverse;
            }

        for (int y = 1; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int i = x + y * w;
                if (vBlocked[i]) continue;

                float left = x > 0 ? vPrevious[i - 1] : 0f;
                float right = x < w - 1 ? vPrevious[i + 1] : vPrevious[i];
                v[i] = (vPrevious[i] + a * (left + right + vPrevious[i - w] + vPrevious[i + w])) * inverse;
            }
    }
}
