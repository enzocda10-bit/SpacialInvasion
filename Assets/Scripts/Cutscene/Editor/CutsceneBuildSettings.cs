using System.Collections.Generic;
using System.IO;
using UnityEditor;

/// <summary>
/// Garante que a cena Cutscene esteja no Build Settings, logo depois do Menu,
/// para o SceneManager.LoadScene("Cutscene") funcionar no editor e na build.
/// </summary>
[InitializeOnLoad]
internal static class CutsceneBuildSettings
{
    private const string CutscenePath = "Assets/Scenes/Cutscene.unity";

    static CutsceneBuildSettings()
    {
        EditorApplication.delayCall += Ensure;
    }

    private static void Ensure()
    {
        if (!File.Exists(CutscenePath)) return;

        var scenes = new List<EditorBuildSettingsScene>(EditorBuildSettings.scenes);
        foreach (EditorBuildSettingsScene s in scenes)
        {
            if (s.path == CutscenePath) return;
        }

        int index = scenes.FindIndex(s => s.path.EndsWith("/Menu.unity"));
        scenes.Insert(index >= 0 ? index + 1 : scenes.Count, new EditorBuildSettingsScene(CutscenePath, true));
        EditorBuildSettings.scenes = scenes.ToArray();
    }
}
