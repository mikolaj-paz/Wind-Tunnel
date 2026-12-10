using System;
using UnityEngine;

// Parametry symulacji ustawiane z UI. Tu możesz dodawać co chcesz.
[Serializable]
public class SimParams
{
    public float InflowSpeed = 1f;
    public float Density = 1f;
}

public class FluidSim2D
{
    public SimParams Params = new();

    public readonly int Width, Height;
    public readonly float CellSize;
    public readonly float[] VelocityX, VelocityY;
    public readonly float[] Pressure;
    public readonly bool[,] Solid;

    private float time;

    public FluidSim2D(int width, int height, float cellSize)
    {
        Width = width;
        Height = height;
        CellSize = cellSize;
        VelocityX = new float[width * height];
        VelocityY = new float[width * height];
        Pressure = new float[width * height];
        Solid = new bool[width, height];
    }

    // solid[x, y], true = ciało stałe, na całej siatce (z marginesami). Wołane po każdej zmianie przekroju (także w trakcie
    // działania - komórki mogą zmienić się z płynu w stałe i odwrotnie) oraz zaraz po utworzeniu symulacji.
    public void SetObstacle(bool[,] solid)
    {
        if (solid.GetLength(0) != Width || solid.GetLength(1) != Height)
            throw new ArgumentException($"Maska {solid.GetLength(0)}x{solid.GetLength(1)}, siatka {Width}x{Height}");
        Array.Copy(solid, Solid, solid.Length);
    }

    public void Reset() => time = 0f;

    public void Step(float frameDt)
    {
        time += frameDt;
        float q = 0.5f * Params.Density * Params.InflowSpeed * Params.InflowSpeed;
        for (int y = 0; y < Height; y++)
            for (int x = 0; x < Width; x++)
            {
                int i = x + y * Width;
                bool solid = Solid[x, y];
                float wave = Mathf.Sin(2f * Mathf.PI * (3f * x / Width - 0.5f * time) + 0.05f * y);
                VelocityX[i] = solid ? 0f : Params.InflowSpeed;
                VelocityY[i] = 0f;
                Pressure[i] = solid ? 0f : q * (1.5f * wave - 0.5f); // Cp w zakresie -2..1
            }
    }
}
