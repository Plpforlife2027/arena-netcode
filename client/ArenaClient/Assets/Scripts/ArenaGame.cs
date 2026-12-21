using System.Collections.Generic;
using Arena.Client;
using Arena.Shared;
using UnityEngine;
#if ENABLE_INPUT_SYSTEM
using UnityEngine.InputSystem;
#endif

/// <summary>
/// The whole Unity side of the client: reads keys, hands them to
/// <see cref="ArenaClient"/>, and draws players where the server says they are.
/// All networking lives in the Arena.Client library, which is tested outside Unity.
///
/// Command-line options for a built copy (handy for testing):
///   -server 127.0.0.1:9050   which server to join
///   -autoMove right          hold a direction without a keyboard (up/down/left/right),
///                            or "patrol" to bounce between the side walls
///   -quitAfter 10            close after this many seconds
///   -screenshot shot.png     save a screenshot one second before quitting
///   -smoothing off           draw raw server positions (to compare); toggle in game with T
///   -prediction off          draw our own player where the server says, a round trip late; toggle with P
///   -autoFire                aim at the nearest other player and keep firing
///   -api http://127.0.0.1:5080  the account web service
///   -guest                   skip the log-in screen and join as a guest
///   -findMatch               after logging in, search for a match straight away
///   -user name -password pw  log in without typing (testing only: a password on the
///                            command line can be seen by other programs); add
///                            -createAccount to make the account first. Without
///                            -findMatch it joins -server directly, skipping the lobby
/// </summary>
public sealed class ArenaGame : MonoBehaviour
{
    [SerializeField] private string serverHost = "127.0.0.1";
    [SerializeField] private int serverPort = 9050;
    [SerializeField] private string apiUrl = "http://127.0.0.1:5080";

    private readonly Dictionary<int, PlayerView> _views = new Dictionary<int, PlayerView>();
    private readonly List<int> _gone = new List<int>();
    private readonly MotionStats _motion = new MotionStats();
    private ArenaClient _client;
    private bool _smoothing = true;
    private bool _prediction = true;
    private InputFlags _autoMove;
    private bool _patrol;
    private bool _autoFire;
    private float _quitAfter = -1f;
    private string _screenshotPath;
    private float _nextLog;
    private ClientStatus _lastLoggedStatus = ClientStatus.NotStarted;
    private GUIStyle _statusStyle;

    // Log-in: the token goes to the game server, which checks it itself.
    private LoginScreen _login;
    private bool _showLogin = true;
    private string _token = "";
    private string _username;
    private bool _guest;
    private string _autoUser, _autoPassword;
    private bool _autoCreateAccount;

    // The lobby, between logging in and playing; and the server being played on.
    private LobbyScreen _lobby;
    private bool _showLobby;
    private bool _findMatch;
    private string _playHost;
    private int _playPort;

    private void Awake()
    {
        Application.runInBackground = true; // Keep playing when another window has focus.
        ReadCommandLine();
        SetUpCamera();
        ArenaWalls.Create(transform);

        _login = new LoginScreen(this, new AccountService(apiUrl), OnLoggedIn, PlayAsGuest);
        _lobby = new LobbyScreen(this, apiUrl, OnMatched, () => Play(serverHost, serverPort), () => LogOut())
        {
            DirectServer = $"{serverHost}:{serverPort}",
        };
        if (_guest)
            PlayAsGuest();
        else if (_autoUser != null)
        {
            _login.SetUsername(_autoUser);
            if (_autoCreateAccount)
                _login.SignUp(_autoUser, _autoPassword ?? "");
            else
                _login.LogIn(_autoUser, _autoPassword ?? "");
            _autoPassword = null;
        }
    }

    private void OnLoggedIn(string token, string username)
    {
        Debug.Log($"[Arena] logged in as {username}");
        _token = token;
        _username = username;
        _showLogin = false;
        _lobby.SetToken(token);
        _lobby.Username = username;

        if (_autoUser != null && !_findMatch)
        {
            Play(serverHost, serverPort); // Testing shortcut: straight in.
            return;
        }

        _showLobby = true;
        _lobby.Refresh();
        if (_findMatch)
            _lobby.FindMatch();
    }

