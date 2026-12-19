using System.Collections.Concurrent;
using System.Threading;
using UnityEngine;

public enum FieldView { Pressure, Speed }
public class SimulationController : MonoBehaviour
{
    [SerializeField] private Material _tunnelMaterial;
    [SerializeField] private SlicerController _slicerController;
    [SerializeField, Min(1)] private Vector2Int _simulationGridSize = new(128, 72);
    [SerializeField] private SimParams _simulationParams = new();
    [SerializeField] private bool _smoothing = false;
    [SerializeField, Tooltip("Środek gradientu = Cp 0 (ciśnienie) albo prędkość napływu, połówki rozciągane na zakres")] private Gradient _pressureColors = DivergingGradient();
    [SerializeField] private FieldView _viewMode = FieldView.Pressure;

    private const float GridAspect = 16f / 9f;
    private const float TunnelHeight = 10f;
    private const float MinStepInterval = 1f / 120f; // szybka symulacja nie zajmuje całego rdzenia

    // Komórki poza ekranem (pomiary w Benchmarks/README.md).
    private const int MarginInlet = 4;                  // wlot: 0-16 komórek nie zmienia wyniku
    private const float MarginOutletHeights = 0.5f;     // wylot, w wysokościach tunelu: błąd zależy od odległości, nie od liczby komórek
    private const int MarginWall = 1;                   // rząd 0 i ostatni to ściana tunelu, 1 chowa ją za ekranem
    private const int MinGapCells = 0;                  // odstęp przekroju od podłogi/sufitu

    // Zakresy widoku (pomiary w Benchmarks/README.md). Stałe, bo FluidSim2D.PressureTolerance
    // jest dobrana do kroku mapy kolorów = szerokość zakresu Cp / 256.
    private static readonly Vector2 PressureRange = new(-5f, 1f); // Cp: 1 = punkt spiętrzenia, -5 = najsilniejsze ssanie
    private static readonly Vector2 SpeedRange = new(0f, 2.5f);   // |v| / napływ; z Bernoulliego Cp = 1 - 2,5^2 ≈ -5

    // Symulacja należy do wątku symulacji. Wątek główny czyta tylko niezmienne Width/Height/CellSize,
    // a resztę przekazuje przez _commands (wejście) i _readyFrame (wyjście).
    private FluidSim2D _sim;
    private Thread _simThread;
    private volatile bool _stopSim;
    private ConcurrentQueue<System.Action<FluidSim2D>> _commands = new();

    private readonly object _frameLock = new();
    private Vector4[] _readyFrame;  // pod _frameLock
    private SimParams _readyParams; // parametry, z którymi policzono _readyFrame (do Cp)
    private volatile bool _blocked; // FluidSim2D.Blocked z _readyFrame; zapis pod _frameLock, odczyt bez blokady

    // Model zatyka tunel i symulacja stoi (FluidSim2D.Blocked z ostatniej klatki).
    public bool Blocked => _blocked;
    private volatile bool _hasNewFrame; // zapis pod _frameLock; wątek symulacji czeka, aż Update odbierze klatkę

    private Texture2D _fieldTex, _colorMap;
    private Material _material;
    private GameObject _quad;
    private (Material, Vector2Int) _builtGrid;
    private bool _dirty;
    private Vector2Int _prevGridSize;

    void Awake() => Rebuild();

    void OnEnable()
    {
        _slicerController.SectionChanged += RasterizeObstacle;
        if (_sim != null) StartSimThread();
    }

    void OnDisable()
    {
        _slicerController.SectionChanged -= RasterizeObstacle;
        StopSimThread(); // wyjście z Play Mode nie zabija wątków
    }

    void OnValidate()
    {
        KeepGridAspect();
        _dirty = true;
    }

    void KeepGridAspect()
    {
        if (_simulationGridSize.x != _prevGridSize.x) _simulationGridSize.y = Mathf.Max(1, Mathf.RoundToInt(_simulationGridSize.x / GridAspect));
        else if (_simulationGridSize.y != _prevGridSize.y) _simulationGridSize.x = Mathf.Max(1, Mathf.RoundToInt(_simulationGridSize.y * GridAspect));
        _prevGridSize = _simulationGridSize;
    }

