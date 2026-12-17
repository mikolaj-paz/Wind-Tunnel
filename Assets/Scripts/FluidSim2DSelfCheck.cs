#if UNITY_EDITOR
using UnityEngine;

// Szybki test FluidSim2D z menu edytora. Progi ~10x powyżej wartości zmierzonych.
public static class FluidSim2DSelfCheck
{
    const int W = 64, H = 24;
    const float Cell = 0.5f, Inflow = 5f;

    [UnityEditor.MenuItem("Tools/FluidSim2D Self-Check")]
    static void Run()
    {
        CheckEmptyTunnel();
        CheckBox();
        Debug.Log("FluidSim2D self-check done");
    }

    // Pusty tunel: przepływ jednorodny, ciśnienie stałe, bez dywergencji.
    static void CheckEmptyTunnel()
    {
        var sim = Settle(new bool[W, H]);
        float du = 0f, dCp = 0f;
        for (int y = 1; y < H - 1; y++)
            for (int x = 0; x < W; x++)
            {
                int i = x + y * W;
                du = Mathf.Max(du, Mathf.Abs(sim.VelocityX[i] - Inflow) / Inflow);
                dCp = Mathf.Max(dCp, Mathf.Abs(Cp(sim, i)));
            }
        float div = sim.MaxDivergence() * Cell / Inflow;
        Debug.Assert(du < 1e-2f && dCp < 1e-2f && div < 1e-3f, $"empty: |u-U|/U {du}, |Cp| {dCp}, div {div}");
    }

    // Kwadrat 6x6: przepływ prawie bez dywergencji, przed przeszkodą Cp bliskie 1 (punkt spiętrzenia).
    static void CheckBox()
    {
        var solid = new bool[W, H];
        for (int y = 9; y < 15; y++)
            for (int x = 21; x < 27; x++)
                solid[x, y] = true;
        var sim = Settle(solid);
        float div = sim.MaxDivergence() * Cell / Inflow;
        float front = Cp(sim, 20 + 12 * W);
        Debug.Assert(div < 5e-4f && front > 0.6f && front < 1.1f, $"box: div {div}, Cp front {front}");
    }

    static FluidSim2D Settle(bool[,] solid)
    {
        var sim = new FluidSim2D(W, H, Cell) { Params = new SimParams { InflowSpeed = Inflow } };
        sim.SetObstacle(solid);
        for (int i = 0; i < 200; i++) sim.Step(1f / 60f);
        return sim;
    }

    static float Cp(FluidSim2D sim, int i) =>
        sim.Pressure[i] / (0.5f * FluidSim2D.AirDensity * Inflow * Inflow);
}
#endif
