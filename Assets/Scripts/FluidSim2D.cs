using UnityEngine;

[System.Serializable]
public class SimParams
{
    [Min(0.01f)]
    public float InflowSpeed = 5f;

    public SimParams Clone() => (SimParams)MemberwiseClone();
}

public class FluidSim2D
{
    // Powietrze w 20 °C i 101 325 Pa: rho = p / (R T), lepkość dynamiczna ze wzoru Sutherlanda, nu = mi / rho.
    public const float AirDensity = 1.204f;      // kg/m^3
    public const float AirViscosity = 1.506e-5f; // m^2/s (kinematyczna)

    // Strojenie: wartości i ich uzasadnienie w Benchmarks/README.md.
    // internal tylko po to, żeby benchmark kompilowany z tym plikiem mógł je zmieniać.
    internal float Cfl = 1.0f;                  // ile komórek przepływ przy prędkości napływu pokonuje w jednym podkroku
    internal float PressureTolerance = 1e-2f;   // szacowany max błąd ciśnienia, w jednostkach Cp; < 1 krok mapy kolorów (zakres Cp -5..1)
    internal int MaxPressureIterations = 50;    // zwykle 1-3, najwięcej zmierzone 9 (start od zera); limit tylko na wypadek awarii
    internal float Viscosity = AirViscosity;

    // Ostatni podkrok: iteracje solvera ciśnienia. Diagnostyka dla benchmarku.
    internal int LastPressureIterations { get; private set; }

    private const float MaxFrameTime = 0.05f;

    // Multigrid jako preconditioner PCG (MGPCG): McAdams, Sifakis, Teran 2010.
    private const int SmoothingSweeps = 2;
    private const int CoarsestSize = 4;     // poziom rzadszy powstaje, dopóki oba wymiary wnętrza mają >= tyle komórek
    private const int CoarsestSweeps = 50;

    public SimParams Params { get; set; } = new SimParams();

    public int Width { get; private set; }
    public int Height { get; private set; }
    public float CellSize { get; private set; }

    // Dane eksportowane do SimulationController.
    // Prędkości: m/s. Ciśnienie: Pa, względem wlotu.
    public float[] VelocityX { get; private set; }
    public float[] VelocityY { get; private set; }
    public float[] Pressure { get; private set; }

    public bool[,] Solid { get; private set; }

    // Siatka MAC:
    // u - prędkość pozioma na pionowych ścianach komórek, indeks x + y * (Width + 1).
    // v - prędkość pionowa na poziomych ścianach komórek, indeks x + y * Width.
    // Niezmiennik: ściany zablokowane (u/vBlocked) mają zawsze prędkość 0.
    private readonly float[] u;
    private readonly float[] v;
    private readonly float[] uPrevious;
    private readonly float[] vPrevious;

    // Ciśnienie kinematyczne phi = p / rho. Zostaje między podkrokami jako start solvera.
    private readonly float[] phi;

    // Układ A phi = rhs, A = -laplasjan * dx^2 (Neumann na ścianach i przeszkodach, phi = 0 za wylotem).
    private readonly float[] rhs;
    private readonly float[] diag;
    private readonly float[] couplingX; // A między komórką a sąsiadem z prawej (-1 albo 0)
    private readonly float[] couplingY; // A między komórką a sąsiadem z góry (-1 albo 0)
    private readonly float[] residual;
    private readonly float[] search;
    private readonly float[] aux;
    private Level[] levels;

    // Maski liczone raz w SetObstacle. Rzędy y = 0 i y = Height - 1 to ściana tunelu.
    private readonly bool[] fluid;
    private readonly bool[] obstacle;
    private readonly bool[] uBlocked;
    private readonly bool[] vBlocked;

    public FluidSim2D(int width, int height, float cellSize)
    {
        Width = Mathf.Max(3, width);
        Height = Mathf.Max(3, height);
        CellSize = Mathf.Max(0.0001f, cellSize);

        int cellCount = Width * Height;

        VelocityX = new float[cellCount];
        VelocityY = new float[cellCount];
        Pressure = new float[cellCount];
        Solid = new bool[Width, Height];

        u = new float[(Width + 1) * Height];
        v = new float[Width * (Height + 1)];
        uPrevious = new float[u.Length];
        vPrevious = new float[v.Length];

        phi = new float[cellCount];
        rhs = new float[cellCount];
        diag = new float[cellCount];
        couplingX = new float[cellCount];
        couplingY = new float[cellCount];
        residual = new float[cellCount];
        search = new float[cellCount];
        aux = new float[cellCount];

        fluid = new bool[cellCount];
        obstacle = new bool[cellCount];
        uBlocked = new bool[u.Length];
        vBlocked = new bool[v.Length];
        CreateLevels();
        BuildMasks();

        Reset();
    }

