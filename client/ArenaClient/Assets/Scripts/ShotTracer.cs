using UnityEngine;

/// <summary>A brief line showing a shot's path, fading out over a fraction of a second.</summary>
public sealed class ShotTracer : MonoBehaviour
{
    private const float Lifetime = 0.15f;

    private static Material _material;
    private LineRenderer _line;
    private Color _color;
    private float _age;

    public static void Spawn(Transform parent, Vector3 from, Vector3 to, Color color)
    {
        var go = new GameObject("Shot");
        go.transform.SetParent(parent, false);
        var tracer = go.AddComponent<ShotTracer>();
        tracer._color = color;

        var line = go.AddComponent<LineRenderer>();
        line.useWorldSpace = false;
        line.positionCount = 2;
        line.SetPosition(0, from);
        line.SetPosition(1, to);
        line.widthMultiplier = 0.06f;
        line.sortingOrder = 3;
        line.material = _material != null ? _material : (_material = new Material(Shader.Find("Sprites/Default")));
        line.startColor = line.endColor = color;
        tracer._line = line;
    }

    private void Update()
    {
        _age += Time.unscaledDeltaTime;
        if (_age >= Lifetime)
        {
            Destroy(gameObject);
            return;
        }

        var faded = _color;
        faded.a *= 1f - _age / Lifetime;
        _line.startColor = _line.endColor = faded;
    }
}
