using Arena.Shared;
using UnityEngine;

/// <summary>Draws one player as a colored circle. Your own player gets a white ring.</summary>
public sealed class PlayerView : MonoBehaviour
{
    private static readonly Color[] Colors =
    {
        new Color(0.30f, 0.69f, 1.00f), // blue
        new Color(1.00f, 0.42f, 0.42f), // red
        new Color(0.45f, 0.86f, 0.45f), // green
        new Color(1.00f, 0.80f, 0.30f), // yellow
    };

    private static Sprite _circle;

    public static PlayerView Create(int playerId, bool isLocal, Transform parent)
    {
        var go = new GameObject(isLocal ? $"Player {playerId} (you)" : $"Player {playerId}");
        go.transform.SetParent(parent, false);
        var view = go.AddComponent<PlayerView>();

        float diameter = GameConstants.PlayerRadius * 2f;

        if (isLocal)
        {
            var ring = new GameObject("Ring");
            ring.transform.SetParent(go.transform, false);
            ring.transform.localScale = Vector3.one * (diameter + 0.2f);
            var ringRenderer = ring.AddComponent<SpriteRenderer>();
            ringRenderer.sprite = Circle();
            ringRenderer.color = Color.white;
            ringRenderer.sortingOrder = 1;
        }

        var body = new GameObject("Body");
        body.transform.SetParent(go.transform, false);
        body.transform.localScale = Vector3.one * diameter;
        var renderer = body.AddComponent<SpriteRenderer>();
        renderer.sprite = Circle();
        renderer.color = Colors[(playerId - 1) % Colors.Length];
        renderer.sortingOrder = 2;

        return view;
    }

    /// <summary>A smooth white circle one unit wide, made in code so the project needs no art files.</summary>
    private static Sprite Circle()
    {
        if (_circle != null)
            return _circle;

        const int size = 128;
        var texture = new Texture2D(size, size, TextureFormat.RGBA32, false)
        {
            filterMode = FilterMode.Bilinear,
            wrapMode = TextureWrapMode.Clamp,
        };

        float center = (size - 1) / 2f;
        float radius = size / 2f;
        var pixels = new Color32[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                float distance = Mathf.Sqrt((x - center) * (x - center) + (y - center) * (y - center));
                byte alpha = (byte)(Mathf.Clamp01(radius - distance) * 255f); // 1-pixel soft edge
                pixels[y * size + x] = new Color32(255, 255, 255, alpha);
            }
        }

        texture.SetPixels32(pixels);
        texture.Apply();
        _circle = Sprite.Create(texture, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), size);
        return _circle;
    }
}