    private int CellIndex(int x, int y) => x + y * Width;

    private int UIndex(int x, int y) => x + y * (Width + 1);

    private int VIndex(int x, int y) => x + y * Width;

    private bool IsFluid(int x, int y) =>
        x >= 0 && x < Width && y >= 0 && y < Height && fluid[CellIndex(x, y)];

    // ============================================================
    // PUBLIC API
    // ============================================================

    public void SetObstacle(bool[,] solid)
    {
        if (solid == null ||
            solid.GetLength(0) != Width ||
            solid.GetLength(1) != Height)
        {
            Debug.LogError("FluidSim2D: maska przeszkody ma nieprawidłowy rozmiar.");
            return;
        }

        System.Array.Copy(solid, Solid, solid.Length);

        BuildMasks();
        EnforceSolidFaces();
        ExportCellFields();
    }

    public void Reset()
    {
        System.Array.Clear(u, 0, u.Length);
        System.Array.Clear(v, 0, v.Length);
        System.Array.Clear(phi, 0, phi.Length);

        ApplyBoundary(Mathf.Max(0f, Params.InflowSpeed));
        ExportCellFields();
    }

    public void Step(float frameDt)
    {
        if (frameDt <= 0f)
            return;

        float inflow = Mathf.Max(0.01f, Params.InflowSpeed);

        // Ograniczenie czasu pojedynczej aktualizacji: wolna symulacja płynie wolniej niż czas rzeczywisty.
        float totalDt = Mathf.Min(frameDt, MaxFrameTime);

        // Podkrok z CFL względem napływu: ten sam wynik w jednostkach t U / dx dla każdej prędkości.
        int substeps = Mathf.Max(1, Mathf.CeilToInt(totalDt * inflow / (Cfl * CellSize)));
        float dt = totalDt / substeps;

        for (int i = 0; i < substeps; i++)
            StepInternal(dt, inflow);

        ExportCellFields();
    }

    // Największa |dywergencja| w komórkach płynu, 1/s. Po kroku powinna być bliska zera.
    public float MaxDivergence()
    {
        float max = 0f;
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                if (fluid[CellIndex(x, y)])
                    max = Mathf.Max(max, Mathf.Abs(
                        u[UIndex(x + 1, y)] - u[UIndex(x, y)] +
                        v[VIndex(x, y + 1)] - v[VIndex(x, y)]) / CellSize);
        return max;
    }

    private void StepInternal(float dt, float inflow)
    {
        ApplyBoundary(inflow); // napływ mógł się zmienić między krokami

        AdvectVelocity(dt);
        ApplyBoundary(inflow);

        if (Viscosity > 0f)
        {
            DiffuseVelocity(Viscosity * dt / (CellSize * CellSize));
            ApplyBoundary(inflow);
        }

        // Bez ApplyBoundary po projekcji: kopia u[Width] = u[Width - 1]
        // nadpisałaby skorygowany wylot i ostatnia kolumna miałaby dywergencję != 0.
        Project(dt, inflow);
    }

    // ============================================================
    // WARUNKI BRZEGOWE
    // ============================================================

    // Wlot: zadana prędkość. Wylot: zerowy gradient. Ściany i przeszkody trzyma niezmiennik masek.
    private void ApplyBoundary(float inflow)
    {
        for (int y = 0; y < Height; y++)
        {
            u[UIndex(0, y)] = IsFluid(0, y) ? inflow : 0f;
            u[UIndex(Width, y)] = IsFluid(Width - 1, y) ? u[UIndex(Width - 1, y)] : 0f;
        }
    }

    // Rzędy brzegowe są ścianą, a nie płynem z wymuszonym u = 0:
    // inaczej po projekcji zostaje w nich niezerowa dywergencja.
    private void BuildMasks()
    {
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int i = CellIndex(x, y);
                obstacle[i] = Solid[x, y];
                fluid[i] = !Solid[x, y] && y > 0 && y < Height - 1;
            }

        // Ściana wlotu/wylotu zależy tylko od komórki obok niej.
        for (int y = 0; y < Height; y++)
            for (int x = 0; x <= Width; x++)
                uBlocked[UIndex(x, y)] =
                    !IsFluid(Mathf.Max(x - 1, 0), y) ||
                    !IsFluid(Mathf.Min(x, Width - 1), y);

