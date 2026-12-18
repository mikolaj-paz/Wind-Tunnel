using UnityEngine;

[System.Serializable]
public class SimParams
{
    [Min(0.01f)]
    public float InflowSpeed = 5f;

    public SimParams Clone() => (SimParams)MemberwiseClone();
}