    private void OnMatched(string host, int port)
    {
        _showLobby = false;
        Play(host, port);
    }

    private void Play(string host, int port)
    {
        _showLobby = false;
        _playHost = host;
        _playPort = port;
        StartClient();
    }

    /// <summary>Leaves the game (if in one) for the lobby; guests have no lobby, so they log out.</summary>
    private void BackToLobby(string message = null)
    {
        if (_username == null)
        {
            LogOut(message);
            return;
        }

        StopClient();
        _showLobby = true;
        _lobby.Refresh();
        _lobby.Message = message;
    }

    private void PlayAsGuest()
    {
        _token = "";
        _username = null;
        _showLogin = false;
        Play(serverHost, serverPort);
    }

    /// <summary>Back to the log-in screen, forgetting the token.</summary>
    private void LogOut(string message = null)
    {
        _lobby.Cancel();
        _showLobby = false;
        StopClient();
        _token = "";
        _username = null;
        _showLogin = true;
        _login.Message = message;
    }

    private void Update()
    {
        HandleTestTimers();
        if (_showLogin || _showLobby || _client == null)
            return;

        if (_client.Status == ClientStatus.Rejected &&
            (_client.RejectReason == Arena.Shared.Protocol.RejectReason.LoginRequired ||
             _client.RejectReason == Arena.Shared.Protocol.RejectReason.BadToken))
        {
            // Retrying with the same token can't work; logging in again can.
            Debug.Log($"[Arena] status: {_client.Status} ({_client.DisconnectReason})");
            LogOut(_client.DisconnectReason);
            return;
        }

        if (_client.Status == ClientStatus.Rejected && _client.RejectReason == Arena.Shared.Protocol.RejectReason.NotReserved)
        {
            Debug.Log($"[Arena] status: {_client.Status} ({_client.DisconnectReason})");
            BackToLobby(_client.DisconnectReason);
            return;
        }

        if (_client.Status == ClientStatus.Disconnected || _client.Status == ClientStatus.Rejected)
        {
            if (WasPressed(KeyR))
                StartClient();
        }

        if (WasPressed(KeyL))
        {
            LogOut();
            return;
        }

        if (WasPressed(KeyM))
        {
            BackToLobby();
            return;
        }

        if (WasPressed(KeyT))
        {
            _smoothing = !_smoothing;
            Debug.Log($"[Arena] smoothing {(_smoothing ? "on" : "off")}");
        }

        if (WasPressed(KeyP))
        {
            _prediction = !_prediction;
            _client.PredictionEnabled = _prediction;
            Debug.Log($"[Arena] prediction {(_prediction ? "on" : "off")}");
        }

        _client.Update(Time.unscaledDeltaTime, ReadInput(), ReadAim());
        SyncViews();
        _motion.Record(_client);
        LogProgress();
    }

    /// <summary>The -screenshot and -quitAfter test options; they work on any screen, log-in included.</summary>
    private void HandleTestTimers()
    {
        if (_screenshotPath != null && _quitAfter > 0f && Time.realtimeSinceStartup >= _quitAfter - 1f)
        {
            ScreenCapture.CaptureScreenshot(_screenshotPath);
            Debug.Log($"[Arena] screenshot saved to {_screenshotPath}");
            _screenshotPath = null;
        }

        if (_quitAfter > 0f && Time.realtimeSinceStartup >= _quitAfter)
        {
            Debug.Log("[Arena] quitAfter reached, closing.");
            Application.Quit();
        }
    }

    private void OnDestroy() => StopClient();