        for (int y = 0; y <= Height; y++)
            for (int x = 0; x < Width; x++)
                vBlocked[VIndex(x, y)] = !IsFluid(x, y - 1) || !IsFluid(x, y);

        BuildPressureMatrix();
    }

    private void EnforceSolidFaces()
    {
        for (int i = 0; i < u.Length; i++)
            if (uBlocked[i]) u[i] = 0f;

        for (int i = 0; i < v.Length; i++)
            if (vBlocked[i]) v[i] = 0f;
    }

    // ============================================================
    // ADWEKCJA SEMI-LAGRANGIAN
    // ============================================================

    // Ściany x = 0 i x = Width ustawia ApplyBoundary, ściany zablokowane trzymają 0.
    private void AdvectVelocity(float dt)
    {
        System.Array.Copy(u, uPrevious, u.Length);
        System.Array.Copy(v, vPrevious, v.Length);

        int w = Width;
        int h = Height;
        int su = w + 1;
        float cellsPerSpeed = dt / CellSize;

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
                TraceBackward(ref gx, ref gy, vx, vy, cellsPerSpeed);

                u[i] = IsPointSolid(gx, gy) ? uPrevious[i] : SampleU(uPrevious, gx, gy);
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
                TraceBackward(ref gx, ref gy, vx, vy, cellsPerSpeed);

                v[i] = IsPointSolid(gx, gy) ? vPrevious[i] : SampleV(vPrevious, gx, gy);
            }
    }

    // Metoda midpoint: prędkość ze środka drogi poprawia dokładność śledzenia trajektorii.
    private void TraceBackward(ref float gx, ref float gy, float vx, float vy, float cellsPerSpeed)
    {
        float midX = gx - 0.5f * cellsPerSpeed * vx;
        float midY = gy - 0.5f * cellsPerSpeed * vy;

        gx -= cellsPerSpeed * SampleU(uPrevious, midX, midY);
        gy -= cellsPerSpeed * SampleV(vPrevious, midX, midY);

        gx = gx < 0f ? 0f : gx > Width ? Width : gx;
        gy = gy < 0f ? 0f : gy > Height ? Height : gy;
    }

    // gx, gy już przycięte do [0, Width] x [0, Height], więc rzutowanie = floor.
    private bool IsPointSolid(float gx, float gy)
    {
        int x = (int)gx;
        int y = (int)gy;
        if (x == Width) x--;
        if (y == Height) y--;
        return obstacle[x + y * Width];
    }

    // Tylko rzędy płynu (bez ścian, gdzie u = 0): ściana tunelu nie hamuje przepływu (free-slip).
    private float SampleU(float[] field, float gx, float gy) =>
        Bilinear(field, Width + 1, gx, gy - 0.5f, Width, 1f, Height - 2);

    private float SampleV(float[] field, float gx, float gy) =>
        Bilinear(field, Width, gx - 0.5f, gy, Width - 1, 0f, Height);

    // Interpolacja w węzłach x = 0..xMax, y = yMin..yMax (pozostałe przycinane do brzegu).
    private static float Bilinear(float[] field, int stride, float x, float y, int xMax, float yMin, int yMax)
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

    // ============================================================
    // DYFUZJA LEPKOŚCIOWA
    // ============================================================

    // Jedna iteracja Jacobiego układu niejawnego (1 + 4a) u - a * suma(sąsiedzi) = u_poprzednie.
    // Przy lepkości powietrza a ~ 1e-4, więc różnica do rozwiązania dokładnego jest rzędu a^2.
    // Sąsiad na ścianie zablokowanej = 0 (niezmiennik), na wylocie v - zerowy gradient.
    private void DiffuseVelocity(float a)
    {
        System.Array.Copy(u, uPrevious, u.Length);
        System.Array.Copy(v, vPrevious, v.Length);

        int w = Width;
        int h = Height;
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

    // ============================================================
    // PROJEKCJA I RÓWNANIE POISSONA
    // ============================================================

    private void Project(float dt, float inflow)
    {
        BuildDivergenceRhs(dt);

        // Cp = phi / (U^2 / 2), więc tolerancja w phi = tolerancja Cp * U^2 / 2.
        LastPressureIterations = SolvePressure(PressureTolerance * 0.5f * inflow * inflow);

        SubtractPressureGradient(dt);
    }

    // rhs = -dywergencja * dx^2 / dt. Komórki spoza płynu mają 0.
    private void BuildDivergenceRhs(float dt)
    {
        int w = Width;
        int su = w + 1;
        float scale = -CellSize / dt;

        for (int y = 1; y < Height - 1; y++)
            for (int x = 0; x < w; x++)
            {
                int i = x + y * w;
                int iu = x + y * su;
                rhs[i] = fluid[i] ? (u[iu + 1] - u[iu] + v[i + w] - v[i]) * scale : 0f;
            }
    }

    private void SubtractPressureGradient(float dt)
    {
        int w = Width;
        int su = w + 1;
        float scale = dt / CellSize;

        for (int y = 1; y < Height - 1; y++)
        {
            for (int x = 1; x < w; x++)
            {
                int iu = x + y * su;
                if (uBlocked[iu]) continue;

                int i = x + y * w;
                u[iu] -= scale * (phi[i] - phi[i - 1]);
            }

            // Wylot: phi = 0 tuż za ostatnią kolumną.
            int outlet = w + y * su;
            if (!uBlocked[outlet])
                u[outlet] += scale * phi[w - 1 + y * w];
        }

        for (int y = 1; y < Height; y++)
            for (int x = 0; x < w; x++)
            {
                int i = x + y * w;
                if (vBlocked[i]) continue;

                v[i] -= scale * (phi[i] - phi[i - w]);
            }
    }

    // Komórki spoza płynu mają w A same zera, więc pętle idą po całych rzędach wewnętrznych bez rozgałęzień.
    // Rzędy 0 i Height - 1 to ściana: i - Width, i + Width i i +/- 1 zawsze mieszczą się w tablicy.
    private void BuildPressureMatrix()
    {
        int w = Width;

        for (int y = 0; y < Height; y++)
            for (int x = 0; x < w; x++)
            {
                int i = x + y * w;
                bool f = fluid[i];

                couplingX[i] = f && IsFluid(x + 1, y) ? -1f : 0f;
                couplingY[i] = f && IsFluid(x, y + 1) ? -1f : 0f;

                int count = 0;
                if (f)
                {
                    if (IsFluid(x - 1, y)) count++;
                    if (IsFluid(x + 1, y)) count++;
                    if (IsFluid(x, y - 1)) count++;
                    if (IsFluid(x, y + 1)) count++;
                    if (x == w - 1) count++; // wylot: phi = 0
                }
                diag[i] = count;

                if (!f) phi[i] = 0f;
            }

        BuildCoarseLevels();
    }

    // PCG z preconditionerem multigrid (MGPCG), start od phi z poprzedniego podkroku.
    // z = M^-1 r przybliża błąd phi, więc kończy, gdy max |z| <= tolerance (w jednostkach phi).
    // Kryterium na samej reszcie (dywergencji) przepuszcza duży gładki błąd ciśnienia w skali tunelu.
    private int SolvePressure(float tolerance)
    {
        int start = Width;
        int end = (Height - 1) * Width;

        MultiplyA(phi, aux);
        for (int i = start; i < end; i++)
            residual[i] = rhs[i] - aux[i];

        ApplyPreconditioner(residual, aux);
        if (MaxAbs(aux) <= tolerance)
            return 0;

        System.Array.Copy(aux, search, aux.Length);
        double sigma = Dot(aux, residual);

        for (int iteration = 1; iteration <= MaxPressureIterations; iteration++)
        {
            MultiplyA(search, aux);
            double curvature = Dot(aux, search);
            if (!(curvature > 0.0))
                return iteration - 1; // reszta zerowa w precyzji float

            float alpha = (float)(sigma / curvature);
            for (int i = start; i < end; i++)
            {
                phi[i] += alpha * search[i];
                residual[i] -= alpha * aux[i];
            }

            ApplyPreconditioner(residual, aux);
            if (MaxAbs(aux) <= tolerance)
                return iteration;

            double sigmaNew = Dot(aux, residual);
            float beta = (float)(sigmaNew / sigma);
            sigma = sigmaNew;

            for (int i = start; i < end; i++)
                search[i] = aux[i] + beta * search[i];
        }

        return MaxPressureIterations;
    }

    private void MultiplyA(float[] s, float[] result)
    {
        int w = Width;
        int end = (Height - 1) * w;

        for (int i = w; i < end; i++)
            result[i] =
                diag[i] * s[i] +
                couplingX[i] * s[i + 1] +
                couplingX[i - 1] * s[i - 1] +
                couplingY[i] * s[i + w] +
                couplingY[i - w] * s[i - w];
    }

    private float MaxAbs(float[] a)
    {
        float max = 0f;
        int end = (Height - 1) * Width;
        for (int i = Width; i < end; i++)
        {
            float value = a[i];
            if (value > max) max = value;
            else if (-value > max) max = -value;
        }
        return max;
    }

    // ============================================================
    // MULTIGRID (preconditioner)
    // ============================================================

    // Poziom 0 to siatka ciśnienia, każdy kolejny jest 2x rzadszy w obu kierunkach.
    // Pierwszy i ostatni wiersz każdego poziomu są poza płynem, więc i +/- Width zawsze mieści się w tablicy.
    // Komórka poziomu rzadszego jest płynem, gdy którekolwiek z jej dzieci jest płynem.
    private sealed class Level
    {
        public int Width;
        public int Rows;
        public float[] Diag;
        public float[] InverseDiag;
        public float[] CouplingX;
        public float[] CouplingY;
        public float[] X; // poprawka (na poziomie 0 - wynik preconditionera)
        public float[] B; // prawa strona (na poziomie 0 - reszta PCG)
    }

    private void CreateLevels()
    {
        var list = new System.Collections.Generic.List<Level>
        {
            new Level
            {
                Width = Width, Rows = Height,
                Diag = diag, InverseDiag = new float[diag.Length], CouplingX = couplingX, CouplingY = couplingY,
            },
        };

        while (true)
        {
            Level fine = list[list.Count - 1];
            int interiorRows = fine.Rows - 2;
            if (fine.Width < CoarsestSize || interiorRows < CoarsestSize)
                break;

            int width = (fine.Width + 1) / 2;
            int rows = (interiorRows + 1) / 2 + 2;
            int n = width * rows;
            list.Add(new Level
            {
                Width = width,
                Rows = rows,
                Diag = new float[n],
                InverseDiag = new float[n],
                CouplingX = new float[n],
                CouplingY = new float[n],
                X = new float[n],
                B = new float[n],
            });
        }

        levels = list.ToArray();
    }

    // Operator każdego poziomu dyskretyzowany od nowa (Neumann na granicy płynu, phi = 0 za prawą krawędzią).
    private void BuildCoarseLevels()
    {
        for (int l = 0; l < levels.Length; l++)
        {
            Level level = levels[l];
            int w = level.Width;

            if (l > 0)
            {
                Level fine = levels[l - 1];
                var isFluid = level.X; // tymczasowo: 1 = płyn
                System.Array.Clear(isFluid, 0, isFluid.Length);

                for (int row = 1; row < fine.Rows - 1; row++)
                {
                    int parentRow = (((row - 1) >> 1) + 1) * w;
                    for (int x = 0; x < fine.Width; x++)
                        if (fine.Diag[x + row * fine.Width] > 0f)
                            isFluid[parentRow + (x >> 1)] = 1f;
                }

                for (int row = 0; row < level.Rows; row++)
                    for (int x = 0; x < w; x++)
                    {
                        int i = x + row * w;
                        bool f = isFluid[i] > 0f;
                        bool left = x > 0 && isFluid[i - 1] > 0f;
                        bool right = x < w - 1 && isFluid[i + 1] > 0f;
                        bool below = row > 0 && isFluid[i - w] > 0f;
                        bool above = row < level.Rows - 1 && isFluid[i + w] > 0f;

                        level.CouplingX[i] = f && right ? -1f : 0f;
                        level.CouplingY[i] = f && above ? -1f : 0f;
                        level.Diag[i] = !f ? 0f :
                            (left ? 1f : 0f) + (right ? 1f : 0f) + (below ? 1f : 0f) + (above ? 1f : 0f) +
                            (x == w - 1 ? 1f : 0f); // wylot
                    }
            }

            for (int i = 0; i < level.Diag.Length; i++)
                level.InverseDiag[i] = level.Diag[i] > 0f ? 1f / level.Diag[i] : 0f;
        }
    }

    private void ApplyPreconditioner(float[] r, float[] z) => VCycle(0, z, r);

    // V-cykl symetryczny (wygładzanie przed i po w odwrotnej kolejności kolorów), więc nadaje się do PCG.
    // Restrykcja = suma czterech dzieci (operator rzadszy ma krok 2x, więc prawa strona rośnie 4x = suma),
    // przedłużenie = wartość rodzica; restrykcja jest transpozycją przedłużenia.
    private void VCycle(int l, float[] x, float[] b)
    {
        Level level = levels[l];
        System.Array.Clear(x, 0, x.Length);

        if (l == levels.Length - 1)
        {
            for (int k = 0; k < CoarsestSweeps; k++) Smooth(level, x, b, 0);
            for (int k = 0; k < CoarsestSweeps; k++) Smooth(level, x, b, 1);
            return;
        }

        for (int k = 0; k < SmoothingSweeps; k++)
            Smooth(level, x, b, 0);

        Level coarse = levels[l + 1];
        RestrictResidual(level, x, b, coarse);
        VCycle(l + 1, coarse.X, coarse.B);

        int w = level.Width;
        for (int row = 1; row < level.Rows - 1; row++)
        {
            int parentRow = (((row - 1) >> 1) + 1) * coarse.Width;
            int rowStart = row * w;
            for (int x0 = 0; x0 < w; x0++)
                if (level.InverseDiag[rowStart + x0] > 0f)
                    x[rowStart + x0] += coarse.X[parentRow + (x0 >> 1)];
        }

        for (int k = 0; k < SmoothingSweeps; k++)
            Smooth(level, x, b, 1);
    }

    private static void RestrictResidual(Level level, float[] x, float[] b, Level coarse)
    {
        float[] diagonal = level.Diag, cx = level.CouplingX, cy = level.CouplingY, coarseB = coarse.B;
        int w = level.Width;
        System.Array.Clear(coarseB, 0, coarseB.Length);

        for (int row = 1; row < level.Rows - 1; row++)
        {
            int parentRow = (((row - 1) >> 1) + 1) * coarse.Width;
            int rowStart = row * w;
            for (int x0 = 0; x0 < w; x0++)
            {
                int i = rowStart + x0;
                if (diagonal[i] == 0f) continue;

                float r = b[i] - (diagonal[i] * x[i] + cx[i] * x[i + 1] + cx[i - 1] * x[i - 1] + cy[i] * x[i + w] + cy[i - w] * x[i - w]);
                coarseB[parentRow + (x0 >> 1)] += r;
            }
        }
    }

    // Gauss-Seidel czerwono-czarny; firstColor wybiera kolor pierwszego przejścia.
    private static void Smooth(Level level, float[] x, float[] b, int firstColor)
    {
        float[] inverse = level.InverseDiag, cx = level.CouplingX, cy = level.CouplingY;
        int w = level.Width;

        for (int pass = 0; pass < 2; pass++)
        {
            int color = firstColor ^ pass;
            for (int row = 1; row < level.Rows - 1; row++)
            {
                int rowEnd = (row + 1) * w;
                for (int i = row * w + ((row + color) & 1); i < rowEnd; i += 2)
                    x[i] = (b[i] - (cx[i] * x[i + 1] + cx[i - 1] * x[i - 1] + cy[i] * x[i + w] + cy[i - w] * x[i - w])) * inverse[i];
            }
        }
    }

    private double Dot(float[] a, float[] b)
    {
        double sum = 0.0;
        int end = (Height - 1) * Width;
        for (int i = Width; i < end; i++)
            sum += a[i] * b[i];
        return sum;
    }

    // ============================================================
    // EKSPORT
    // ============================================================

    // Ciśnienie fizyczne p = rho * (phi - phi wlotu): p = 0 na wlocie, żeby Cp było liczone od napływu.
    private void ExportCellFields()
    {
        float inletSum = 0f;
        int inletCount = 0;
        for (int y = 0; y < Height; y++)
        {
            int i = CellIndex(0, y);
            if (!fluid[i]) continue;
            inletSum += phi[i];
            inletCount++;
        }
        float inletPhi = inletCount > 0 ? inletSum / inletCount : 0f;

        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int i = CellIndex(x, y);

                if (obstacle[i])
                {
                    VelocityX[i] = 0f;
                    VelocityY[i] = 0f;
                    Pressure[i] = 0f;
                    continue;
                }

                // Średnia prędkości z sąsiednich ścian komórki.
                VelocityX[i] = 0.5f * (u[UIndex(x, y)] + u[UIndex(x + 1, y)]);
                VelocityY[i] = 0.5f * (v[VIndex(x, y)] + v[VIndex(x, y + 1)]);
                Pressure[i] = fluid[i] ? AirDensity * (phi[i] - inletPhi) : 0f;
            }
    }
}
