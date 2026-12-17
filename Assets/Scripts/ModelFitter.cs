using UnityEngine;

// Dopasowanie obiektu do płaszczyzny przekroju. Wszystko w przestrzeni lokalnej rodzica płaszczyzny.
public static class ModelFitter
{
    public static Vector3 FitToPlane(Transform obj, Vector3[] verts, Transform plane, Vector3 center, float sizeRatio)
    {
        obj.localScale *= ScaleToFit(BoundsInPlaneSpace(obj, verts, plane), sizeRatio * PlaneSize(plane));
        var fitted = BoundsInPlaneSpace(obj, verts, plane);
        obj.position += PlaneSpaceToWorld(plane).MultiplyVector(center - fitted.center);
        return fitted.extents;
    }

    public static float PlaneSize(Transform plane)
    {
        var quad = plane.GetComponent<MeshFilter>().sharedMesh.bounds.size;
        var s = plane.localScale;
        return Mathf.Min(quad.x * s.x, quad.y * s.y);
    }

    public static float ScaleToFit(Bounds bounds, float targetSize)
    {
        float diameter = bounds.size.magnitude;
        return diameter > 0f ? targetSize / diameter : 1f;
    }

    public static float KeepInTunnel(float lift, float bottom, float top, float height, float gap) =>
        top - bottom <= height - 2f * gap
            ? Mathf.Clamp(lift, gap - bottom, height - gap - top)
            : (height - bottom - top) / 2f;

    public static Bounds BoundsInPlaneSpace(Transform obj, Vector3[] verts, Transform plane) =>
        BoundsOf(verts, WorldToPlaneSpace(plane) * obj.localToWorldMatrix);

    // Zakres wzdłuż normalnej płaszczyzny (jej lokalne Z) względem center. Po wierzchołkach, bo AABB obróconego modelu wystaje poza niego.
    public static Vector2 RangeAlongNormal(Transform obj, Vector3[] verts, Transform plane, Vector3 center)
    {
        var toPlane = Quaternion.Inverse(plane.localRotation);
        var b = BoundsOf(verts, Matrix4x4.Rotate(toPlane) * WorldToPlaneSpace(plane) * obj.localToWorldMatrix);
        float c = (toPlane * center).z;
        return new Vector2(b.min.z - c, b.max.z - c);
    }

    public static Bounds BoundsOf(Vector3[] verts, Matrix4x4 m)
    {
        var b = new Bounds(m.MultiplyPoint3x4(verts[0]), Vector3.zero);
        foreach (var v in verts) b.Encapsulate(m.MultiplyPoint3x4(v));
        return b;
    }

    static Matrix4x4 WorldToPlaneSpace(Transform plane) => plane.parent ? plane.parent.worldToLocalMatrix : Matrix4x4.identity;
    static Matrix4x4 PlaneSpaceToWorld(Transform plane) => plane.parent ? plane.parent.localToWorldMatrix : Matrix4x4.identity;
}