    private void StartClient()
    {
        StopClient();

        _client = new ArenaClient { PredictionEnabled = _prediction };
        _client.ShotFired += OnShotFired;
        _client.HitConfirmed += OnHitConfirmed;
        _client.MatchEnded += results => Debug.Log("[Arena] match over: " + string.Join(", ",
            System.Linq.Enumerable.Select(results.Rows, r => $"{r.Name} {r.Kills}/{r.Deaths}{(r.LeftEarly ? " (left)" : "")}")));
        _client.Connect(_playHost, _playPort, _token);
        Debug.Log($"[Arena] connecting to {_playHost}:{_playPort} as {(_username ?? "a guest")}");
    }

    private void StopClient()
    {
        if (_client == null)
            return;

        _client.Disconnect();
        _client.Dispose();
        _client = null;

        foreach (var view in _views.Values)
            Destroy(view.gameObject);
        _views.Clear();
    }

    /// <summary>Makes the circles on screen match the positions we're drawing this frame.</summary>
    private void SyncViews()
    {
        // Smoothed positions run ~100 ms behind but glide; raw ones are current but jump 30 times a second.
        var positions = _smoothing ? _client.SmoothedPlayers : _client.Players;

        foreach (var pair in positions)
        {
            if (!_views.TryGetValue(pair.Key, out var view))
            {
                view = PlayerView.Create(pair.Key, pair.Key == _client.LocalPlayerId, transform);
                _views.Add(pair.Key, view);
            }

            view.transform.localPosition = new Vector3(pair.Value.X, pair.Value.Y, 0f);
            view.SetHealth(_client.DrawnHealth.TryGetValue(pair.Key, out int health) ? health : Combat.MaxHealth);
            view.SetName(_client.NameOf(pair.Key));
        }

        // Remove anyone we're no longer drawing (left, or not yet reached in the smoothed past).
        _gone.Clear();
        foreach (int id in _views.Keys)
        {
            if (!positions.ContainsKey(id))
                _gone.Add(id);
        }

        foreach (int id in _gone)
        {
            Destroy(_views[id].gameObject);
            _views.Remove(id);
        }
    }

    // ---------- Input ----------

    private InputFlags ReadInput()
    {
        if (_patrol && _client.LocalPlayerId is int me && _client.Players.TryGetValue(me, out var position))
        {
            // Bounce between the side walls so there's always movement to watch.
            float turnAt = GameConstants.ArenaHalfWidth - GameConstants.PlayerRadius - 0.5f;
            if (position.X >= turnAt) _autoMove = InputFlags.Left;
            else if (position.X <= -turnAt) _autoMove = InputFlags.Right;
        }

        var input = _autoMove;
        if (IsHeld(KeyW) || IsHeld(KeyUp)) input |= InputFlags.Up;
        if (IsHeld(KeyS) || IsHeld(KeyDown)) input |= InputFlags.Down;
        if (IsHeld(KeyA) || IsHeld(KeyLeft)) input |= InputFlags.Left;
        if (IsHeld(KeyD) || IsHeld(KeyRight)) input |= InputFlags.Right;

        bool fire = IsHeld(KeySpace) || MouseHeld() || (_autoFire && NearestTarget() != null);
        if (fire) input |= InputFlags.Fire;
        return input;
    }

    /// <summary>Direction to shoot: towards the mouse, or the nearest player with -autoFire.</summary>
    private System.Numerics.Vector2 ReadAim()
    {
        if (_client.LocalPlayerId is not int me || !_client.SmoothedPlayers.TryGetValue(me, out var self))
            return System.Numerics.Vector2.UnitX;

        System.Numerics.Vector2 target;
        if (_autoFire)
        {
            if (NearestTarget() is not System.Numerics.Vector2 nearest)
                return System.Numerics.Vector2.UnitX;
            target = nearest;
        }
        else
        {
            var camera = Camera.main;
            if (camera == null)
                return System.Numerics.Vector2.UnitX;
            var world = camera.ScreenToWorldPoint(MousePosition());
            target = new System.Numerics.Vector2(world.x, world.y);
        }

        var direction = target - self;
        return direction == System.Numerics.Vector2.Zero ? System.Numerics.Vector2.UnitX : System.Numerics.Vector2.Normalize(direction);
    }

