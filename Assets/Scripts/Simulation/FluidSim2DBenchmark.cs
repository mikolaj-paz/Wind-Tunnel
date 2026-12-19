#if UNITY_EDITOR
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Unity.Burst;
using UnityEngine;

// Pomiar w edytorze (walec D = 2,5 m na środku, siatka sceny, U = 5 m/s). W folderze Simulation, bo potrzebuje pól internal.
[BurstCompile]
internal static class FluidSim2DBenchmark
{
    const float TunnelHeight = 10f, Diameter = 2.5f;
    static readonly float Inflow = 5f; // nie const: q = rho U^2 / 2 liczone w czasie wykonani
    const int VisibleWidth = 256, VisibleHeight = 144, Inlet = 4, Outlet = 72, Wall = 1; // marginesy jak SimulationController
    const double Snapshot = 8, AverageFrom = 40, End = 100; // t* = t U / D
    const int ProfileSubsteps = 200;

    [UnityEditor.MenuItem("Tools/FluidSim2D Benchmark")]
    static void Run()
    {
        bool burst = InBurst() == 1;
        string version = burst ? "burst" : "mono-edytor";
        string name = burst ? "unity_burst" : "unity_mono";
        string results = Path.GetFullPath(Path.Combine(Application.dataPath, "../Benchmarks/results"));
        string runs = Path.Combine(results, "runs");
        Directory.CreateDirectory(runs);

        float cell = TunnelHeight / VisibleHeight;
        var sim = new FluidSim2D(Inlet + VisibleWidth + Outlet, VisibleHeight + 2 * Wall, cell)
        {
            Params = new SimParams { InflowSpeed = Inflow },
        };
        var solid = new bool[sim.Width, sim.Height];
        for (int y = 0; y < sim.Height; y++)
            for (int x = 0; x < sim.Width; x++)
            {
                float wx = (x + 0.5f - Inlet - VisibleWidth / 2f) * cell;
                float wy = (y + 0.5f - Wall - VisibleHeight / 2f) * cell;
                solid[x, y] = wx * wx + wy * wy < Diameter * Diameter / 4f;
            }
        sim.SetObstacle(solid);

        try
        {
            // Przebieg: Cd, Cl i czas Step co krok, pola w t* = 8, na końcu i średnie od t* = 40.
            var csv = new StringBuilder("tstar,cd,cl,iters,ms,cp_err_max,cp_err_rms,divergence\n");
            float[] average = null;
            double time = 0, averageTime = 0, developedMs = 0;
            int developedSteps = 0;

            bool Advance(double tStarEnd)
            {
                double end = tStarEnd * Diameter / Inflow;
                var clock = new System.Diagnostics.Stopwatch();
                while (time < end - 1e-9)
                {
                    double dt = System.Math.Min(0.05, end - time); // 0.05 = MaxFrameTime w FluidSim2D
                    clock.Restart();
                    sim.Step((float)dt);
                    double ms = clock.Elapsed.TotalMilliseconds;
                    time += dt;
                    double tStar = time * Inflow / Diameter;

                    Forces(sim, out double cd, out double cl);
                    csv.Append(Num(tStar)).Append(',').Append(Num(cd)).Append(',').Append(Num(cl)).Append(',')
                       .Append(sim.LastPressureIterations).Append(',').Append(Num(ms)).Append(",,,\n");

                    if (tStar > AverageFrom + 1e-9)
                    {
                        var f = VisibleFields(sim);
                        if (average == null) average = new float[f.Length];
                        for (int i = 0; i < f.Length; i++) average[i] += (float)(f[i] * dt);
                        averageTime += dt;
                        developedMs += ms;
                        developedSteps++;
                    }

                    if (UnityEditor.EditorUtility.DisplayCancelableProgressBar(
                            "FluidSim2D Benchmark (" + version + ")", "t* = " + tStar.ToString("F1") + " / " + End, (float)(tStar / End)))
                        return false;
                }
                return true;
            }

            if (!Advance(Snapshot)) return;
            WriteFields(Path.Combine(runs, name + "_t" + Num(Snapshot) + ".bin"), VisibleFields(sim));
            if (!Advance(End)) return;
            File.WriteAllText(Path.Combine(runs, name + ".csv"), csv.ToString());
            WriteFields(Path.Combine(runs, name + "_end.bin"), VisibleFields(sim));
            for (int i = 0; i < average.Length; i++) average[i] /= (float)averageTime;
            WriteFields(Path.Combine(runs, name + "_mean.bin"), average);

            int substeps = Mathf.Max(1, Mathf.CeilToInt(0.05f * Inflow / (sim.Cfl * sim.CellSize)));
            float stepDt = 0.05f / substeps;
            float tolerance = sim.PressureTolerance * 0.5f * Inflow * Inflow;
            float a = sim.Viscosity * stepDt / (sim.CellSize * sim.CellSize);
            string[] phases = { "warunki brzegowe", "adwekcja", "dyfuzja", "dywergencja", "solver ciśnienia", "korekta prędkości", "eksport" };
            var phaseMs = new double[phases.Length];
            long iterations = 0;
            var watch = new System.Diagnostics.Stopwatch();

            void Time(int phase, System.Action action)
            {
                watch.Restart();
                action();
                phaseMs[phase] += watch.Elapsed.TotalMilliseconds;
            }

            for (int k = 0; k < ProfileSubsteps; k++)
            {
                Time(0, () => sim.ApplyBoundary(Inflow));
                Time(1, () => sim.AdvectVelocity(stepDt));
                Time(0, () => sim.ApplyBoundary(Inflow));
                if (sim.Viscosity > 0f)
                {
                    Time(2, () => sim.DiffuseVelocity(a));
                    Time(0, () => sim.ApplyBoundary(Inflow));
                }
                Time(3, () => sim.BuildDivergenceRhs(stepDt));
                Time(4, () => iterations += sim.Solver.Solve(tolerance, sim.MaxPressureIterations));
                Time(5, () => sim.SubtractPressureGradient(stepDt));
                if (k % substeps == substeps - 1) Time(6, () => sim.ExportCellFields());
            }

            string profilePath = Path.Combine(results, "profile.csv");
            const string header = "version,grid,visH,phase,ms,substeps_per_s,mean_iters";
            var lines = File.Exists(profilePath)
                ? File.ReadAllLines(profilePath).Where(l => !l.StartsWith(version + ",")).ToList()
                : new System.Collections.Generic.List<string> { header };
            for (int p = 0; p < phases.Length; p++)
                lines.Add(version + "," + sim.Width + "x" + sim.Height + "," + VisibleHeight + "," + phases[p] + "," +
                          Num(phaseMs[p] / ProfileSubsteps) + "," + Num(substeps / 0.05) + "," + Num((double)iterations / ProfileSubsteps));
            File.WriteAllText(profilePath, string.Join("\n", lines) + "\n");

            Debug.Log($"FluidSim2D Benchmark: {version} (Burst {(burst ? "tak" : "nie")}, kod zarządzany: {UnityEditor.Compilation.CompilationPipeline.codeOptimization})\n" +
                      $"Step w t* {AverageFrom}…{End}: {Num(developedMs / developedSteps / substeps)} ms na podkrok\n" +
                      $"profil: {Num(phaseMs.Sum() / ProfileSubsteps)} ms na podkrok, średnio {Num((double)iterations / ProfileSubsteps)} iteracji solvera, " +
                      string.Join(", ", phases.Select((p, i) => p + " " + Num(phaseMs[i] / ProfileSubsteps))) + "\n" +
                      $"zapisane: {runs}{Path.DirectorySeparatorChar}{name}.*, {profilePath}");
        }
        finally
        {
            UnityEditor.EditorUtility.ClearProgressBar();
        }
    }

