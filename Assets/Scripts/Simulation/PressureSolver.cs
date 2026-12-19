using Unity.Burst;

// Układ A phi = rhs, A = -laplasjan * dx^2 (Neumann na ścianach i przeszkodach, phi = 0 za wylotem).
[BurstCompile]
internal sealed unsafe class PressureSolver
{
    private readonly int width;
    private readonly int height;

    // Ciśnienie kinematyczne phi = p / rho. Zostaje między podkrokami jako start solvera.
    internal readonly float[] Phi;
    internal readonly float[] Rhs;
    internal readonly float[] Diag;
    internal readonly float[] CouplingX; // A między komórką a sąsiadem z prawej (-1 albo 0)
    internal readonly float[] CouplingY; // A między komórką a sąsiadem z góry (-1 albo 0)
    internal readonly float[] Aux;       // po Solve: z = M^-1 r z ostatniej iteracji
    private readonly float[] residual;
    private readonly float[] search;
    private readonly Multigrid multigrid;

    public PressureSolver(int width, int height)
    {
        this.width = width;
        this.height = height;

        int cellCount = width * height;
        Phi = new float[cellCount];
        Rhs = new float[cellCount];
        Diag = new float[cellCount];
        CouplingX = new float[cellCount];
        CouplingY = new float[cellCount];
        residual = new float[cellCount];
        search = new float[cellCount];
        Aux = new float[cellCount];

        multigrid = new Multigrid(width, height, Diag, CouplingX, CouplingY);
    }

    private bool IsFluid(bool[] fluid, int x, int y) =>
        x >= 0 && x < width && y >= 0 && y < height && fluid[x + y * width];

    // Komórki spoza płynu mają w A same zera, więc pętle idą po całych rzędach wewnętrznych bez rozgałęzień.
    // Rzędy 0 i height - 1 to ściana: i - width, i + width i i +/- 1 zawsze mieszczą się w tablicy.
    public void Build(bool[] fluid)
    {
        int w = width;

        for (int y = 0; y < height; y++)
            for (int x = 0; x < w; x++)
            {
                int i = x + y * w;
                bool f = fluid[i];

                CouplingX[i] = f && IsFluid(fluid, x + 1, y) ? -1f : 0f;
                CouplingY[i] = f && IsFluid(fluid, x, y + 1) ? -1f : 0f;

                int count = 0;
                if (f)
                {
                    if (IsFluid(fluid, x - 1, y)) count++;
                    if (IsFluid(fluid, x + 1, y)) count++;
                    if (IsFluid(fluid, x, y - 1)) count++;
                    if (IsFluid(fluid, x, y + 1)) count++;
                    if (x == w - 1) count++; // wylot: phi = 0
                }
                Diag[i] = count;

                if (!f) Phi[i] = 0f;
            }

        multigrid.Build();
    }

    // PCG z preconditionerem multigrid (MGPCG), start od phi z poprzedniego podkroku.
    // z = M^-1 r przybliża błąd phi, więc kończy, gdy max |z| <= tolerance (w jednostkach phi).
    // Kryterium na samej reszcie (dywergencji) przepuszcza duży gładki błąd ciśnienia w skali tunelu.
    // Zwraca liczbę iteracji.
    public int Solve(float tolerance, int maxIterations)
    {
        int start = width;
        int end = (height - 1) * width;

        fixed (float* phi = Phi, rhs = Rhs, aux = Aux, r = residual, s = search, diag = Diag, cx = CouplingX, cy = CouplingY)
        {
            MultiplyA(diag, cx, cy, width, height, phi, aux);
            Subtract(rhs, aux, r, start, end);

            multigrid.Apply(residual, Aux);
            if (MaxAbs(aux, width, height) <= tolerance)
                return 0;

            System.Array.Copy(Aux, search, Aux.Length);
            double sigma = Dot(aux, r, width, height);

            for (int iteration = 1; iteration <= maxIterations; iteration++)
            {
                MultiplyA(diag, cx, cy, width, height, s, aux);
                double curvature = Dot(aux, s, width, height);
                if (!(curvature > 0.0))
                    return iteration - 1; // reszta zerowa w precyzji float

                float alpha = (float)(sigma / curvature);
                UpdateSolution(phi, r, s, aux, alpha, start, end);

                multigrid.Apply(residual, Aux);
                if (MaxAbs(aux, width, height) <= tolerance)
                    return iteration;

                double sigmaNew = Dot(aux, r, width, height);
                float beta = (float)(sigmaNew / sigma);
                sigma = sigmaNew;

                UpdateSearch(s, aux, beta, start, end);
            }
        }

        return maxIterations;
    }

    [BurstCompile(CompileSynchronously = true)]
    private static void Subtract(float* a, float* b, float* result, int start, int end)
    {
        for (int i = start; i < end; i++)
            result[i] = a[i] - b[i];
    }

    [BurstCompile(CompileSynchronously = true)]
    private static void UpdateSolution(float* phi, float* r, float* s, float* As, float alpha, int start, int end)
    {
        for (int i = start; i < end; i++)
        {
            phi[i] += alpha * s[i];
            r[i] -= alpha * As[i];
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    private static void UpdateSearch(float* s, float* z, float beta, int start, int end)
    {
        for (int i = start; i < end; i++)
            s[i] = z[i] + beta * s[i];
    }

    [BurstCompile(CompileSynchronously = true)]
    private static void MultiplyA(float* diag, float* couplingX, float* couplingY, int width, int height, float* s, float* result)
    {
        int w = width;
        int end = (height - 1) * w;

        for (int i = w; i < end; i++)
            result[i] =
                diag[i] * s[i] +
                couplingX[i] * s[i + 1] +
                couplingX[i - 1] * s[i - 1] +
                couplingY[i] * s[i + w] +
                couplingY[i - w] * s[i - w];
    }

    [BurstCompile(CompileSynchronously = true)]
    private static float MaxAbs(float* a, int width, int height)
    {
        float max = 0f;
        int end = (height - 1) * width;
        for (int i = width; i < end; i++)
        {
            float value = a[i];
            if (value > max) max = value;
            else if (-value > max) max = -value;
        }
        return max;
    }

    [BurstCompile(CompileSynchronously = true)]
    private static double Dot(float* a, float* b, int width, int height)
    {
        double sum = 0.0;
        int end = (height - 1) * width;
        for (int i = width; i < end; i++)
            sum += a[i] * b[i];
        return sum;
    }
}