    /// <summary>Where the closest living other player is drawn, if any.</summary>
    private System.Numerics.Vector2? NearestTarget()
    {
        if (_client.LocalPlayerId is not int me || !_client.SmoothedPlayers.TryGetValue(me, out var self))
            return null;

        System.Numerics.Vector2? best = null;
        float bestDistance = float.MaxValue;
        foreach (var pair in _client.SmoothedPlayers)
        {
            if (pair.Key == me || !_client.DrawnHealth.TryGetValue(pair.Key, out int health) || health <= 0)
                continue;

            float distance = System.Numerics.Vector2.Distance(self, pair.Value);
            if (distance < bestDistance)
            {
                bestDistance = distance;
                best = pair.Value;
            }
        }

        return best;
    }

    private int LocalKills => _client.LocalPlayerId is int me && _client.Kills.TryGetValue(me, out int kills) ? kills : 0;

    // ---------- Shots ----------

    private void OnShotFired(ShotView shot)
    {
        var color = shot.IsOwn ? Color.white : PlayerView.ColorOf(shot.ShooterId);
        ShotTracer.Spawn(transform, new Vector3(shot.From.X, shot.From.Y, 0f), new Vector3(shot.To.X, shot.To.Y, 0f), color);

        // Other players' hits are already confirmed by the server; show them.
        if (!shot.IsOwn && shot.HitPlayerId != 0 && _views.TryGetValue(shot.HitPlayerId, out var victim))
            victim.Flash();
    }

    private void OnHitConfirmed(int victimId)
    {
        if (_views.TryGetValue(victimId, out var victim))
            victim.Flash();
    }

    // Works with either Unity input setting: the new Input System or the old Input Manager.
    private const int KeyW = 0, KeyA = 1, KeyS = 2, KeyD = 3, KeyUp = 4, KeyDown = 5, KeyLeft = 6, KeyRight = 7, KeyR = 8, KeyT = 9, KeyP = 10, KeySpace = 11, KeyL = 12, KeyM = 13;

#if ENABLE_INPUT_SYSTEM
    private static readonly Key[] Keys = { Key.W, Key.A, Key.S, Key.D, Key.UpArrow, Key.DownArrow, Key.LeftArrow, Key.RightArrow, Key.R, Key.T, Key.P, Key.Space, Key.L, Key.M };
    private static bool IsHeld(int key) => Keyboard.current != null && Keyboard.current[Keys[key]].isPressed;
    private static bool WasPressed(int key) => Keyboard.current != null && Keyboard.current[Keys[key]].wasPressedThisFrame;
    private static bool MouseHeld() => Mouse.current != null && Mouse.current.leftButton.isPressed;
    private static Vector3 MousePosition() => Mouse.current != null ? (Vector3)Mouse.current.position.ReadValue() : Vector3.zero;
#else
    private static readonly KeyCode[] Keys = { KeyCode.W, KeyCode.A, KeyCode.S, KeyCode.D, KeyCode.UpArrow, KeyCode.DownArrow, KeyCode.LeftArrow, KeyCode.RightArrow, KeyCode.R, KeyCode.T, KeyCode.P, KeyCode.Space, KeyCode.L, KeyCode.M };
    private static bool IsHeld(int key) => Input.GetKey(Keys[key]);
    private static bool WasPressed(int key) => Input.GetKeyDown(Keys[key]);
    private static bool MouseHeld() => Input.GetMouseButton(0);
    private static Vector3 MousePosition() => Input.mousePosition;
#endif

    // ---------- Setup ----------

