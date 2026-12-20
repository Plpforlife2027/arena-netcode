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
    private static Sprite _square;

    private SpriteRenderer[] _renderers;
    private Transform _healthFill;
    private GameObject _healthBar;
    private float _flash;

    public static Color ColorOf(int playerId) => Colors[(playerId - 1) % Colors.Length];

    /// <summary>Shows health as a bar above the player, and fades the player out while dead.</summary>
    public void SetHealth(int health)
    {
        float fraction = Mathf.Clamp01(health / (float)Combat.MaxHealth);
        _healthFill.localScale = new Vector3(fraction, 1f, 1f);
        _healthFill.localPosition = new Vector3((fraction - 1f) / 2f, 0f, 0f);
        _healthBar.SetActive(health > 0 && health < Combat.MaxHealth);

        float alpha = health > 0 ? 1f : 0.2f;
        foreach (var r in _renderers)
        {
            var c = r.color;
            c.a = alpha;
            r.color = c;
        }
    }

    private TextMesh _nameLabel;
    private string _name;

    /// <summary>Shows the player's name under their circle.</summary>
    public void SetName(string name)
    {
        if (name == _name)
            return;
        _name = name;

        if (_nameLabel == null)
        {
            var label = new GameObject("Name");
            label.transform.SetParent(transform, false);
            label.transform.localPosition = new Vector3(0f, -(GameConstants.PlayerRadius + 0.3f), 0f);

            _nameLabel = label.AddComponent<TextMesh>();
            _nameLabel.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            _nameLabel.GetComponent<MeshRenderer>().material = _nameLabel.font.material;
            _nameLabel.GetComponent<MeshRenderer>().sortingOrder = 6;
            _nameLabel.fontSize = 48;          // Rendered big, then scaled down, so it stays sharp.
            _nameLabel.characterSize = 0.08f;
            _nameLabel.anchor = TextAnchor.UpperCenter;
            _nameLabel.alignment = TextAlignment.Center;
            _nameLabel.color = new Color(1f, 1f, 1f, 0.85f);
        }

        _nameLabel.text = name;
    }

    /// <summary>Briefly enlarges the player, to show they were hit.</summary>
    public void Flash() => _flash = 0.12f;

    private void Update()
    {
        if (_flash <= 0f)
            return;

        _flash -= Time.unscaledDeltaTime;
        transform.localScale = Vector3.one * (_flash > 0f ? 1.15f : 1f);
    }

    public static PlayerView Create(int playerId, bool isLocal, Transform parent)
    {
        var go = new GameObject(isLocal ? $"Player {playerId} (you)" : $"Player {playerId}");
        go.transform.SetParent(parent, false);
        var view = go.AddComponent<PlayerView>();
        CreateHealthBar(view, go.transform);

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
        renderer.color = ColorOf(playerId);
        renderer.sortingOrder = 2;

        // The body and ring fade when dead; the health bar keeps its own colors.
        view._renderers = System.Array.FindAll(go.GetComponentsInChildren<SpriteRenderer>(true),
            r => !r.transform.IsChildOf(view._healthBar.transform));
        view.SetHealth(Combat.MaxHealth);
        return view;
    }

    private static void CreateHealthBar(PlayerView view, Transform parent)
    {
        var bar = new GameObject("Health");
        bar.transform.SetParent(parent, false);
        bar.transform.localPosition = new Vector3(0f, GameConstants.PlayerRadius + 0.25f, 0f);
        bar.transform.localScale = new Vector3(1f, 0.12f, 1f);

        var back = new GameObject("Back");
        back.transform.SetParent(bar.transform, false);
        var backRenderer = back.AddComponent<SpriteRenderer>();
        backRenderer.sprite = Square();
        backRenderer.color = new Color(0f, 0f, 0f, 0.6f);
        backRenderer.sortingOrder = 4;

        var fill = new GameObject("Fill");
        fill.transform.SetParent(bar.transform, false);
        var fillRenderer = fill.AddComponent<SpriteRenderer>();
        fillRenderer.sprite = Square();
        fillRenderer.color = new Color(0.4f, 0.9f, 0.4f);
        fillRenderer.sortingOrder = 5;

        view._healthBar = bar;
        view._healthFill = fill.transform;
    }

    /// <summary>A plain white square one unit wide.</summary>
    private static Sprite Square()
    {
        if (_square != null)
            return _square;

        var texture = new Texture2D(4, 4, TextureFormat.RGBA32, false);
        var pixels = new Color32[16];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = new Color32(255, 255, 255, 255);
        texture.SetPixels32(pixels);
        texture.Apply();
        _square = Sprite.Create(texture, new Rect(0, 0, 4, 4), new Vector2(0.5f, 0.5f), 4);
        return _square;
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
