using Unity.Burst;
using UnityEngine;

[BurstCompile]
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

    // Przeszkoda odcina część wlotu od wylotu: Step nic nie robi, dopóki SetObstacle tego nie zmieni.
    public bool Blocked { get; private set; }

    // Siatka MAC:
    // u - prędkość pozioma na pionowych ścianach komórek, indeks x + y * (Width + 1).
    // v - prędkość pionowa na poziomych ścianach komórek, indeks x + y * Width.
    // Niezmiennik: ściany zablokowane (u/vBlocked) mają zawsze prędkość 0.
    private readonly float[] u;
    private readonly float[] v;
    private readonly float[] uPrevious;
    private readonly float[] vPrevious;

    // Ciśnienie (phi) i układ równań. internal dla benchmarku.
    internal readonly PressureSolver Solver;

    // Maski liczone raz w SetObstacle. Rzędy y = 0 i y = Height - 1 to ściana tunelu.
    private readonly bool[] fluid;
    private readonly bool[] obstacle;
    private readonly bool[] uBlocked;
    private readonly bool[] vBlocked;

    // Robocze tablice InletCutOffFromOutlet: SetObstacle leci co klatkę przy przeciąganiu suwaków.
    private readonly bool[] reached;
    private readonly int[] stack; // każda komórka trafia na stos najwyżej raz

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

        Solver = new PressureSolver(Width, Height);

        fluid = new bool[cellCount];
        obstacle = new bool[cellCount];
        uBlocked = new bool[u.Length];
        vBlocked = new bool[v.Length];
        reached = new bool[cellCount];
        stack = new int[cellCount];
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
        System.Array.Clear(Solver.Phi, 0, Solver.Phi.Length);

        ApplyBoundary(Mathf.Max(0f, Params.InflowSpeed));
        ExportCellFields();
    }

    public void Step(float frameDt)
    {
        if (frameDt <= 0f || Blocked)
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

    // Etapy kroku: internal, żeby benchmark mógł mierzyć je osobno.
    internal unsafe void AdvectVelocity(float dt)
    {
        fixed (float* pu = u, pv = v, pup = uPrevious, pvp = vPrevious)
        fixed (bool* ub = uBlocked, vb = vBlocked, ob = obstacle)
            VelocityTransport.Advect(pu, pv, pup, pvp, ub, vb, ob, Width, Height, CellSize, dt);
    }

    internal unsafe void DiffuseVelocity(float a)
    {
        fixed (float* pu = u, pv = v, pup = uPrevious, pvp = vPrevious)
        fixed (bool* ub = uBlocked, vb = vBlocked)
            VelocityTransport.Diffuse(pu, pv, pup, pvp, ub, vb, Width, Height, a);
    }

    // ============================================================
    // WARUNKI BRZEGOWE
    // ============================================================

    // Wlot: zadana prędkość. Wylot: zerowy gradient. Ściany i przeszkody trzyma niezmiennik masek.
    internal void ApplyBoundary(float inflow)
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

        Solver.Build(fluid);
        Blocked = InletCutOffFromOutlet();
    }

    // Płyn z napływem, ale bez drogi do wylotu (jedyne miejsce z phi = 0), daje równanie ciśnienia bez rozwiązania:
    // PCG się rozbiega, prędkości rosną do NaN, a NaN przechodzi przez przycinanie w adwekcji i daje indeks poza tablicą.
    // Sprawdzana każda komórka wlotu osobno: kieszeń otwarta tylko na wlot wybucha tak samo jak zatkany tunel.
    private bool InletCutOffFromOutlet()
    {
        System.Array.Clear(reached, 0, reached.Length);
        int top = 0;

        void Visit(int x, int y)
        {
            if (!IsFluid(x, y)) return;
            int i = CellIndex(x, y);
            if (reached[i]) return;
            reached[i] = true;
            stack[top++] = i;
        }

        for (int y = 0; y < Height; y++)
            Visit(Width - 1, y);

        while (top > 0)
        {
            int i = stack[--top];
            int x = i % Width, y = i / Width;
            Visit(x - 1, y);
            Visit(x + 1, y);
            Visit(x, y - 1);
            Visit(x, y + 1);
        }

        for (int y = 0; y < Height; y++)
            if (IsFluid(0, y) && !reached[CellIndex(0, y)])
                return true;
        return false;
    }

    private void EnforceSolidFaces()
    {
        for (int i = 0; i < u.Length; i++)
            if (uBlocked[i]) u[i] = 0f;

        for (int i = 0; i < v.Length; i++)
            if (vBlocked[i]) v[i] = 0f;
    }

    // ============================================================
    // PROJEKCJA
    // ============================================================

    private void Project(float dt, float inflow)
    {
        BuildDivergenceRhs(dt);

        // Cp = phi / (U^2 / 2), więc tolerancja w phi = tolerancja Cp * U^2 / 2.
        LastPressureIterations = Solver.Solve(PressureTolerance * 0.5f * inflow * inflow, MaxPressureIterations);

        SubtractPressureGradient(dt);
    }

    // rhs = -dywergencja * dx^2 / dt. Komórki spoza płynu mają 0.
    internal unsafe void BuildDivergenceRhs(float dt)
    {
        fixed (float* rhs = Solver.Rhs, pu = u, pv = v)
        fixed (bool* f = fluid)
            BuildDivergenceRhs(rhs, pu, pv, f, Width, Height, CellSize, dt);
    }

    [BurstCompile(CompileSynchronously = true)]
    private static unsafe void BuildDivergenceRhs(float* rhs, float* u, float* v, bool* fluid, int w, int height, float cellSize, float dt)
    {
        int su = w + 1;
        float scale = -cellSize / dt;

        for (int y = 1; y < height - 1; y++)
            for (int x = 0; x < w; x++)
            {
                int i = x + y * w;
                int iu = x + y * su;
                rhs[i] = fluid[i] ? (u[iu + 1] - u[iu] + v[i + w] - v[i]) * scale : 0f;
            }
    }

    internal unsafe void SubtractPressureGradient(float dt)
    {
        fixed (float* pu = u, pv = v, phi = Solver.Phi)
        fixed (bool* ub = uBlocked, vb = vBlocked)
            SubtractPressureGradient(pu, pv, phi, ub, vb, Width, Height, CellSize, dt);
    }

    [BurstCompile(CompileSynchronously = true)]
    private static unsafe void SubtractPressureGradient(
        float* u, float* v, float* phi, bool* uBlocked, bool* vBlocked, int w, int height, float cellSize, float dt)
    {
        int su = w + 1;
        float scale = dt / cellSize;

        for (int y = 1; y < height - 1; y++)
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

        for (int y = 1; y < height; y++)
            for (int x = 0; x < w; x++)
            {
                int i = x + y * w;
                if (vBlocked[i]) continue;

                v[i] -= scale * (phi[i] - phi[i - w]);
            }
    }

    // ============================================================
    // EKSPORT
    // ============================================================

    // Ciśnienie fizyczne p = rho * (phi - phi wlotu): p = 0 na wlocie, żeby Cp było liczone od napływu.
    internal void ExportCellFields()
    {
        float[] phi = Solver.Phi;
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
