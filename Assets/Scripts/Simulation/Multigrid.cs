using Unity.Burst;

// Multigrid jako preconditioner PCG (MGPCG): McAdams, Sifakis, Teran 2010.
[BurstCompile]
internal sealed unsafe class Multigrid
{
    private const int SmoothingSweeps = 2;
    private const int CoarsestSize = 4;     // poziom rzadszy powstaje, dopóki oba wymiary wnętrza mają >= tyle komórek
    private const int CoarsestSweeps = 50;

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

    private readonly Level[] levels;

    // Poziom 0 współdzieli tablice macierzy z PressureSolver.
    public Multigrid(int width, int height, float[] diag, float[] couplingX, float[] couplingY)
    {
        var list = new System.Collections.Generic.List<Level>
        {
            new Level
            {
                Width = width, Rows = height,
                Diag = diag, InverseDiag = new float[diag.Length], CouplingX = couplingX, CouplingY = couplingY,
            },
        };

        while (true)
        {
            Level fine = list[list.Count - 1];
            int interiorRows = fine.Rows - 2;
            if (fine.Width < CoarsestSize || interiorRows < CoarsestSize)
                break;

            int levelWidth = (fine.Width + 1) / 2;
            int rows = (interiorRows + 1) / 2 + 2;
            int n = levelWidth * rows;
            list.Add(new Level
            {
                Width = levelWidth,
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
    public void Build()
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

    // z = M^-1 r.
    public void Apply(float[] r, float[] z) => VCycle(0, z, r);

    // V-cykl symetryczny (wygładzanie przed i po w odwrotnej kolejności kolorów), więc nadaje się do PCG.
    // Restrykcja = suma czterech dzieci (operator rzadszy ma krok 2x, więc prawa strona rośnie 4x = suma),
    // przedłużenie = wartość rodzica; restrykcja jest transpozycją przedłużenia.
    private void VCycle(int l, float[] x, float[] b)
    {
        Level level = levels[l];
        System.Array.Clear(x, 0, x.Length);
        int w = level.Width, rows = level.Rows;

        fixed (float* px = x, pb = b, diag = level.Diag, inverse = level.InverseDiag, cx = level.CouplingX, cy = level.CouplingY)
        {
            if (l == levels.Length - 1)
            {
                Smooth(px, pb, inverse, cx, cy, w, rows, 0, CoarsestSweeps);
                Smooth(px, pb, inverse, cx, cy, w, rows, 1, CoarsestSweeps);
                return;
            }

            Smooth(px, pb, inverse, cx, cy, w, rows, 0, SmoothingSweeps);

            Level coarse = levels[l + 1];
            fixed (float* coarseX = coarse.X, coarseB = coarse.B)
            {
                RestrictResidual(px, pb, diag, cx, cy, w, rows, coarseB, coarse.Width, coarse.Rows);
                VCycle(l + 1, coarse.X, coarse.B);
                Prolongate(px, inverse, w, rows, coarseX, coarse.Width);
            }

            Smooth(px, pb, inverse, cx, cy, w, rows, 1, SmoothingSweeps);
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    private static void Prolongate(float* x, float* inverseDiag, int w, int rows, float* coarseX, int coarseWidth)
    {
        for (int row = 1; row < rows - 1; row++)
        {
            int parentRow = (((row - 1) >> 1) + 1) * coarseWidth;
            int rowStart = row * w;
            for (int x0 = 0; x0 < w; x0++)
                if (inverseDiag[rowStart + x0] > 0f)
                    x[rowStart + x0] += coarseX[parentRow + (x0 >> 1)];
        }
    }

    [BurstCompile(CompileSynchronously = true)]
    private static void RestrictResidual(
        float* x, float* b, float* diagonal, float* cx, float* cy, int w, int rows,
        float* coarseB, int coarseWidth, int coarseRows)
    {
        for (int i = 0; i < coarseWidth * coarseRows; i++)
            coarseB[i] = 0f;

        for (int row = 1; row < rows - 1; row++)
        {
            int parentRow = (((row - 1) >> 1) + 1) * coarseWidth;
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

    // Gauss-Seidel czerwono-czarny; firstColor wybiera kolor pierwszego przejścia w każdym z sweeps przejść.
    [BurstCompile(CompileSynchronously = true)]
    private static void Smooth(float* x, float* b, float* inverse, float* cx, float* cy, int w, int rows, int firstColor, int sweeps)
    {
        for (int k = 0; k < sweeps; k++)
            for (int pass = 0; pass < 2; pass++)
            {
                int color = firstColor ^ pass;
                for (int row = 1; row < rows - 1; row++)
                {
                    int rowEnd = (row + 1) * w;
                    for (int i = row * w + ((row + color) & 1); i < rowEnd; i += 2)
                        x[i] = (b[i] - (cx[i] * x[i + 1] + cx[i - 1] * x[i - 1] + cy[i] * x[i + w] + cy[i - w] * x[i - w])) * inverse[i];
                }
            }
    }
}
