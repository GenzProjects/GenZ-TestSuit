#if UNITY_IOS
using System.Diagnostics;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEditor.Callbacks;
using Debug = UnityEngine.Debug;

/// <summary>
/// Adds the prebuilt dynamic xcframework pods to the Unity-iPhone app target so they
/// get embedded into the .app (AppLovinSDK, InMobiSDK, YsoNetworkSDK, OMSDK_Appodeal). Without it the app crashes at launch with
/// "Library not loaded: @rpath/AppLovinSDK.framework/AppLovinSDK".
/// Runs after EDM4U generates the Podfile, then re-runs `pod install` if it changed anything.
/// </summary>
public static class AdjustSigSettingScript
{
    [PostProcessBuild(10000)]
    public static void OnPostprocessBuild(BuildTarget target, string path)
    {
        if (target != BuildTarget.iOS) return;

        string podfile = Path.Combine(path, "Podfile");
        if (!File.Exists(podfile)) return;

        string text = File.ReadAllText(podfile);
        if (Regex.IsMatch(text, @"Embed:\s*dynamic xcframeworks|prebuilt dynamic xcframeworks")) return;

        string patched = Regex.Replace(text,
            @"target\s+'Unity-iPhone'\s+do[ \t]*\r?\n(\s*)end",
            "target 'Unity-iPhone' do\n  # Prebuilt dynamic xcframeworks must be embedded in the app bundle\n  pod 'AppLovinSDK', '13.0.1'\n  pod 'InMobiSDK'\n  pod 'YsoNetworkSDK'\n  pod 'OMSDK_Appodeal'\nend");

        if (patched == text)
        {
            Debug.LogWarning("[PodfileEmbed] Could not find empty Unity-iPhone target in Podfile; not patched.");
            return;
        }

        File.WriteAllText(podfile, patched);
        Debug.Log("[PodfileEmbed] Patched Podfile: added dynamic pods to Unity-iPhone. Running pod install...");

        var psi = new ProcessStartInfo("/bin/zsh", "-lc \"pod install\"")
        {
            WorkingDirectory = path,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using (var p = Process.Start(psi))
        {
            string err = p.StandardError.ReadToEnd();
            p.StandardOutput.ReadToEnd();
            p.WaitForExit();
            if (p.ExitCode != 0) Debug.LogError("[PodfileEmbed] pod install failed:\n" + err);
        }
    }
}
#endif