    public void Rebuild()
    {
        var grid = (_tunnelMaterial, _simulationGridSize);
        if (_sim == null || grid != _builtGrid)
        {
            BuildGrid();
            RasterizeObstacle();
        }
        _builtGrid = grid;
        var p = _simulationParams.Clone(); // kopia: UI i inspektor nie zmieniają obiektu czytanego w trakcie kroku
        _commands.Enqueue(s => s.Params = p);
        ApplyDisplay();
        if (isActiveAndEnabled) StartSimThread();
    }

    void BuildGrid()
    {
        StopSimThread();
        _commands = new(); // stare polecenia (np. maska w starym rozmiarze) nie trafią do nowej siatki
        DestroyGrid();
        float cellSize = TunnelHeight / _simulationGridSize.y;
        SetupCamera(Camera.main, TunnelHeight);
        _slicerController.SetTunnel(TunnelHeight, MinGapCells * cellSize);

        int marginOutlet = Mathf.CeilToInt(MarginOutletHeights * _simulationGridSize.y);
        _sim = new FluidSim2D(MarginInlet + _simulationGridSize.x + marginOutlet, _simulationGridSize.y + 2 * MarginWall, cellSize);
        _fieldTex = new Texture2D(_sim.Width, _sim.Height, TextureFormat.RGBAFloat, false) { wrapMode = TextureWrapMode.Clamp };
        _readyFrame = new Vector4[_sim.Width * _sim.Height];
        Pack(_sim, _readyFrame); // pierwsza klatka od razu, wątek jeszcze nie działa
        _readyParams = _simulationParams;
        _hasNewFrame = true;

        _quad = CreateQuad(new Vector2(cellSize * _simulationGridSize.x, TunnelHeight), _tunnelMaterial);
        _material = _quad.GetComponent<MeshRenderer>().material;
        _material.SetTexture("_FieldTex", _fieldTex);
        _material.SetVector("_VisibleST", new Vector4(
            (float)_simulationGridSize.x / _sim.Width, (float)_simulationGridSize.y / _sim.Height,
            (float)MarginInlet / _sim.Width, (float)MarginWall / _sim.Height));
    }

    void ApplyDisplay()
    {
        if (_colorMap != null) Destroy(_colorMap);
        bool speed = _viewMode == FieldView.Speed;
        var range = speed ? SpeedRange : PressureRange;
        // Środek gradientu = przepływ niezakłócony: Cp 0 albo |v| = napływ.
        _colorMap = BakeGradient(_pressureColors, Mathf.InverseLerp(range.x, range.y, speed ? 1f : 0f));
        _material.SetInteger("_View", (int)_viewMode);
        _material.SetTexture("_ColorMap", _colorMap);
        _material.SetVector("_Range", range);
    }

    void RasterizeObstacle()
    {
        var contours = _slicerController.CurrentSection.Contours;
        if (contours == null) return;
        float k = _slicerController.SliceObjectScale();
        float c = _sim.CellSize / k;
        float yMin = (-_simulationGridSize.y / 2f - MarginWall) * c - _slicerController.VerticalShift() / k;
        var area = new Rect((-_simulationGridSize.x / 2f - MarginInlet) * c, yMin, _sim.Width * c, _sim.Height * c);
        var mask = SectionRasterizer.Rasterize(contours, area, _sim.Width, _sim.Height); // nowa tablica co wywołanie, więc bezpieczna do przekazania
        _commands.Enqueue(s => s.SetObstacle(mask));
    }

    void DestroyGrid()
    {
        if (_quad != null) Destroy(_quad);
        if (_material != null) Destroy(_material);
        if (_fieldTex != null) Destroy(_fieldTex);
    }

    void Update()
    {
        if (_dirty)
        {
            _dirty = false;
            Rebuild();
        }
        _material.SetInteger("_Smooth", _smoothing ? 1 : 0);
        UploadReadyFrame();
    }

    void OnDestroy()
    {
        StopSimThread();
        DestroyGrid();
        if (_colorMap != null) Destroy(_colorMap);
    }

    void StartSimThread()
    {
        if (_simThread is { IsAlive: true }) return;
        _stopSim = false;
        var sim = _sim;
        var commands = _commands;
        _simThread = new Thread(() => SimLoop(sim, commands)) { IsBackground = true, Name = "FluidSim2D" };
        _simThread.Start();
    }

