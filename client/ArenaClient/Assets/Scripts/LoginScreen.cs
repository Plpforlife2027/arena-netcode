using System;
using Arena.Shared.Auth;
using UnityEngine;

/// <summary>
/// The log-in form shown before joining: log in, make an account, or play as
/// a guest. Drawn with Unity's simple immediate-mode GUI, like the status line.
/// </summary>
public sealed class LoginScreen
{
    private readonly MonoBehaviour _host;
    private readonly AccountService _accounts;
    private readonly Action<string, string> _loggedIn;
    private readonly Action _playAsGuest;

    private string _username = "";
    private string _password = "";
    private bool _busy;
    private GUIStyle _title, _label, _message;

    /// <param name="loggedIn">Called with the token and username once logged in.</param>
    public LoginScreen(MonoBehaviour host, AccountService accounts, Action<string, string> loggedIn, Action playAsGuest)
    {
        _host = host;
        _accounts = accounts;
        _loggedIn = loggedIn;
        _playAsGuest = playAsGuest;
    }

    /// <summary>Shown under the form: what went wrong, or what is happening.</summary>
    public string Message { get; set; }

    public void SetUsername(string username) => _username = username ?? "";

    public void LogIn(string username, string password) => Submit(username, password, makeAccount: false);

    public void SignUp(string username, string password) => Submit(username, password, makeAccount: true);

    public void Draw()
    {
        _title ??= new GUIStyle(GUI.skin.label) { fontSize = 26, alignment = TextAnchor.MiddleCenter, normal = { textColor = Color.white } };
        _label ??= new GUIStyle(GUI.skin.label) { fontSize = 16, normal = { textColor = Color.white } };
        _message ??= new GUIStyle(GUI.skin.label) { fontSize = 15, wordWrap = true, alignment = TextAnchor.UpperCenter, normal = { textColor = new Color(1f, 0.8f, 0.5f) } };

        const float width = 360f, height = 330f;
        var area = new Rect((Screen.width - width) / 2f, (Screen.height - height) / 2f, width, height);
        GUI.Box(area, GUIContent.none);
        GUILayout.BeginArea(new Rect(area.x + 20, area.y + 16, width - 40, height - 32));

        GUILayout.Label("Arena", _title);
        GUILayout.Space(8);

        GUI.enabled = !_busy;
        GUILayout.Label("Username", _label);
        GUI.SetNextControlName("username");
        _username = GUILayout.TextField(_username, AccountRules.UsernameMaxLength, GUILayout.Height(26));
        GUILayout.Label("Password", _label);
        _password = GUILayout.PasswordField(_password, '•', AccountRules.PasswordMaxLength, GUILayout.Height(26));
        GUILayout.Space(10);

        GUILayout.BeginHorizontal();
        bool enterPressed = Event.current.type == EventType.KeyDown &&
                            (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter);
        if (GUILayout.Button("Log in", GUILayout.Height(30)) || (enterPressed && !_busy))
            Submit(_username, _password, makeAccount: false);
        if (GUILayout.Button("Create account", GUILayout.Height(30)))
            Submit(_username, _password, makeAccount: true);
        GUILayout.EndHorizontal();

        if (GUILayout.Button("Play as guest", GUILayout.Height(26)))
            _playAsGuest();
        GUI.enabled = true;

        GUILayout.Space(8);
        if (!string.IsNullOrEmpty(Message))
            GUILayout.Label(Message, _message);

        GUILayout.EndArea();
    }

    private void Submit(string username, string password, bool makeAccount)
    {
        if (_busy)
            return;

        // Same rules as the service, checked here first for a quick answer.
        string problem = AccountRules.UsernameProblem(username) ?? (makeAccount
            ? AccountRules.PasswordProblem(password)
            : string.IsNullOrEmpty(password) ? "Enter your password." : null);
        if (problem != null)
        {
            Message = problem;
            return;
        }

        _busy = true;
        Message = makeAccount ? "Making your account..." : "Logging in...";

        void Done(AccountService.Result result)
        {
            _busy = false;
            if (!result.Ok)
            {
                Message = result.Error;
                Debug.Log($"[Arena] log-in failed: {result.Error}");
                return;
            }

            _password = ""; // Don't keep it around once it has done its job.
            Message = null;
            _loggedIn(result.Token, result.Username);
        }

        _host.StartCoroutine(makeAccount
            ? _accounts.SignUpAndLogIn(username, password, Done)
            : _accounts.LogIn(username, password, Done));
    }
}