    // Siła ciśnienia na przeszkodę z komórek płynu sąsiadujących z nią. Cd, Cl względem 1/2 rho U^2 D.
    static void Forces(FluidSim2D s, out double cd, out double cl)
    {
        double fx = 0, fy = 0;
        for (int y = 1; y < s.Height - 1; y++)
            for (int x = 0; x < s.Width; x++)
            {
                if (s.Solid[x, y]) continue;
                float p = s.Pressure[x + y * s.Width];
                if (x + 1 < s.Width && s.Solid[x + 1, y]) fx += p;
                if (x > 0 && s.Solid[x - 1, y]) fx -= p;
                if (s.Solid[x, y + 1]) fy += p;
                if (s.Solid[x, y - 1]) fy -= p;
            }
        double q = 0.5 * FluidSim2D.AirDensity * Inflow * Inflow * Diameter;
        cd = fx * s.CellSize / q;
        cl = fy * s.CellSize / q;
    }

    // Kanały widocznego obszaru: u/U, v/U, Cp, przeszkoda (0/1).
    static float[] VisibleFields(FluidSim2D s)
    {
        int n = VisibleWidth * VisibleHeight;
        var f = new float[4 * n];
        float q = 0.5f * FluidSim2D.AirDensity * Inflow * Inflow;
        for (int y = 0; y < VisibleHeight; y++)
            for (int x = 0; x < VisibleWidth; x++)
            {
                int gx = x + Inlet, gy = y + Wall;
                int i = gx + gy * s.Width, k = x + y * VisibleWidth;
                f[k] = s.VelocityX[i] / Inflow;
                f[n + k] = s.VelocityY[i] / Inflow;
                f[2 * n + k] = s.Pressure[i] / q;
                f[3 * n + k] = s.Solid[gx, gy] ? 1f : 0f;
            }
        return f;
    }

    static void WriteFields(string path, float[] fields)
    {
        using (var w = new BinaryWriter(File.Create(path)))
        {
            w.Write(VisibleWidth);
            w.Write(VisibleHeight);
            w.Write(4);
            foreach (float value in fields) w.Write(value);
        }
    }

    static string Num(double value) => value.ToString("G6", CultureInfo.InvariantCulture);

    // W kodzie Burst metody [BurstDiscard] znikają, więc wynik mówi, czy direct call poszedł do Burst.
    [BurstCompile(CompileSynchronously = true)]
    static int InBurst()
    {
        int managed = 0;
        MarkManaged(ref managed);
        return 1 - managed;
    }

    [BurstDiscard]
    static void MarkManaged(ref int managed) => managed = 1;
}
#endif