    private void ReadCommandLine()
    {
        string[] args = System.Environment.GetCommandLineArgs();
        for (int i = 0; i < args.Length; i++)
        {
            // Flags like -guest have no value and may come last.
            string value = i + 1 < args.Length ? args[i + 1] : "";
            switch (args[i])
            {
                case "-server":
                    int colon = value.LastIndexOf(':');
                    if (colon > 0 && int.TryParse(value.Substring(colon + 1), out int port))
                    {
                        serverHost = value.Substring(0, colon);
                        serverPort = port;
                    }
                    else
                    {
                        serverHost = value;
                    }
                    break;

                case "-autoMove":
                    _autoMove = value.ToLowerInvariant() switch
                    {
                        "up" => InputFlags.Up,
                        "down" => InputFlags.Down,
                        "left" => InputFlags.Left,
                        "right" => InputFlags.Right,
                        "patrol" => InputFlags.Right,
                        _ => InputFlags.None,
                    };
                    _patrol = value.ToLowerInvariant() == "patrol";
                    break;

                case "-quitAfter":
                    if (float.TryParse(value, System.Globalization.NumberStyles.Float,
                            System.Globalization.CultureInfo.InvariantCulture, out float seconds))
                        _quitAfter = seconds;
                    break;

                case "-api":
                    apiUrl = value;
                    break;

                case "-guest":
                    _guest = true;
                    break;

                case "-user":
                    _autoUser = value;
                    break;

                case "-password":
                    _autoPassword = value;
                    break;

                case "-findMatch":
                    _findMatch = true;
                    break;

                case "-createAccount":
                    _autoCreateAccount = true;
                    break;

                case "-autoFire":
                    _autoFire = true;
                    break;

                case "-screenshot":
                    _screenshotPath = value;
                    break;

                case "-smoothing":
                    _smoothing = value.ToLowerInvariant() != "off";
                    break;

                case "-prediction":
                    _prediction = value.ToLowerInvariant() != "off";
                    break;
            }
        }
    }

    private static void SetUpCamera()
    {
        var camera = Camera.main;
        if (camera == null)
            return;

        camera.orthographic = true;
        // Fit the arena's height plus a margin; wide windows show extra space at the sides.
        camera.orthographicSize = GameConstants.ArenaHalfHeight + 2.2f; // Room above the walls for two status lines.
        camera.transform.position = new Vector3(0f, 0f, -10f);
        camera.clearFlags = CameraClearFlags.SolidColor;
        camera.backgroundColor = new Color(0.07f, 0.07f, 0.1f);
    }

    // ---------- Status ----------

    private void LogProgress()
    {
        if (_client.Status != _lastLoggedStatus)
        {
            _lastLoggedStatus = _client.Status;
            Debug.Log($"[Arena] status: {_client.Status}" +
                      (_client.LocalPlayerId is int id ? $" as player {id}" : "") +
                      (_client.DisconnectReason != null ? $" ({_client.DisconnectReason})" : ""));
        }

        if (Time.realtimeSinceStartup >= _nextLog && _client.LocalPlayerId is int me && _client.Players.TryGetValue(me, out var position))
        {
            _nextLog = Time.realtimeSinceStartup + 1f;
            Debug.Log($"[Arena] tick {_client.LatestTick} | me ({position.X:F2}, {position.Y:F2}) | players {_client.Players.Count} | ping {_client.PingMs} ms" +
                      $" | smoothing {(_smoothing ? "on" : "off")}, buffer {_client.Interpolation.BufferedTicks:F1} ticks, starved frames {_client.Interpolation.StarvedFrames}" +
                      $" | prediction {(_prediction ? "on" : "off")}, unconfirmed inputs {_client.Prediction.PendingInputs}, corrections {_client.Prediction.Corrections} (largest {_client.Prediction.LargestCorrection:F2})" +
                      $" | health {_client.LocalHealth}, kills {(_client.Kills.TryGetValue(me, out int k) ? k : 0)}, shots {_client.ShotsFired}, hits confirmed {_client.HitsConfirmed}");
            Debug.Log($"[Arena] motion: {_motion.TakeSummary()}");
        }
    }

