using UnityEngine;

public enum FieldView { Pressure, Speed }
public class SimulationController : MonoBehaviour
{
    [SerializeField] private Material _tunnelMaterial;
    [SerializeField] private SlicerController _slicerController;
    [SerializeField, Min(1)] private Vector2Int _simulationGridSize = new(128, 72);
    [SerializeField, Min(0)] private int _marginInlet = 4;       // komórki poza ekranem z lewej
    [SerializeField, Min(0)] private int _marginOutlet = 24;     // z prawej (bufor wylotu)
    [SerializeField, Min(0)] private int _marginWall = 1;        // u góry i u dołu
    [SerializeField] private SimParams _simulationParams = new();
    [SerializeField] private Vector2 _pressureRange = new(-2f, 2f); // zakres Cp
    [SerializeField] private bool _smoothing = false;
    [SerializeField, Tooltip("Środek gradientu = Cp 0, połówki rozciągane na zakres")] private Gradient _pressureColors = DivergingGradient();
    [SerializeField] private FieldView _viewMode = FieldView.Pressure;

    private const float GridAspect = 16f / 9f;
    private const float TunnelHeight = 10f;

    public FluidSim2D Sim { get; private set; }

    private Texture2D _fieldTex, _colorMap;
    private Material _material;
    private GameObject _quad;
    private (Material, Vector2Int, int, int, int) _builtGrid;
    private bool _dirty;
    private Vector2Int _prevGridSize;

    void Awake() => Rebuild();
    void OnEnable() => _slicerController.SectionChanged += RasterizeObstacle;
    void OnDisable() => _slicerController.SectionChanged -= RasterizeObstacle;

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
        var grid = (_tunnelMaterial, _simulationGridSize, _marginInlet, _marginOutlet, _marginWall);
        if (Sim == null || grid != _builtGrid)
        {
            BuildGrid();
            RasterizeObstacle();
        }
        _builtGrid = grid;
        ApplyDisplay();
    }

    void BuildGrid()
    {
        DestroyGrid();
        float cellSize = TunnelHeight / _simulationGridSize.y;
        SetupCamera(Camera.main, TunnelHeight);

        Sim = new FluidSim2D(_marginInlet + _simulationGridSize.x + _marginOutlet, _simulationGridSize.y + 2 * _marginWall, cellSize) { Params = _simulationParams };
        _fieldTex = new Texture2D(Sim.Width, Sim.Height, TextureFormat.RGBAFloat, false) { wrapMode = TextureWrapMode.Clamp };

        _quad = CreateQuad(new Vector2(cellSize * _simulationGridSize.x, TunnelHeight), _tunnelMaterial);
        _material = _quad.GetComponent<MeshRenderer>().material;
        _material.SetTexture("_FieldTex", _fieldTex);
        _material.SetVector("_VisibleST", new Vector4(
            (float)_simulationGridSize.x / Sim.Width, (float)_simulationGridSize.y / Sim.Height,
            (float)_marginInlet / Sim.Width, (float)_marginWall / Sim.Height));
    }

    void ApplyDisplay()
    {
        if (_colorMap != null) Destroy(_colorMap);
        _colorMap = BakeGradient(_pressureColors, Mathf.InverseLerp(_pressureRange.x, _pressureRange.y, 0f));
        _material.SetInteger("_View", (int)_viewMode);
        _material.SetTexture("_ColorMap", _colorMap);
        _material.SetVector("_Range", _pressureRange);
    }

    void RasterizeObstacle()
    {
        var contours = _slicerController.CurrentSection.Contours;
        if (contours == null) return;
        float c = Sim.CellSize / _slicerController.SliceObjectScale();
        var area = new Rect((-_simulationGridSize.x / 2f - _marginInlet) * c, (-_simulationGridSize.y / 2f - _marginWall) * c, Sim.Width * c, Sim.Height * c);
        Sim.SetObstacle(SectionRasterizer.Rasterize(contours, area, Sim.Width, Sim.Height));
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
        Sim.Step(Time.deltaTime);
        _material.SetFloat("_Inflow", Sim.Params.InflowSpeed);
        _material.SetFloat("_Density", Sim.Params.Density);
        _material.SetInteger("_Smooth", _smoothing ? 1 : 0);
        Upload(Sim, _fieldTex);
    }

    void OnDestroy()
    {
        DestroyGrid();
        if (_colorMap != null) Destroy(_colorMap);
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

    static void Upload(FluidSim2D sim, Texture2D tex)
    {
        var px = tex.GetPixelData<Vector4>(0);
        for (int y = 0; y < sim.Height; y++)
            for (int x = 0; x < sim.Width; x++)
            {
                int i = x + y * sim.Width;
                px[i] = new Vector4(sim.VelocityX[i], sim.VelocityY[i], sim.Pressure[i], sim.Solid[x, y] ? 1f : 0f);
            }
        tex.Apply(false);
    }

    // zero = pozycja Cp 0 w zakresie (0..1); trafia na środek gradientu.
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
