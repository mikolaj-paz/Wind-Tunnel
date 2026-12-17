
using UnityEngine;

[System.Serializable]
public class SimParams
{
    [Min(0.01f)]
    public float InflowSpeed = 5f;

    [Min(0.001f)]
    public float Density = 1f;

    [Min(0f)]
    public float Viscosity = 0.0005f;

    [Min(20)]
    public int PressureIterations = 30;

    public SimParams Clone() => (SimParams)MemberwiseClone();
}

public class FluidSim2D
{
    public SimParams Params { get; set; } = new SimParams();

    public int Width { get; private set; }
    public int Height { get; private set; }
    public float CellSize { get; private set; }

    // Dane eksportowane do SimulationController.
    // Prędkości: m/s. Ciśnienie: Pa.
    public float[] VelocityX { get; private set; }
    public float[] VelocityY { get; private set; }
    public float[] Pressure { get; private set; }

    public bool[,] Solid { get; private set; }

    // Siatka MAC:
    // U - prędkość pozioma na pionowych ścianach komórek.
    // V - prędkość pionowa na poziomych ścianach komórek.
    private float[] u;
    private float[] v;

    private float[] uPrevious;
    private float[] vPrevious;

    private float[] uTemp;
    private float[] vTemp;

    // Ciśnienie kinematyczne phi = p / rho.
    private float[] phi;

    private float[] divergence;

    // Maski liczone raz w SetObstacle. Rzędy y=0 i y=Height-1 to ściana tunelu.
    private bool[] fluid;
    private bool[] uBlocked;
    private bool[] vBlocked;

    private const float SorOmega = 1.8f;

    private const float MaxSubstep = 0.01f;
    private const float MaxFrameTime = 0.05f;

    private const int DiffusionIterations = 30;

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

        uTemp = new float[u.Length];
        vTemp = new float[v.Length];

        phi = new float[cellCount];

        divergence = new float[cellCount];

        fluid = new bool[cellCount];
        uBlocked = new bool[u.Length];
        vBlocked = new bool[v.Length];
        BuildMasks();

