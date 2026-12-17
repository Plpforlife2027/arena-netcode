using Arena.Shared;
using UnityEngine;

/// <summary>Draws the arena's edge, using the same size the server uses.</summary>
public static class ArenaWalls
{
    public static void Create(Transform parent)
    {
        var go = new GameObject("Arena Walls");
        go.transform.SetParent(parent, false);

        var line = go.AddComponent<LineRenderer>();
        line.useWorldSpace = false;
        line.loop = true;
        line.widthMultiplier = 0.08f;
        line.material = new Material(Shader.Find("Sprites/Default"));
        line.startColor = line.endColor = new Color(1f, 1f, 1f, 0.5f);

        float w = GameConstants.ArenaHalfWidth;
        float h = GameConstants.ArenaHalfHeight;
        line.positionCount = 4;
        line.SetPositions(new[]
        {
            new Vector3(-w, -h, 0f),
            new Vector3(-w, h, 0f),
            new Vector3(w, h, 0f),
            new Vector3(w, -h, 0f),
        });
    }
}
