using System;
using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// After logging in: find a match through the web service's matchmaker, or
/// join a server directly.
///
/// Finding a match: POST /queue, then GET /queue once a second until the
/// answer is "matched" with a server's address. Asking each second also tells
/// the matchmaker we're still here; if the game closes, the questions stop
/// and the matchmaker drops us after a few seconds.
/// </summary>
public sealed class LobbyScreen
{
    [Serializable]
    private sealed class QueueStatus
    {
        public string state;
        public double waitedSeconds;
        public int playersSearching;
        public string serverName;
        public string address;
        public int port;
    }

    private readonly MonoBehaviour _host;
    private readonly string _baseUrl;
    private readonly Action<string, int> _matched;
    private readonly Action _playDirect;
    private readonly Action _logOut;

    private string _token;
    private Coroutine _search;
    private QueueStatus _status;
    private GUIStyle _title, _label, _message;

    /// <param name="matched">Called with the server's address and port.</param>
    public LobbyScreen(MonoBehaviour host, string baseUrl, Action<string, int> matched, Action playDirect, Action logOut)
    {
        _host = host;
        _baseUrl = baseUrl.TrimEnd('/');
        _matched = matched;
        _playDirect = playDirect;
        _logOut = logOut;
    }

    public string Username { get; set; }
    public string DirectServer { get; set; }
    public string Message { get; set; }
    public bool Searching => _search != null;

    public void SetToken(string token) => _token = token;

    public void FindMatch()
    {
        if (_search != null)
            return;
        Message = null;
        _status = null;
        _search = _host.StartCoroutine(Search());
    }

    /// <summary>Stops searching and tells the matchmaker (if a search was on).</summary>
    public void Cancel()
    {
        if (_search == null)
            return;
        _host.StopCoroutine(_search);
        _search = null;
        _host.StartCoroutine(Send("DELETE", (_, __) => { }));
        Debug.Log("[Arena] stopped searching");
    }

    private IEnumerator Search()
    {
        Debug.Log("[Arena] searching for a match");
        string method = "POST";
        while (true)
        {
            long code = 0;
            string body = null;
            yield return Send(method, (c, b) => { code = c; body = b; });
            method = "GET";

            if (code == 401)
            {
                Stop("Your log-in has expired. Please log in again.");
                _logOut();
                yield break;
            }

            if (code != 200)
            {
                Message = code == 0 ? $"Can't reach the matchmaker at {_baseUrl}; still trying..." : $"The matchmaker answered {code}; still trying...";
            }
            else
            {
                Message = null;
                _status = JsonUtility.FromJson<QueueStatus>(body);
                if (_status.state == "matched")
                {
                    Debug.Log($"[Arena] matched: {_status.serverName} at {_status.address}:{_status.port}");
                    _search = null;
                    _matched(_status.address, _status.port);
                    yield break;
                }

                if (_status.state == "none")
                    method = "POST"; // Dropped (say the matchmaker restarted): search again.
            }

            yield return new WaitForSecondsRealtime(1f);
        }
    }

    private void Stop(string message)
    {
        _search = null;
        Message = message;
    }

    private IEnumerator Send(string method, Action<long, string> done)
    {
        using var request = new UnityWebRequest(_baseUrl + "/queue", method)
        {
            downloadHandler = new DownloadHandlerBuffer(),
            timeout = 5,
        };
        if (method == "POST")
            request.uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes("{}"));
        request.SetRequestHeader("Content-Type", "application/json");
        request.SetRequestHeader("Authorization", "Bearer " + _token);

        yield return request.SendWebRequest();

        done(request.result == UnityWebRequest.Result.ConnectionError ? 0 : request.responseCode, request.downloadHandler.text);
    }

    public void Draw()
    {
        _title ??= new GUIStyle(GUI.skin.label) { fontSize = 26, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } };
        _label ??= new GUIStyle(GUI.skin.label) { fontSize = 17, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } };
        _message ??= new GUIStyle(GUI.skin.label) { fontSize = 15, wordWrap = true, alignment = TextAnchor.UpperCenter, normal = { textColor = new Color(1f, 0.8f, 0.5f) } };

        const float width = 360f, height = 300f;
        var area = new Rect((Screen.width - width) / 2f, (Screen.height - height) / 2f, width, height);
        GUI.Box(area, GUIContent.none);
        GUILayout.BeginArea(new Rect(area.x + 20, area.y + 16, width - 40, height - 32));

        GUILayout.Label("Arena", _title);
        GUILayout.Label($"Logged in as {Username}", _label);
        GUILayout.Space(12);

        if (Searching)
        {
            int waited = (int)(_status?.waitedSeconds ?? 0);
            int others = Math.Max(0, (_status?.playersSearching ?? 1) - 1);
            GUILayout.Label($"Searching for a match... {waited} s", _label);
            GUILayout.Label(others == 1 ? "1 other player searching" : $"{others} other players searching", _label);
            GUILayout.Space(8);
            if (GUILayout.Button("Cancel", GUILayout.Height(30)))
                Cancel();
        }
        else
        {
            if (GUILayout.Button("Find match", GUILayout.Height(36)))
                FindMatch();
            if (GUILayout.Button($"Play on {DirectServer}", GUILayout.Height(28)))
                _playDirect();
            if (GUILayout.Button("Log out", GUILayout.Height(28)))
                _logOut();
        }

        GUILayout.Space(8);
        if (!string.IsNullOrEmpty(Message))
            GUILayout.Label(Message, _message);

        GUILayout.EndArea();
    }
}