    // Czeka najwyżej jeden krok symulacji: tyle, ile dziś trwa każda klatka.
    void StopSimThread()
    {
        if (_simThread == null) return;
        _stopSim = true;
        _simThread.Join();
        _simThread = null;
    }

    // Wątek symulacji. Bez API Unity poza Mathf/Debug.
    void SimLoop(FluidSim2D sim, ConcurrentQueue<System.Action<FluidSim2D>> commands)
    {
        var back = new Vector4[sim.Width * sim.Height];
        var clock = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            while (!_stopSim)
            {
                while (commands.TryDequeue(out var command)) command(sim); // tylko między krokami
                float dt = (float)clock.Elapsed.TotalSeconds;
                if (dt < MinStepInterval || _hasNewFrame) // pauza Edytora / brak fokusu: Update nie odbiera klatek, więc symulacja stoi
                {
                    Thread.Sleep(1);
                    continue;
                }
                clock.Restart();
                sim.Step(dt); // dt > MaxFrameTime przycina Step: wolna symulacja płynie wolniej niż czas rzeczywisty
                Pack(sim, back);
                lock (_frameLock)
                {
                    (back, _readyFrame) = (_readyFrame, back);
                    _readyParams = sim.Params;
                    _blocked = sim.Blocked;
                    _hasNewFrame = true;
                }
            }
        }
        catch (System.Exception e)
        {
            // wyjątek na własnym wątku inaczej kończy go po cichu; Rebuild uruchomi wątek ponownie
            Debug.LogException(e);
        }
    }

    void UploadReadyFrame()
    {
        lock (_frameLock)
        {
            if (!_hasNewFrame) return;
            _hasNewFrame = false;
            _fieldTex.GetPixelData<Vector4>(0).CopyFrom(_readyFrame);
            _material.SetFloat("_Inflow", _readyParams.InflowSpeed);
            _material.SetFloat("_Density", FluidSim2D.AirDensity);
        }
        _fieldTex.Apply(false);
    }

    // shortcut: zakłada aspekt ekranu = aspekt siatki (16:9)
    static void SetupCamera(Camera cam, float tunnelHeight)
    {
        cam.orthographicSize = tunnelHeight / 2f;
        cam.transform.position = new Vector3(0f, 0f, cam.transform.position.z);
    }

    static GameObject CreateQuad(Vector2 size, Material material)
    {
        var go = GameObject.CreatePrimitive(PrimitiveType.Quad);
        go.name = "Tunnel Field";
        Destroy(go.GetComponent<Collider>());
        go.transform.localScale = new Vector3(size.x, size.y, 1f);
        var r = go.GetComponent<MeshRenderer>();
        r.sharedMaterial = material;
        r.sortingOrder = -1;
        return go;
    }

    static void Pack(FluidSim2D sim, Vector4[] px)
    {
        for (int y = 0; y < sim.Height; y++)
            for (int x = 0; x < sim.Width; x++)
            {
                int i = x + y * sim.Width;
                px[i] = new Vector4(sim.VelocityX[i], sim.VelocityY[i], sim.Pressure[i], sim.Solid[x, y] ? 1f : 0f);
            }
    }

    // zero = pozycja przepływu niezakłóconego w zakresie (0..1); trafia na środek gradientu.
    static Texture2D BakeGradient(Gradient g, float zero)
    {
        var tex = new Texture2D(256, 1, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
        for (int i = 0; i < 256; i++)
        {
            float t = i / 255f;
            tex.SetPixel(i, 0, g.Evaluate(t < zero ? 0.5f * Mathf.InverseLerp(0f, zero, t) : 0.5f + 0.5f * Mathf.InverseLerp(zero, 1f, t)));
        }
        tex.Apply(false);
        return tex;
    }

    static Gradient DivergingGradient()
    {
        var g = new Gradient();
        g.SetKeys(
            new[] { new GradientColorKey(new Color(0.23f, 0.30f, 0.75f), 0f), new GradientColorKey(Color.white, 0.5f), new GradientColorKey(new Color(0.71f, 0.02f, 0.15f), 1f) },
            new[] { new GradientAlphaKey(1f, 0f), new GradientAlphaKey(1f, 1f) });
        return g;
    }
}