        Reset();
    }

    private int CellIndex(int x, int y)
    {
        return x + y * Width;
    }

    private int UIndex(int x, int y)
    {
        return x + y * (Width + 1);
    }

    private int VIndex(int x, int y)
    {
        return x + y * Width;
    }

    private bool IsFluid(int x, int y)
    {
        return x >= 0 &&
               x < Width &&
               y >= 0 &&
               y < Height &&
               fluid[CellIndex(x, y)];
    }

    // ============================================================
    // PUBLIC API
    // ============================================================

    public void SetObstacle(bool[,] solid)
    {
        if (solid == null ||
            solid.GetLength(0) != Width ||
            solid.GetLength(1) != Height)
        {
            Debug.LogError(
                "FluidSim2D: maska przeszkody ma nieprawidłowy rozmiar.");
            return;
        }

        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                Solid[x, y] = solid[x, y];
            }
        }

        BuildMasks();
        EnforceSolidFaces();
        ExportCellFields();
    }

    public void Reset()
    {
        System.Array.Clear(u, 0, u.Length);
        System.Array.Clear(v, 0, v.Length);

        System.Array.Clear(uPrevious, 0, uPrevious.Length);
        System.Array.Clear(vPrevious, 0, vPrevious.Length);

        System.Array.Clear(uTemp, 0, uTemp.Length);
        System.Array.Clear(vTemp, 0, vTemp.Length);

        System.Array.Clear(phi, 0, phi.Length);
        System.Array.Clear(divergence, 0, divergence.Length);

        System.Array.Clear(VelocityX, 0, VelocityX.Length);
        System.Array.Clear(VelocityY, 0, VelocityY.Length);
        System.Array.Clear(Pressure, 0, Pressure.Length);

        ApplyBoundary();
        ExportCellFields();
    }

    public void Step(float frameDt)
    {
        if (frameDt <= 0f)
            return;

        // Podkrok: powietrze przechodzi najwyżej ~1 komórkę (CFL ≈ 1 względem napływu).
        // Większy skok wciąga do przepływu prędkość ścian i przeskakuje przeszkody.
        float maxSubstep = Mathf.Min(
            MaxSubstep,
            CellSize / Mathf.Max(0.01f, Params.InflowSpeed));

        // Ograniczenie czasu pojedynczej aktualizacji.
        float totalDt = Mathf.Min(frameDt, MaxFrameTime);

        int substeps = Mathf.Max(
            1,
            Mathf.CeilToInt(totalDt / maxSubstep));

        float dt = totalDt / substeps;

        for (int i = 0; i < substeps; i++)
        {
            StepInternal(dt);
        }

        ExportCellFields();
    }

    private void StepInternal(float dt)
    {
        float inflow = Mathf.Max(0f, Params.InflowSpeed);
        float viscosity = Mathf.Max(0f, Params.Viscosity);
        float density = Mathf.Max(0.0001f, Params.Density);

        ApplyBoundary(inflow);

        // 1. Adwekcja.
        AdvectVelocity(dt);

        ApplyBoundary(inflow);

        // 2. Dyfuzja lepkościowa.
        if (viscosity > 0f)
        {
            DiffuseVelocity(dt, viscosity, inflow);

            ApplyBoundary(inflow);
        }

        // 3. Projekcja ciśnienia. Bez ApplyBoundary po niej:
        // nadpisanie wylotu u[Width] zepsułoby zerową dywergencję ostatniej kolumny.
        Project(dt, density, inflow);
    }

    // ============================================================
    // WARUNKI BRZEGOWE
    // ============================================================

    private void ApplyBoundary(float inflow = -1f)
    {
        if (inflow < 0f)
            inflow = Mathf.Max(0f, Params.InflowSpeed);

        // Wlot.
        for (int y = 0; y < Height; y++)
        {
            u[UIndex(0, y)] =
                IsFluid(0, y) ? inflow : 0f;
        }

        // Wylot: zerowy gradient prędkości.
        for (int y = 0; y < Height; y++)
        {
            u[UIndex(Width, y)] =
                IsFluid(Width - 1, y)
                    ? u[UIndex(Width - 1, y)]
                    : 0f;
        }

        // Ściany tunelu i przeszkody (z masek).
        EnforceSolidFaces();
    }

    // Rzędy brzegowe są ścianą, a nie płynem z wymuszonym u=0:
    // inaczej po projekcji zostaje w nich niezerowa dywergencja.
    private void BuildMasks()
    {
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
                fluid[CellIndex(x, y)] = !Solid[x, y] && y > 0 && y < Height - 1;

        // Ściana wlotu/wylotu zależy tylko od komórki obok niej.
        for (int y = 0; y < Height; y++)
            for (int x = 0; x <= Width; x++)
                uBlocked[UIndex(x, y)] =
                    !IsFluid(Mathf.Max(x - 1, 0), y) ||
                    !IsFluid(Mathf.Min(x, Width - 1), y);

        for (int y = 0; y <= Height; y++)
            for (int x = 0; x < Width; x++)
                vBlocked[VIndex(x, y)] =
                    !IsFluid(x, y - 1) ||
                    !IsFluid(x, y);
    }

    // Wywołujący sprawdzają zakres sami.
    private bool IsUBlocked(int x, int y) => uBlocked[UIndex(x, y)];

    private bool IsVBlocked(int x, int y) => vBlocked[VIndex(x, y)];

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

    private void AdvectVelocity(float dt)
    {
        System.Array.Copy(u, uPrevious, u.Length);
        System.Array.Copy(v, vPrevious, v.Length);

        // Adwekcja U.
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x <= Width; x++)
            {
                int index = UIndex(x, y);

                if (IsUBlocked(x, y))
                {
                    uTemp[index] = 0f;
                    continue;
                }

                float gx = x;
                float gy = y + 0.5f;

                TraceBackward(ref gx, ref gy, dt);

                if (IsPointSolid(gx, gy))
                {
                    uTemp[index] = uPrevious[index];
                }
                else
                {
                    uTemp[index] = SampleU(uPrevious, gx, gy);
                }
            }
        }

        // Adwekcja V.
        for (int y = 0; y <= Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int index = VIndex(x, y);

                if (IsVBlocked(x, y))
                {
                    vTemp[index] = 0f;
                    continue;
                }

                float gx = x + 0.5f;
                float gy = y;

                TraceBackward(ref gx, ref gy, dt);

                if (IsPointSolid(gx, gy))
                {
                    vTemp[index] = vPrevious[index];
                }
                else
                {
                    vTemp[index] = SampleV(vPrevious, gx, gy);
                }
            }
        }

        System.Array.Copy(uTemp, u, u.Length);
        System.Array.Copy(vTemp, v, v.Length);
    }

    private void TraceBackward(ref float gx, ref float gy, float dt)
    {
        float vx = SampleU(uPrevious, gx, gy);
        float vy = SampleV(vPrevious, gx, gy);

        // Metoda midpoint poprawia dokładność śledzenia trajektorii.
        float midX = gx - 0.5f * dt * vx / CellSize;
        float midY = gy - 0.5f * dt * vy / CellSize;

        float midVx = SampleU(uPrevious, midX, midY);
        float midVy = SampleV(vPrevious, midX, midY);

        gx -= dt * midVx / CellSize;
        gy -= dt * midVy / CellSize;

        gx = Mathf.Clamp(gx, 0f, Width);
        gy = Mathf.Clamp(gy, 0f, Height);
    }

    private bool IsPointSolid(float gx, float gy)
    {
        int x = Mathf.Clamp(Mathf.FloorToInt(gx), 0, Width - 1);
        int y = Mathf.Clamp(Mathf.FloorToInt(gy), 0, Height - 1);

        return Solid[x, y];
    }

    private float SampleU(float[] field, float gx, float gy)
    {
        return BilinearU(field, gx, gy - 0.5f);
    }

    private float SampleV(float[] field, float gx, float gy)
    {
        return BilinearV(field, gx - 0.5f, gy);
    }

    private float BilinearU(float[] field, float x, float y)
    {
        x = Mathf.Clamp(x, 0f, Width);
        // Tylko rzędy płynu (bez ścian, gdzie u = 0): ściana tunelu nie hamuje przepływu (free-slip).
        y = Mathf.Clamp(y, 1f, Height - 2f);

        int x0 = Mathf.Clamp(Mathf.FloorToInt(x), 0, Width);
        int y0 = Mathf.Clamp(Mathf.FloorToInt(y), 0, Height - 1);

        int x1 = Mathf.Min(x0 + 1, Width);
        int y1 = Mathf.Min(y0 + 1, Height - 1);

        float tx = x - x0;
        float ty = y - y0;

        float a = Mathf.Lerp(
            field[UIndex(x0, y0)],
            field[UIndex(x1, y0)],
            tx);

        float b = Mathf.Lerp(
            field[UIndex(x0, y1)],
            field[UIndex(x1, y1)],
            tx);

        return Mathf.Lerp(a, b, ty);
    }

    private float BilinearV(float[] field, float x, float y)
    {
        x = Mathf.Clamp(x, 0f, Width - 1f);
        y = Mathf.Clamp(y, 0f, Height);

        int x0 = Mathf.Clamp(Mathf.FloorToInt(x), 0, Width - 1);
        int y0 = Mathf.Clamp(Mathf.FloorToInt(y), 0, Height);

        int x1 = Mathf.Min(x0 + 1, Width - 1);
        int y1 = Mathf.Min(y0 + 1, Height);

        float tx = x - x0;
        float ty = y - y0;

        float a = Mathf.Lerp(
            field[VIndex(x0, y0)],
            field[VIndex(x1, y0)],
            tx);

        float b = Mathf.Lerp(
            field[VIndex(x0, y1)],
            field[VIndex(x1, y1)],
            tx);

        return Mathf.Lerp(a, b, ty);
    }

    // ============================================================
    // DYFUZJA LEPKOŚCIOWA
    // ============================================================

    private void DiffuseVelocity(
        float dt,
        float viscosity,
        float inflow)
    {
        float a = viscosity * dt / (CellSize * CellSize);

        if (a <= 0f)
            return;

        System.Array.Copy(u, uPrevious, u.Length);
        System.Array.Copy(v, vPrevious, v.Length);

        float denominator = 1f + 4f * a;

        // U: rozwiązanie równania Helmholtza.
        for (int iteration = 0;
             iteration < DiffusionIterations;
             iteration++)
        {
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x <= Width; x++)
                {
                    int i = UIndex(x, y);

                    if (IsUBlocked(x, y) ||
                        x == 0 ||
                        x == Width)
                    {
                        uTemp[i] = 0f;
                        continue;
                    }

                    float sum =
                        uPrevious[i] +
                        a * GetUNeighbor(x - 1, y) +
                        a * GetUNeighbor(x + 1, y) +
                        a * GetUNeighbor(x, y - 1) +
                        a * GetUNeighbor(x, y + 1);

                    uTemp[i] = sum / denominator;
                }
            }

            // Zachowanie zadanego napływu; wylot z zerowym gradientem, nie ściana.
            for (int y = 0; y < Height; y++)
            {
                uTemp[UIndex(0, y)] =
                    IsFluid(0, y) ? inflow : 0f;

                uTemp[UIndex(Width, y)] = uTemp[UIndex(Width - 1, y)];
            }

            System.Array.Copy(uTemp, u, u.Length);
        }

        // V: rozwiązanie równania Helmholtza.
        for (int iteration = 0;
             iteration < DiffusionIterations;
             iteration++)
        {
            for (int y = 0; y <= Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    int i = VIndex(x, y);

                    if (IsVBlocked(x, y))
                    {
                        vTemp[i] = 0f;
                        continue;
                    }

                    float sum =
                        vPrevious[i] +
                        a * GetVNeighbor(x - 1, y) +
                        a * GetVNeighbor(x + 1, y) +
                        a * GetVNeighbor(x, y - 1) +
                        a * GetVNeighbor(x, y + 1);

                    vTemp[i] = sum / denominator;
                }
            }

            System.Array.Copy(vTemp, v, v.Length);
        }
    }

    private float GetUNeighbor(int x, int y)
    {
        if (x < 0 || x > Width || y < 0 || y >= Height)
            return 0f;

        if (IsUBlocked(x, y))
            return 0f;

        return u[UIndex(x, y)];
    }

    private float GetVNeighbor(int x, int y)
    {
        // Wylot: zerowy gradient zamiast v = 0.
        if (x == Width)
            x = Width - 1;

        if (x < 0 || x >= Width || y < 0 || y > Height)
            return 0f;

        if (IsVBlocked(x, y))
            return 0f;

        return v[VIndex(x, y)];
    }

    // ============================================================
    // PROJEKCJA I RÓWNANIE POISSONA
    // ============================================================

    private void Project(float dt, float density, float inflow)
    {
        float invDx = 1f / CellSize;
        float dx2 = CellSize * CellSize;

        // Start od zera, nie od poprzedniego phi: przy stałej, małej liczbie iteracji
        // gładki błąd phi wraca w kolejnym kroku ~2x większy i symulacja się rozbiega.
        System.Array.Clear(phi, 0, phi.Length);

        // Obliczenie dywergencji pola prędkości.
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = CellIndex(x, y);

                if (!fluid[i])
                {
                    divergence[i] = 0f;
                    continue;
                }

                float du =
                    u[UIndex(x + 1, y)] -
                    u[UIndex(x, y)];

                float dv =
                    v[VIndex(x, y + 1)] -
                    v[VIndex(x, y)];

                divergence[i] = (du + dv) * invDx;
            }
        }

        // Laplasjan ciśnienia:
        // laplacian(phi) = divergence(u*) / dt.
        //
        // Ściany i przeszkody: warunek Neumanna.
        // Wylot: phi = 0.
        //
        // SOR red-black: najpierw pola "czarne" szachownicy, potem "czerwone".
        // Zwykłe przejście od dołu przekrzywiało niezbieżny wynik w pionie.

        int iterations = Mathf.Clamp(
            Params.PressureIterations,
            20,
            1000);

        for (int iteration = 0;
             iteration < iterations;
             iteration++)
            for (int color = 0; color < 2; color++)
            {
                for (int y = 0; y < Height; y++)
                {
                    for (int x = (y + color) & 1; x < Width; x += 2)
                    {
                        int i = CellIndex(x, y);

                        if (!fluid[i])
                        {
                            phi[i] = 0f;
                            continue;
                        }

                        float sum = 0f;
                        int count = 0;

                        AddPressureNeighbor(
                            x - 1, y, ref sum, ref count);

                        AddPressureNeighbor(
                            x + 1, y, ref sum, ref count);

                        AddPressureNeighbor(
                            x, y - 1, ref sum, ref count);

                        AddPressureNeighbor(
                            x, y + 1, ref sum, ref count);

                        // Prawa krawędź: ciśnienie odniesienia równe zero.
                        if (x == Width - 1)
                            count++;

                        if (count == 0)
                        {
                            phi[i] = 0f;
                        }
                        else
                        {
                            float rhs = divergence[i] * dx2 / dt;

                            float gaussSeidel =
                                (sum - rhs) / count;

                            phi[i] += SorOmega * (gaussSeidel - phi[i]);
                        }
                    }
                }
            }

        // Korekta prędkości poziomej.
        for (int y = 0; y < Height; y++)
        {
            // Wlot pozostaje zadany.
            u[UIndex(0, y)] =
                IsFluid(0, y) ? inflow : 0f;

            for (int x = 1; x < Width; x++)
            {
                if (!IsFluid(x - 1, y) ||
                    !IsFluid(x, y))
                {
                    u[UIndex(x, y)] = 0f;
                    continue;
                }

                float gradient =
                    (phi[CellIndex(x, y)] -
                     phi[CellIndex(x - 1, y)]) * invDx;

                u[UIndex(x, y)] -= dt * gradient;
            }

            // Korekta na wylocie.
            if (IsFluid(Width - 1, y))
            {
                float gradient =
                    -phi[CellIndex(Width - 1, y)] * invDx;

                u[UIndex(Width, y)] -= dt * gradient;
            }
            else
            {
                u[UIndex(Width, y)] = 0f;
            }
        }

        // Korekta prędkości pionowej.
        for (int y = 1; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                if (!IsFluid(x, y - 1) ||
                    !IsFluid(x, y))
                {
                    v[VIndex(x, y)] = 0f;
                    continue;
                }

                float gradient =
                    (phi[CellIndex(x, y)] -
                     phi[CellIndex(x, y - 1)]) * invDx;

                v[VIndex(x, y)] -= dt * gradient;
            }
        }

        // Bez ApplyBoundary: kopia u[Width] = u[Width-1] nadpisałaby
        // skorygowany wylot i ostatnia kolumna miałaby dywergencję != 0.

        // Ciśnienie fizyczne p = rho * (phi - phi wlotu): p = 0 na wlocie, żeby Cp było liczone od napływu.
        float inletSum = 0f;
        int inletCount = 0;
        for (int y = 0; y < Height; y++)
            AddPressureNeighbor(0, y, ref inletSum, ref inletCount);
        float inletPhi = inletCount > 0 ? inletSum / inletCount : 0f;

        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = CellIndex(x, y);

                Pressure[i] = fluid[i]
                    ? density * (phi[i] - inletPhi)
                    : 0f;
            }
        }
    }

    private void AddPressureNeighbor(
        int x,
        int y,
        ref float sum,
        ref int count)
    {
        if (!IsFluid(x, y))
            return;

        sum += phi[CellIndex(x, y)];
        count++;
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

    private void ExportCellFields()
    {
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                int i = CellIndex(x, y);

                if (Solid[x, y])
                {
                    VelocityX[i] = 0f;
                    VelocityY[i] = 0f;
                    Pressure[i] = 0f;
                    continue;
                }

                // Średnia prędkości z sąsiednich ścian komórki.
                VelocityX[i] =
                    0.5f * (
                        u[UIndex(x, y)] +
                        u[UIndex(x + 1, y)]);

                VelocityY[i] =
                    0.5f * (
                        v[VIndex(x, y)] +
                        v[VIndex(x, y + 1)]);
            }
        }
    }
}
