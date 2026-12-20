using System.IO;
using UnityEditor;
using UnityEditor.SceneManagement;
using UnityEngine;

/// <summary>
/// Builds the scene and Windows player from code, so the project can be set
/// up and built from the command line (or the Arena menu) without clicking around.
/// </summary>
public static class ArenaProjectSetup
{
    private const string ScenePath = "Assets/Scenes/Main.unity";
    private const string BuildPath = "Build/ArenaClient.exe";

    [MenuItem("Arena/Create Main Scene")]
    public static void CreateScene()
    {
        Directory.CreateDirectory("Assets/Scenes");
        var scene = EditorSceneManager.NewScene(NewSceneSetup.EmptyScene, NewSceneMode.Single);

        var cameraObject = new GameObject("Main Camera") { tag = "MainCamera" };
        var camera = cameraObject.AddComponent<Camera>();
        camera.orthographic = true;
        cameraObject.transform.position = new Vector3(0f, 0f, -10f);

        new GameObject("Arena").AddComponent<ArenaGame>();

        EditorSceneManager.SaveScene(scene, ScenePath);
        EditorBuildSettings.scenes = new[] { new EditorBuildSettingsScene(ScenePath, true) };

        PlayerSettings.companyName = "Arena Netcode";
        PlayerSettings.productName = "Arena Client";
        PlayerSettings.runInBackground = true; // Two copies on one PC must both keep running.
        PlayerSettings.visibleInBackground = true;
        PlayerSettings.fullScreenMode = FullScreenMode.Windowed;
        PlayerSettings.defaultScreenWidth = 960;
        PlayerSettings.defaultScreenHeight = 600;
        PlayerSettings.resizableWindow = true;
        PlayerSettings.allowFullscreenSwitch = true;
        AssetDatabase.SaveAssets();

        Debug.Log($"[Arena] created {ScenePath}");
    }

    [MenuItem("Arena/Build Windows Player")]
    public static void BuildWindows()
    {
        if (!File.Exists(ScenePath))
            CreateScene();

        // The local web service is plain http://. Unity refuses that unless
        // allowed. (Step 4 puts the service behind HTTPS.)
        PlayerSettings.insecureHttpOption = InsecureHttpOption.AlwaysAllowed;

        var report = BuildPipeline.BuildPlayer(new BuildPlayerOptions
        {
            scenes = new[] { ScenePath },
            locationPathName = BuildPath,
            target = BuildTarget.StandaloneWindows64,
            options = BuildOptions.None,
        });

        Debug.Log($"[Arena] build {report.summary.result}: {report.summary.totalErrors} errors, {report.summary.totalSize / 1024 / 1024} MB, {BuildPath}");

        if (Application.isBatchMode)
            EditorApplication.Exit(report.summary.result == UnityEditor.Build.Reporting.BuildResult.Succeeded ? 0 : 1);
    }
}
