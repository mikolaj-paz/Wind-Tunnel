using System;
using System.Collections.Generic;
using UnityEngine;

// Odświeża przekrój, gdy płaszczyzna albo obiekt się ruszy, i trzyma jeden obiekt sceny z jego podglądem.
public class SlicerController : MonoBehaviour
{
    [SerializeField] private MeshFilter _objectToSlice;
    [SerializeField] private Transform _planeTransform;
    [SerializeField] private Material _sliceMaterial;

    public MeshFilter ObjectToSlice { get => _objectToSlice; set => _objectToSlice = value; }
    public Transform PlaneTransform => _planeTransform;
    public float DisplayScale { get => _displayScale; set => Set(ref _displayScale, value); }

    public bool GroundMode { get => _groundMode; set => Set(ref _groundMode, value); }

    public float GroundOffset { get => _groundOffset; set => Set(ref _groundOffset, value); }

    public Vector2 GroundOffsetRange
    {
        get
        {
            var (bottom, top) = SectionAboveGround();
            return new Vector2(_minGap - bottom, _tunnelHeight - _minGap - top) / DisplayScale;
        }
    }

    public Section CurrentSection { get; private set; }
    public event Action SectionChanged;

    private float _displayScale = 1f;
    private bool _groundMode = true;
    private float _groundOffset;
    private float _tunnelHeight, _minGap;
    private bool _placementChanged;

    private GameObject _sliceObject;
    private Mesh _cachedMesh;
    private Vector3[] _verts;
    private int[] _tris;

    void Update()
    {
        if (ConsumeTransformChanges()) RebuildSlice();
        else if (_placementChanged) SectionChanged?.Invoke();
        _placementChanged = false;
        if (_sliceObject != null)
        {
            _sliceObject.transform.position = Vector3.up * VerticalShift();
            _sliceObject.transform.localScale = Vector3.one * SliceObjectScale();
        }
    }

    void Set<T>(ref T field, T value)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        _placementChanged = true;
    }

    public void SetTunnel(float height, float minGap) => (_tunnelHeight, _minGap) = (height, minGap);

    public float VerticalShift()
    {
        if (!_groundMode) return 0f;
        var (bottom, top) = SectionAboveGround();
        float lift = ModelFitter.KeepInTunnel(DisplayScale * _groundOffset, bottom, top, _tunnelHeight, _minGap);
        return lift - _tunnelHeight / 2f - SliceObjectScale() * CurrentSection.GroundV;
    }

    (float bottom, float top) SectionAboveGround()
    {
        var s = CurrentSection;
        float k = SliceObjectScale();
        return (k * (s.MinV - s.GroundV), k * (s.MaxV - s.GroundV));
    }

    bool ConsumeTransformChanges()
    {
        var obj = _objectToSlice.transform;
        bool changed = _planeTransform.hasChanged || obj.hasChanged;
        _planeTransform.hasChanged = obj.hasChanged = false;
        return changed;
    }

    public float SliceObjectScale() => DisplayScale / _objectToSlice.transform.lossyScale.x;

    void RebuildSlice()
    {
        DestroySliceObject();
        CurrentSection = SliceCurrentMesh();
        _sliceObject = CreateSliceObject(CurrentSection, _sliceMaterial);
        SectionChanged?.Invoke();
    }

    Section SliceCurrentMesh()
    {
        var mesh = _objectToSlice.sharedMesh;
        CacheMeshData(mesh);
        var plane = new Plane(_planeTransform.forward, _planeTransform.position);
        return MeshSlicer.Slice(_verts, _tris, mesh.bounds, _objectToSlice.transform.localToWorldMatrix, plane, _planeTransform.up);
    }

    void CacheMeshData(Mesh mesh)
    {
        if (mesh == _cachedMesh) return;
        _cachedMesh = mesh;
        _verts = mesh.vertices;
        _tris = mesh.triangles;
    }

    void DestroySliceObject()
    {
        if (_sliceObject == null) return;
        Destroy(_sliceObject.GetComponent<MeshFilter>().sharedMesh);
        Destroy(_sliceObject);
        _sliceObject = null;
    }

    // Obiekt do wyświetlenia w pełnej rozdzielczości (kontury w płaszczyźnie XY sceny 2D).
    static GameObject CreateSliceObject(Section section, Material material)
    {
        var go = new GameObject("Section");
        var col = go.AddComponent<PolygonCollider2D>();
        col.pathCount = section.Contours.Count;
        for (int i = 0; i < section.Contours.Count; i++) col.SetPath(i, section.Contours[i]);
        go.AddComponent<MeshFilter>().sharedMesh = col.CreateMesh(false, false);
        go.AddComponent<MeshRenderer>().sharedMaterial = material;
        return go;
    }
}
