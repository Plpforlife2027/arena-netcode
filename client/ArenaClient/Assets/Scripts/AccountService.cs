using System;
using System.Collections;
using System.Text;
using UnityEngine;
using UnityEngine.Networking;

/// <summary>
/// Talks to the web service (src/Arena.Api) to make accounts and log in.
/// Uses Unity's own UnityWebRequest and JsonUtility, so the game needs no
/// extra libraries. Each call is a coroutine that reports back once.
/// </summary>
public sealed class AccountService
{
    [Serializable]
    private sealed class Credentials
    {
        public string username;
        public string password;
    }

    [Serializable]
    private sealed class Session
    {
        public string token;
        public int accountId;
        public string username;
    }

    [Serializable]
    private sealed class Problem
    {
        public string title;
    }

    /// <summary>What a call came back with: a token, or a message to show.</summary>
    public readonly struct Result
    {
        public Result(string token, string username, string error)
        {
            Token = token;
            Username = username;
            Error = error;
        }

        public string Token { get; }
        public string Username { get; }
        public string Error { get; }
        public bool Ok => Error == null;
    }

    private readonly string _baseUrl;

    public AccountService(string baseUrl) => _baseUrl = baseUrl.TrimEnd('/');

    public string BaseUrl => _baseUrl;

    public IEnumerator LogIn(string username, string password, Action<Result> done)
    {
        string error = null;
        Session session = null;
        yield return Post("/sessions", username, password, (status, body) =>
        {
            if (status == 200)
                session = JsonUtility.FromJson<Session>(body);
            else
                error = Describe(status, body, "Couldn't log in.");
        });

        done(session != null && !string.IsNullOrEmpty(session.token)
            ? new Result(session.token, session.username, null)
            : new Result(null, null, error ?? "The service sent an answer we couldn't read."));
    }

    /// <summary>Makes the account, then logs straight in.</summary>
    public IEnumerator SignUpAndLogIn(string username, string password, Action<Result> done)
    {
        string error = null;
        yield return Post("/accounts", username, password, (status, body) =>
        {
            if (status != 201)
                error = Describe(status, body, "Couldn't make the account.");
        });

        if (error != null)
        {
            done(new Result(null, null, error));
            yield break;
        }

        yield return LogIn(username, password, done);
    }

    private IEnumerator Post(string path, string username, string password, Action<long, string> done)
    {
        string json = JsonUtility.ToJson(new Credentials { username = username, password = password });
        using var request = new UnityWebRequest(_baseUrl + path, "POST")
        {
            uploadHandler = new UploadHandlerRaw(Encoding.UTF8.GetBytes(json)),
            downloadHandler = new DownloadHandlerBuffer(),
            timeout = 10,
        };
        request.SetRequestHeader("Content-Type", "application/json");

        yield return request.SendWebRequest();

        if (request.result == UnityWebRequest.Result.ConnectionError)
            done(0, null);
        else
            done(request.responseCode, request.downloadHandler.text);
    }

    private string Describe(long status, string body, string fallback)
    {
        if (status == 0)
            return $"Couldn't reach the account service at {_baseUrl}. Is it running?";

        // Errors come back as JSON "problem details" with a readable title.
        try
        {
            var problem = JsonUtility.FromJson<Problem>(body);
            if (!string.IsNullOrEmpty(problem?.title))
                return problem.title;
        }
        catch (ArgumentException)
        {
            // Not JSON; use the fallback.
        }

        return $"{fallback} (HTTP {status})";
    }
}