    private void OnGUI()
    {
        if (_showLogin)
        {
            _login.Draw();
            return;
        }

        if (_showLobby)
        {
            _lobby.Draw();
            return;
        }

        if (_client == null)
            return;

        // Rich text for a smaller key-help line. Names are letters, digits and _, so they can't inject tags.
        _statusStyle ??= new GUIStyle(GUI.skin.label) { fontSize = 18, richText = true, normal = { textColor = Color.white } };

        string text = _client.Status switch
        {
            ClientStatus.Connecting => $"Connecting to {_playHost}:{_playPort}...",
            ClientStatus.Joining => "Joining...",
            ClientStatus.Joined => $"{(_client.LocalPlayerId is int me ? _client.NameOf(me) : "")}  |  {MatchText()}  |  health {_client.LocalHealth}  |  kills {LocalKills}  |  ping {_client.PingMs} ms\n" +
                                   $"<size=15>WASD + mouse  |  prediction {(_prediction ? "on" : "off")} (P)  |  smoothing {(_smoothing ? "on" : "off")} (T)  |  {(_username != null ? "lobby (M)  |  " : "")}log out (L)</size>",
            _ => $"{_client.DisconnectReason}  Press R to try again, or L to log out.",
        };

        GUI.Label(new Rect(16, 8, Screen.width - 32, 56), text, _statusStyle);

        if (_client.Status == ClientStatus.Joined && _client.MatchPhase == Arena.Shared.Protocol.MatchPhase.Over && _client.LastResults != null)
            DrawResults(_client.LastResults);
    }

    /// <summary>The match clock for the status line.</summary>
    private string MatchText()
    {
        int seconds = Mathf.CeilToInt(_client.PhaseSecondsLeft);
        return _client.MatchPhase switch
        {
            Arena.Shared.Protocol.MatchPhase.Playing => $"{seconds / 60}:{seconds % 60:00} left",
            Arena.Shared.Protocol.MatchPhase.Over => $"next match in {seconds}",
            _ => "waiting for another player",
        };
    }

    private GUIStyle _boardTitle, _boardRow;
    private Texture2D _boardBackground;

    /// <summary>The results board, shown between matches.</summary>
    private void DrawResults(Arena.Shared.Protocol.MatchResults results)
    {
        _boardTitle ??= new GUIStyle(GUI.skin.label) { fontSize = 24, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } };
        _boardRow ??= new GUIStyle(GUI.skin.label) { fontSize = 17, normal = { textColor = Color.white } };

        const float width = 420f;
        float height = 140f + 30f * results.Rows.Count;
        var area = new Rect((Screen.width - width) / 2f, (Screen.height - height) / 2f, width, height);
        if (_boardBackground == null)
        {
            _boardBackground = new Texture2D(1, 1);
            _boardBackground.SetPixel(0, 0, new Color(0.05f, 0.05f, 0.08f, 1f));
            _boardBackground.Apply();
        }
        GUI.DrawTexture(area, _boardBackground); // Solid, so the game doesn't show through.

        GUILayout.BeginArea(new Rect(area.x + 20, area.y + 12, width - 40, height - 24));
        GUILayout.Label(results.Rated ? "Match over" : "Match ended early – not rated", _boardTitle);
        GUILayout.Space(6);
        Row("", "Player", "Kills", "Deaths");
        for (int i = 0; i < results.Rows.Count; i++)
        {
            var row = results.Rows[i];
            string name = row.Name + (row.LeftEarly ? " (left)" : "") + (row.PlayerId == _client.LocalPlayerId ? "  ◀" : "");
            Row($"{i + 1}.", name, row.Kills.ToString(), row.Deaths.ToString());
        }
        GUILayout.Space(6);
        GUILayout.Label($"Next match in {Mathf.CeilToInt(_client.PhaseSecondsLeft)}", _boardRow);
        GUILayout.EndArea();

        void Row(string place, string player, string kills, string deaths)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(place, _boardRow, GUILayout.Width(30), GUILayout.Height(26));
            GUILayout.Label(player, _boardRow, GUILayout.Width(200), GUILayout.Height(26));
            GUILayout.Label(kills, _boardRow, GUILayout.Width(60), GUILayout.Height(26));
            GUILayout.Label(deaths, _boardRow, GUILayout.Width(60), GUILayout.Height(26));
            GUILayout.EndHorizontal();
        }
    }
}
