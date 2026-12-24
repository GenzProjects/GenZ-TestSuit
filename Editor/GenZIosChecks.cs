// GenZ-TestSuit-v1.4.2
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using ClassInfo = GenZ.TestSuit.GenZSourceModel.ClassInfo;
using MethodInfo = GenZ.TestSuit.GenZSourceModel.MethodInfo;

namespace GenZ.TestSuit
{
    // iOS build target only: the studio's iOS SDK versions, the pods Adjust's on-device measurement (ODM) needs, the CocoaPods /
    // Swift Package setup and the iOS Player Settings. Reads files only, like the rest of GenZIntegrationChecks.
    public static partial class GenZIntegrationChecks
    {
        const string SectionIosVersions = "SDK · iOS SDK versions";
        const string SectionIosPods = "SDK · iOS dependencies (CocoaPods, Swift packages)";
        const string SectionIosPlayer = "Player Settings (iOS)";
        const string GvhSettings = "ProjectSettings/GvhProjectSettings.xml";

        static readonly Regex SwiftPackageTag = new Regex(@"<remoteSwiftPackage\b([^>]*)>", RegexOptions.IgnoreCase);
        static readonly Regex SwiftProductTag = new Regex(@"<swiftPackage\b[^>]*\bname\s*=\s*""([^""]+)""", RegexOptions.IgnoreCase);

        static void RunIos(TestReport report, IntegrationSettings s, string projectSettings)
        {
            CheckIosSdkVersions(report.Section(SectionIosVersions, TestStage.Integration), s);
            CheckIosPods(report.Section(SectionIosPods, TestStage.Integration), s);
            CheckIosPlayer(report.Section(SectionIosPlayer, TestStage.Integration), s, projectSettings);
        }

        // ================================================================= versions

        /// <summary>Dotted version compared number by number (9.10 is newer than 9.5). A range prefix ("~> ") is ignored.</summary>
        internal static int CompareSdkVersions(string a, string b)
        {
            var x = VersionParts(a);
            var y = VersionParts(b);
            for (int i = 0; i < Math.Max(x.Count, y.Count); i++)
            {
                int d = (i < x.Count ? x[i] : 0).CompareTo(i < y.Count ? y[i] : 0);
                if (d != 0) return d;
            }
            return 0;
        }

        static List<int> VersionParts(string v) =>
            Regex.Match(v ?? "", @"\d+(?:\.\d+)*").Value.Split('.').Where(p => p.Length > 0).Select(p => int.TryParse(p, out var n) ? n : int.MaxValue).ToList();

        // Every place that states the installed version of an SDK. More than one version = a half-finished update.
        static List<Found> InstalledVersions(string sdk)
        {
            var list = new List<Found>();
            void Manifests(string prefix)
            {
                foreach (var f in Directory.GetFiles("Assets", prefix + "_version-*_manifest.txt", SearchOption.AllDirectories).Select(Norm))
                    list.Add(new Found { key = sdk, version = Regex.Match(Path.GetFileName(f), @"_version-(.+)_manifest").Groups[1].Value, where = f, line = 1 });
            }
            string upm = null;
            switch (Regex.Replace(sdk, @"\W", "").ToLowerInvariant())
            {
                case "firebase": Manifests("Firebase*"); upm = @"com\.google\.firebase\.\w+"; break;
                case "edm": Manifests("external-dependency-manager"); upm = @"com\.(?:google|unity)\.external-dependency-manager"; break;
                case "googlemobileads": Manifests("GoogleMobileAds"); upm = @"com\.google\.ads\.mobile"; break;
                case "adjust":
                    foreach (var f in Directory.GetFiles("Assets", "package.json", SearchOption.AllDirectories).Select(Norm))
                    {
                        var json = Read(f) ?? "";
                        if (JsonString(json, "name") == "com.adjust.sdk")
                            list.Add(new Found { key = sdk, version = JsonString(json, "version"), where = f, line = LineOf(json, "\"version\"") });
                    }
                    upm = @"com\.adjust\.sdk";
                    break;
                case "applovinmax":
                    foreach (var f in Directory.GetFiles("Assets", "MaxSdk.cs", SearchOption.AllDirectories).Select(Norm))
                    {
                        var code = Read(f) ?? "";
                        var m = Regex.Match(code, @"\bstring\s+_version\s*=\s*""([^""]+)""");
                        if (m.Success) list.Add(new Found { key = sdk, version = m.Groups[1].Value, where = f, line = LineAt(code, m.Index) });
                    }
                    upm = @"com\.applovin\.mediation\.ads";
                    break;
                default: return null;
            }
            // Installed as a Unity package instead of a .unitypackage.
            var manifest = Read("Packages/manifest.json") ?? "";
            foreach (Match m in Regex.Matches(manifest, @"""" + upm + @"""\s*:\s*""([^""]*)"""))
                list.Add(new Found { key = sdk, version = Regex.Match(m.Groups[1].Value, @"\d+(?:\.\d+)+").Value, where = "Packages/manifest.json", line = LineAt(manifest, m.Index) });
            return list;
        }

        static void CheckIosSdkVersions(ReportSection sec, IntegrationSettings s)
        {
            foreach (var entry in (s.iosSdkVersions ?? new string[0]).Where(e => !string.IsNullOrWhiteSpace(e)))
            {
                var p = entry.Split('|');
                var name = p[0].Trim();
                var rule = p.Length > 1 ? p[1].Trim() : "";
                bool minimum = rule.StartsWith(">=");
                var want = rule.TrimStart('>', '=', ' ');
                var found = InstalledVersions(name);
                if (found == null || VersionParts(want).Count == 0)
                {
                    sec.Add(name + " version", CheckStatus.Warn, entry, "Can't check this entry of config integration.iosSdkVersions: use '<SDK>|<version>' or '<SDK>|>=<version>' "
                                                                       + "with Firebase, Adjust, EDM, Google Mobile Ads or AppLovin MAX");
                    continue;
                }
                string need = minimum ? want + " or newer" : want;
                if (found.Count == 0)
                {
                    sec.Add(name + " version", CheckStatus.Fail, "not found", $"iOS builds need {name} {need}, but no installed version was found: import the SDK");
                    continue;
                }
                var versions = found.Select(f => f.version).Distinct().ToList();
                if (versions.Count > 1)
                {
                    sec.Add(name + " version", CheckStatus.Fail, string.Join(" + ", versions),
                        $"Several versions are installed together ({string.Join(", ", found.Select(f => f.where).Distinct())}): files of an old version were left behind. Remove them, keep {need}",
                        found[0].where, found[0].line);
                    continue;
                }
                var at = found[0];
                if (at.version.Length == 0)
                {
                    sec.Add(name + " version", CheckStatus.Warn, "unknown", $"{at.where} doesn't state a version number: check by hand that it's {need}", at.where, at.line);
                    continue;
                }
                int cmp = CompareSdkVersions(at.version, want);
                var status = cmp < 0 ? CheckStatus.Fail : cmp > 0 && !minimum ? CheckStatus.Warn : CheckStatus.Pass;
                sec.Add(name + " version", status, at.version,
                    status == CheckStatus.Pass ? $"iOS builds need {need}"
                    : cmp < 0 ? $"Older than the {need} the studio's iOS builds need: update {name}"
                    : $"Newer than {want}, the version the studio's iOS builds use. Go back to {want}, or raise it in config integration.iosSdkVersions if the studio moved to {at.version}",
                    at.where, at.line);
            }
        }

        // ================================================================= pods and Swift packages

        static void CheckIosPods(ReportSection sec, IntegrationSettings s)
        {
            var pods = FindIosPods();

            // 1. Pods a given Dependencies.xml must list (Adjust's ODM pods).
            var adjust = InstalledVersions("Adjust").Select(f => f.version).FirstOrDefault(v => v.Length > 0);
            foreach (var group in (s.iosRequiredPods ?? new string[0]).Select(e => e.Split('|')).Where(p => p.Length >= 2).GroupBy(p => p[0].Trim()))
            {
                var file = FindAsset(group.Key);
                if (file == null)
                {
                    sec.Add(group.Key, CheckStatus.Fail, "missing", $"Assets/{group.Key} doesn't exist, so the iOS build gets none of its pods: {string.Join(", ", group.Select(p => p[1].Trim()))}. Reimport the SDK");
                    continue;
                }
                foreach (var p in group)
                {
                    string pod = p[1].Trim(), want = p.Length > 2 ? p[2].Trim() : "";
                    var line = $"<iosPod name=\"{pod}\" version=\"{want}\" minTargetSdk=\"12.0\"/>";
                    var hit = pods.FirstOrDefault(f => f.where == file && f.key == pod);
                    if (hit == null)
                    {
                        // e.g. the plain "Adjust" pod where "Adjust/AdjustGoogleOdm" is needed.
                        var plain = pod.Contains("/") ? pods.FirstOrDefault(f => f.where == file && f.key == pod.Substring(0, pod.IndexOf('/'))) : null;
                        sec.Add("Pod · " + pod, CheckStatus.Fail, "missing",
                            plain != null ? $"The file lists the plain \"{plain.key}\" pod, which has no on-device measurement. Replace that line with {line}"
                                          : $"Not in {file}: add {line} inside <iosPods>",
                            file, plain?.line ?? 1);
                        continue;
                    }
                    bool isAdjust = pod.StartsWith("Adjust/", StringComparison.Ordinal);
                    if (want.Length > 0 && (hit.version.Length == 0 || CompareSdkVersions(hit.version, want) < 0))
                        sec.Add("Pod · " + pod, CheckStatus.Fail, hit.version.Length == 0 ? "no version" : hit.version, $"iOS builds need {want} or newer: {line}", file, hit.line);
                    else if (isAdjust && adjust != null && CompareSdkVersions(hit.version, adjust) != 0)
                        sec.Add("Pod · " + pod, CheckStatus.Fail, $"{hit.version} ≠ Adjust {adjust}",
                            $"The pod and Adjust's Unity SDK ({adjust}) are different releases: set this pod's version to {adjust}", file, hit.line);
                    else
                        sec.Add("Pod · " + pod, CheckStatus.Pass, hit.version, "Listed in " + file, file, hit.line);
                }
            }

            // 2. One version per pod: CocoaPods can't resolve two.
            var clashes = pods.Where(f => f.version.Length > 0).GroupBy(f => f.key).Where(g => g.Select(f => f.version).Distinct().Count() > 1).ToList();
            foreach (var g in clashes)
                sec.Add("One version · " + g.Key, CheckStatus.Fail, string.Join(" + ", g.Select(f => f.version).Distinct()),
                    $"Requested at different versions by {string.Join(", ", g.Select(f => f.where + ":" + f.line))}: pod install can't resolve both", g.First().where, g.First().line);
            if (clashes.Count == 0)
                sec.Add("One version per pod", CheckStatus.Pass, pods.Count + " pods", "No pod is requested at two versions");

            // 3. MAX's Google adapters are built for one Google Mobile Ads iOS SDK, which the AdMob plugin also pins.
            var gma = pods.FirstOrDefault(f => f.key == "Google-Mobile-Ads-SDK" && f.version.Length > 0);
            if (gma != null)
                foreach (var a in pods.Where(f => f.key == "AppLovinMediationGoogleAdapter" || f.key == "AppLovinMediationGoogleAdManagerAdapter"))
                {
                    var sdk = string.Join(".", VersionParts(a.version).Take(3)); // adapter 11.13.0.0 = SDK 11.13.0
                    bool ok = PodAllows(gma.version, sdk);
                    sec.Add($"{a.key} fits Google Mobile Ads", ok ? CheckStatus.Pass : CheckStatus.Fail, $"{sdk} / {gma.version}",
                        ok ? $"The adapter's Google SDK {sdk} is allowed by {gma.where}"
                           : $"The adapter {a.version} needs Google-Mobile-Ads-SDK {sdk}, but {gma.where} asks for {gma.version}: pod install fails. Install the adapter version made for {gma.version}",
                        a.where, a.line);
                }

            // 4. Swift packages (Firebase 14) and the resolver settings.
            var gvh = Read(GvhSettings) ?? "";
            bool Off(string key) => Regex.IsMatch(gvh, @"name=""Google\.IOSResolver\." + key + @"""\s+value=""False""", RegexOptions.IgnoreCase);
            var swift = new List<string>();
            foreach (var file in Directory.GetFiles("Assets", "*Dependencies.xml", SearchOption.AllDirectories).Select(Norm))
            {
                var xml = XmlComment.Replace(Read(file) ?? "", "");
                if (SwiftPackageTag.IsMatch(xml) && !IosPodTag.IsMatch(xml)) swift.AddRange(SwiftProductTag.Matches(xml).Cast<Match>().Select(m => m.Groups[1].Value));
            }
            if (swift.Count > 0)
            {
                bool off = Off("SwiftPackageManagerEnabled");
                sec.Add("Swift Package Manager", off ? CheckStatus.Fail : CheckStatus.Pass, off ? "off" : "not turned off",
                    off ? $"Off in the iOS Resolver settings, but these come only as Swift packages: {string.Join(", ", swift.Distinct())}. The Xcode build stops with missing symbols. "
                          + "Turn it on in Assets → External Dependency Manager → iOS Resolver → Settings"
                        : "Added to the Xcode project by EDM (1.2.187 and newer): " + string.Join(", ", swift.Distinct()), GvhSettings, 1);
            }
            bool podsOff = Off("PodfileEnabled");
            sec.Add("Podfile generation", podsOff ? CheckStatus.Fail : CheckStatus.Pass, podsOff ? "off" : "not turned off",
                podsOff ? "Off in the iOS Resolver settings: no Podfile is written, so none of the ad SDK pods are installed" : "EDM writes the Podfile on iOS builds", GvhSettings, 1);
            if (Off("PodfileAlwaysAddMainTarget"))
                sec.Add("Podfile main target", CheckStatus.Fail, "off", "\"Always add the main target to Podfile\" is off in the iOS Resolver settings: the Podfile has no Unity-iPhone target, "
                                                                        + "so the dynamic frameworks (AppLovinSDK…) can't be embedded and the app crashes at launch", GvhSettings, 1);

            // 5. Firebase's native iOS library for each module, exactly once (an old .a next to the new .xcframework = duplicate symbols).
            const string native = "Assets/Plugins/iOS/Firebase";
            if (Directory.Exists("Assets/Firebase"))
                foreach (var module in s.firebaseModules ?? new string[0])
                {
                    var lib = native + "/libFirebaseCpp" + module.Substring(module.LastIndexOf('.') + 1);
                    bool framework = Directory.Exists(lib + ".xcframework"), archive = File.Exists(lib + ".a");
                    sec.Add($"{module} iOS library", framework != archive ? CheckStatus.Pass : CheckStatus.Fail, framework && archive ? "two copies" : framework || archive ? "found" : "missing",
                        framework && archive ? $"{lib}.a (old Firebase) and {lib}.xcframework (new) are both there: the Xcode build stops with duplicate symbols. Delete the .a"
                        : framework || archive ? lib + (framework ? ".xcframework" : ".a") : $"{lib}.xcframework (or .a) is missing: reimport the Firebase package with its iOS files");
                }
        }

        /// <summary>CocoaPods requirement: "~> 11.13.0" allows 11.13.x from .0 on, a plain version only itself.</summary>
        static bool PodAllows(string requirement, string version)
        {
            int cmp = CompareSdkVersions(version, requirement);
            if (requirement.TrimStart().StartsWith(">")) return cmp >= 0;
            if (!requirement.TrimStart().StartsWith("~>")) return cmp == 0;
            var want = VersionParts(requirement);
            return cmp >= 0 && VersionParts(version).Take(want.Count - 1).SequenceEqual(want.Take(want.Count - 1));
        }

        /// <summary>Assets/&lt;path&gt;, or the same path under another folder (an SDK moved inside Assets). Null when missing.</summary>
        static string FindAsset(string path)
        {
            path = Norm(path).Trim('/');
            if (File.Exists("Assets/" + path)) return "Assets/" + path;
            return Directory.GetFiles("Assets", Path.GetFileName(path), SearchOption.AllDirectories).Select(Norm)
                .FirstOrDefault(f => f.EndsWith("/" + path, StringComparison.OrdinalIgnoreCase));
        }

        // A custom network (AdSurge, Helix) has no known pod: its own Dependencies.xml, found by its Android package, says whether
        // the iOS build gets it. Returns true when it does.
        static bool CheckCustomNetworkIos(ReportSection sec, AdapterEntry e)
        {
            foreach (var file in Directory.GetFiles("Assets", "*Dependencies.xml", SearchOption.AllDirectories).Select(Norm))
            {
                var xml = XmlComment.Replace(Read(file) ?? "", m => Regex.Replace(m.Value, "[^\n]", " "));
                var spec = SpecRegex.Matches(xml).Cast<Match>().FirstOrDefault(m => m.Groups[1].Value.Trim().StartsWith(e.android + ":", StringComparison.OrdinalIgnoreCase));
                if (e.android.Length == 0 || spec == null) continue;
                var ios = IosPodTag.Matches(xml).Cast<Match>()
                    .Select(m => Regex.Match(m.Value, @"\bname\s*=\s*""([^""]+)""").Groups[1].Value + " " + Regex.Match(m.Value, @"\bversion\s*=\s*""([^""]+)""").Groups[1].Value)
                    .Concat(SwiftProductTag.Matches(xml).Cast<Match>().Select(m => m.Groups[1].Value + " (Swift package)")).Select(x => x.Trim()).ToList();
                if (ios.Count > 0)
                {
                    sec.Add($"{e.name} adapter", CheckStatus.Pass, string.Join(", ", ios), "iOS dependency in " + file, file, LineAt(xml, spec.Index));
                    return true;
                }
                sec.Add($"{e.name} adapter", CheckStatus.Warn, "Android only",
                    $"{file} has only the Android package ({spec.Groups[1].Value}), so the iOS build has no {e.name} and MAX can't fill ads from it there. "
                    + "If the studio uses it on iOS, add the network's iOS pod or Swift package to that file (check the MAX version its iOS adapter needs)", file, LineAt(xml, spec.Index));
                return false;
            }
            sec.Add($"{e.name} adapter", CheckStatus.Fail, "missing",
                $"No *Dependencies.xml has {e.name} ({e.android}). It's a custom network, so the Integration Manager doesn't add it: copy its file from GenZ Ads (AdsScripts-GenzAds/Editor)");
            return false;
        }

        // ================================================================= Player Settings

        static void CheckIosPlayer(ReportSection sec, IntegrationSettings s, string projectSettings)
        {
            const string file = "ProjectSettings/ProjectSettings.asset";
            var ids = Regex.Match(projectSettings, @"applicationIdentifier:[ \t]*\r?\n((?:    [^\n]*\n)*)").Groups[1].Value;
            var id = Regex.Match(ids, @"^\s*(?:iPhone|iOS):[ \t]*(\S+)", RegexOptions.Multiline).Groups[1].Value;
            sec.Add("iOS bundle identifier", id.Length > 0 ? CheckStatus.Pass : CheckStatus.Fail, id.Length > 0 ? id : "not set",
                id.Length > 0 ? "Set for iOS" : "No iOS Bundle Identifier in Player Settings: set the one from App Store Connect (Player Settings → iOS → Other → Bundle Identifier)",
                file, LineOf(projectSettings, "applicationIdentifier:"));

            // Highest minimum iOS version any SDK asks for, and the studio's own minimum.
            string need = s.iosMinTarget ?? "", needBy = "the studio's SDK set (config integration.iosMinTarget)";
            foreach (var f in Directory.GetFiles("Assets", "*Dependencies.xml", SearchOption.AllDirectories).Select(Norm))
                foreach (Match m in Regex.Matches(XmlComment.Replace(Read(f) ?? "", ""), @"\bminTargetSdk\s*=\s*""([\d.]+)"""))
                    if (need.Length == 0 || CompareSdkVersions(m.Groups[1].Value, need) > 0) { need = m.Groups[1].Value; needBy = f; }
            var target = Regex.Match(projectSettings, @"^\s*iOSTargetOSVersionString:[ \t]*([\d.]+)", RegexOptions.Multiline).Groups[1].Value;
            if (need.Length > 0)
            {
                bool ok = target.Length > 0 && CompareSdkVersions(target, need) >= 0;
                sec.Add("Target minimum iOS version", ok ? CheckStatus.Pass : CheckStatus.Fail, target,
                    ok ? $"{need} or newer is needed by {needBy}" : $"{needBy} needs iOS {need} or newer: with {target} the pods or packages can't be installed. Set Target minimum iOS Version to {need}",
                    file, LineOf(projectSettings, "iOSTargetOSVersionString:"));
            }

            var sdk = Regex.Match(projectSettings, @"^\s*iPhoneSdkVersion:[ \t]*(\d+)", RegexOptions.Multiline).Groups[1].Value;
            sec.Add("Target SDK", sdk == "989" ? CheckStatus.Fail : CheckStatus.Pass, sdk == "989" ? "Simulator" : "Device",
                sdk == "989" ? "Simulator SDK: the build can't run on a phone or be uploaded. Set Target SDK to Device SDK" : "Device SDK", file, LineOf(projectSettings, "iPhoneSdkVersion:"));
        }
    }

    // Step 4, iOS build target: Apple's App Tracking Transparency (ATT) prompt comes before every SDK, and the script that brings the
    // sound back after a full-screen ad really does it in the iOS build.
    public static partial class GenZCodeChecks
    {
        static readonly Regex SdkStart = new Regex(@"\b(MaxSdk\s*\.\s*InitializeSdk|MobileAds\s*\.\s*Initialize|ConsentInformation\s*\.\s*Update|Adjust\s*\.\s*InitSdk"
            + @"|GameAnalytics\s*\.\s*Initialize|FirebaseApp\s*\.\s*(?:CheckAndFixDependenciesAsync|CheckDependenciesAsync)|AppMetrica\s*\.\s*(?:Instance\s*\.\s*)?Activate\w*)\s*\(");
        static readonly Regex Activates = new Regex(@"\.\s*SetActive\s*\(\s*true\s*\)");
        static readonly Regex LoadsScene = new Regex(@"\bSceneManager\s*\.\s*LoadScene(Async)?\s*\(");
        static readonly Regex Waits = new Regex(@"\byield\s+return\b|\bawait\b");
        static readonly string[] LaunchMessages = { "Awake", "OnEnable", "Start" };

        static readonly Dictionary<GenZSourceModel.SourceFile, string> iosText = new Dictionary<GenZSourceModel.SourceFile, string>();

        /// <summary>The file with every line the iOS player build doesn't compile blanked; offsets stay the same.</summary>
        static string IosText(GenZSourceModel.SourceFile f)
        {
            if (iosText.TryGetValue(f, out var text)) return text;
            var lines = f.masked.Split('\n');
            var on = CompiledLines(lines, IosDefines);
            for (int i = 0; i < lines.Length; i++)
                if (!on[i]) lines[i] = new string(' ', lines[i].Length);
            return iosText[f] = string.Join("\n", lines);
        }

        static string IosCode(MethodInfo m) => IosText(m.File).Substring(m.bodyStart, m.bodyEnd - m.bodyStart);
        static string IosBody(ClassInfo c) => IosText(c.file).Substring(c.bodyStart, c.bodyEnd - c.bodyStart);

        /// <summary>Classes whose iOS code shows Apple's tracking prompt.</summary>
        internal static List<string> AttPromptClasses(GenZSourceModel model)
        {
            iosText.Clear();
            return model.classes.Where(k => AttPrompt.IsMatch(IosBody(k))).Select(k => k.name).Distinct().ToList();
        }

        /// <summary>Classes that start an SDK by themselves when their object is active (from Awake / OnEnable / Start) without
        /// looking at the tracking answer: one active in the first scene starts before the prompt is answered.</summary>
        internal static List<string> StartsSdkAtLaunch(GenZSourceModel model)
        {
            iosText.Clear();
            return model.classes.Where(k => !AttAware.IsMatch(IosBody(k)) && k.methods.Any(m => LaunchMessages.Contains(m.name)
                    && Trace(m, new HashSet<MethodInfo>()).Any(e => e.kind == Step.Sdk)))
                .Select(k => k.name).Distinct().ToList();
        }

        enum Step { Ask, Wait, Resume, Sdk, Activate, Scene }
        class TraceStep { public Step kind; public string what; public MethodInfo at; public int index; }

        // What a method does, in order, with the methods of its own class it calls written out in place. A coroutine started without
        // "yield return" only runs until its first wait, then the caller goes on: that's Resume.
        static List<TraceStep> Trace(MethodInfo m, HashSet<MethodInfo> path)
        {
            var steps = new List<TraceStep>();
            if (path.Count > 8 || !path.Add(m)) return steps;
            var code = IosCode(m);
            var hits = new List<(int index, Step kind, string what, MethodInfo call)>();
            void Find(Regex rx, Step kind) { foreach (Match x in rx.Matches(code)) hits.Add((x.Index, kind, Regex.Replace(x.Value.TrimEnd('('), @"\s+", " ").Trim(), null)); }
            Find(AttPrompt, Step.Ask); Find(Waits, Step.Wait); Find(SdkStart, Step.Sdk); Find(Activates, Step.Activate); Find(LoadsScene, Step.Scene);
            foreach (var other in m.owner.methods.Where(o => o != m).GroupBy(o => o.name).Select(g => g.First()))
                foreach (Match x in Regex.Matches(code, @"(?<![\w.])" + Regex.Escape(other.name) + @"\b(?!\s*=[^=])")) hits.Add((x.Index, Step.Resume, null, other));

            foreach (var h in hits.OrderBy(x => x.index))
            {
                if (h.call == null)
                {
                    steps.Add(new TraceStep { kind = h.kind, what = h.what, at = m, index = h.index });
                    // Asked in a loop that waits (retry until answered), or with a callback: the answer is waited for.
                    if (h.kind == Step.Ask && (InWaitingLoop(code, h.index) || Regex.IsMatch(code.Substring(h.index), @"^\w+\s*\(\s*[^)\s]")))
                        steps.Add(new TraceStep { kind = Step.Wait, at = m, index = h.index });
                    continue;
                }
                var inner = Trace(h.call, path);
                steps.AddRange(inner);
                var before = code.Substring(0, h.index);
                if (inner.Any(e => e.kind == Step.Wait) && Regex.IsMatch(before, @"\bStartCoroutine\s*\(\s*(?:nameof\s*\(\s*)?$") && !Regex.IsMatch(before, @"\byield\s+return\s+StartCoroutine\s*\(\s*$"))
                    steps.Add(new TraceStep { kind = Step.Resume, at = m, index = h.index });
            }
            path.Remove(m);
            return steps;
        }

        static bool InWaitingLoop(string code, int index)
        {
            foreach (Match loop in Regex.Matches(code, @"\b(while|for|foreach|do)\b"))
            {
                int open = code.IndexOf('{', loop.Index);
                if (open < 0 || open > index) continue;
                int close = GenZSourceModel.MatchBrace(code, open);
                if (close > index && Waits.IsMatch(code.Substring(open, close - open))) return true;
            }
            return false;
        }

        // The very first thing an iOS player sees is Apple's tracking prompt: no SDK starts, no object is switched on and no scene
        // loads until it's answered. Which objects are active in the first scene is checked in step 2 (GenZEditorTestSuit).
        static void CheckAttFirst(ReportSection sec, Ctx c)
        {
            iosText.Clear();
            var classes = c.model.classes.Where(k => AttPrompt.IsMatch(IosBody(k))).ToList();
            if (classes.Count == 0)
            {
                var max = System.IO.File.Exists("ProjectSettings/AppLovinInternalSettings.json") ? System.IO.File.ReadAllText("ProjectSettings/AppLovinInternalSettings.json") : "";
                bool flow = Regex.IsMatch(max, @"""consentFlowEnabled""\s*:\s*true");
                sec.Add("iOS: tracking prompt (ATT) first", CheckStatus.Fail, flow ? "MAX consent flow" : "never shown",
                    flow ? "Only AppLovin MAX's consent flow shows Apple's tracking prompt, so it comes while MAX starts, not before the ads and the other SDKs. Ask for it first (GenZ Ads: ConsentManager)"
                         : "No script compiled for iOS calls RequestAuthorizationTracking: the player never sees Apple's tracking prompt, so the ads and Adjust get no IDFA. "
                           + "Ask for it before anything else starts (GenZ Ads: ConsentManager)");
            }
            foreach (var k in classes)
            {
                string label = $"iOS: {k.name} asks for tracking (ATT) first";
                var steps = new List<TraceStep>();
                foreach (var name in LaunchMessages)
                foreach (var m in k.methods.Where(x => x.name == name))
                {
                    steps.AddRange(Trace(m, new HashSet<MethodInfo>()));
                    if (steps.Any(e => e.kind == Step.Ask)) steps.Add(new TraceStep { kind = Step.Resume, at = m });
                }
                int ask = steps.FindIndex(e => e.kind == Step.Ask);
                if (ask < 0)
                {
                    var asker = k.methods.FirstOrDefault(m => AttPrompt.IsMatch(IosCode(m)));
                    sec.Add(label, CheckStatus.Fail, asker?.name ?? "", $"The prompt isn't requested from {k.name}'s Awake, OnEnable or Start"
                        + (asker != null ? $" but from {asker.FullName}" : "") + ": the SDKs start without waiting for it. Ask at launch and start everything else after the answer",
                        k.file.path, asker?.Line ?? k.file.LineOf(k.bodyStart));
                    continue;
                }
                TraceStep bad = null;
                string why = null;
                bool waited = false, resumed = false;
                for (int i = 0; i < steps.Count && bad == null; i++)
                {
                    var e = steps[i];
                    if (e.kind == Step.Resume) { if (i > ask) resumed = true; continue; }
                    if (e.kind == Step.Wait) { if (i > ask) waited = true; continue; }
                    if (e.kind == Step.Ask) continue;
                    if (i < ask) { bad = e; why = "runs before the prompt is requested"; }
                    else if (resumed) { bad = e; why = "runs right after the prompt's coroutine is started, while the prompt is still open"; }
                    else if (!waited) { bad = e; why = "runs right after the prompt is requested, without waiting for the answer"; }
                }
                if (bad == null)
                    sec.Add(label, CheckStatus.Pass, steps[ask].at.FullName, "Apple's tracking prompt is requested at launch, and this script starts nothing until it's answered", steps[ask].at.File.path, steps[ask].at.Line);
                else
                    sec.Add(label, bad.kind == Step.Activate ? CheckStatus.Warn : CheckStatus.Fail, bad.what,
                        $"{bad.what} in {bad.at.FullName} {why}. On iOS nothing may start before the player answers the tracking prompt"
                        + (bad.kind == Step.Activate ? " (fine if this only shows a loading screen)" : ""), bad.at.File.path, bad.at.File.LineOf(bad.at.bodyStart + bad.index));
            }

            // Code Unity runs before the first scene can't wait for anything.
            foreach (var m in c.model.Methods)
            {
                var text = IosText(m.File);
                int from = Math.Max(text.LastIndexOfAny(new[] { ';', '}', '{' }, Math.Max(0, m.headerStart - 1)), 0);
                if (!text.Substring(from, m.bodyStart - from).Contains("RuntimeInitializeOnLoadMethod")) continue;
                var start = Trace(m, new HashSet<MethodInfo>()).FirstOrDefault(e => e.kind == Step.Sdk);
                if (start != null)
                    sec.Add($"iOS: {m.FullName} starts an SDK at load", CheckStatus.Fail, start.what,
                        $"[RuntimeInitializeOnLoadMethod] runs before the first scene, so {start.what} comes before Apple's tracking prompt. Start it after the prompt is answered",
                        m.File.path, start.at.File.LineOf(start.at.bodyStart + start.index));
            }
        }

        // The preserver itself, as compiled for iOS: it finds the playing AudioSources, restarts Unity's audio and plays them again.
        static void CheckAudioPreserver(ReportSection sec, Ctx c, ClassInfo preserver, CheckStatus missing, string note)
        {
            iosText.Clear();
            var body = IosBody(preserver);
            var lacks = new List<string>();
            if (!Regex.IsMatch(body, @"\bAudioSource\b") || !Regex.IsMatch(body, @"\.\s*isPlaying\b")) lacks.Add("find the AudioSources that are playing (isPlaying)");
            if (!RawAudioReset.IsMatch(body)) lacks.Add("restart the audio (AudioSettings.Reset)");
            if (!Regex.IsMatch(body, @"\.\s*(Play|UnPause|PlayScheduled)\s*\(")) lacks.Add("play those sources again (Play)");
            sec.Add($"{preserver.name} restores the sound", lacks.Count == 0 ? CheckStatus.Pass : missing, lacks.Count == 0 ? "iOS code" : "incomplete",
                lacks.Count == 0 ? "In the iOS build it finds the playing AudioSources, restarts the audio and plays them again"
                    : $"As compiled for iOS, {preserver.name} doesn't {string.Join(" or ", lacks)}: the game stays silent after a full-screen ad (often a MAX ad). Copy the script from GenZ Ads {GenZTestSuitInfo.AdsV}" + note,
                preserver.file.path, preserver.file.LineOf(preserver.bodyStart));
        }

        // An ad script that switches the whole game's sound off (AudioListener) must also switch it on again.
        static void CheckAudioListener(ReportSection sec, Ctx c, CheckStatus missing)
        {
            iosText.Clear();
            var all = c.adMethods.Concat(c.gameMethods).Select(m => new { m, code = IosCode(m) }).ToList();
            foreach (var (what, off, on) in new[]
                     {
                         ("AudioListener.pause", @"\bAudioListener\s*\.\s*pause\s*=\s*true\b", @"\bAudioListener\s*\.\s*pause\s*=(?!=)(?!\s*true\b)"),
                         ("AudioListener.volume", @"\bAudioListener\s*\.\s*volume\s*=\s*0(?:\.0*)?f?\s*;", @"\bAudioListener\s*\.\s*volume\s*=(?!=)(?!\s*0(?:\.0*)?f?\s*;)"),
                     })
            {
                var mute = all.Where(x => c.ad.Contains(x.m.owner)).Select(x => new { x.m, hit = Regex.Match(x.code, off) }).FirstOrDefault(x => x.hit.Success);
                if (mute == null) continue;
                bool back = all.Any(x => Regex.IsMatch(x.code, on));
                sec.Add($"{what} switched back on", back ? CheckStatus.Pass : missing, mute.m.FullName,
                    back ? "Sound switched off for the ad is switched on again" : $"{mute.m.FullName} switches the whole game's sound off with {what}, and no script switches it on again: the game stays silent after the ad",
                    mute.m.File.path, mute.m.File.LineOf(mute.m.bodyStart + mute.hit.Index));
            }
        }
    }
}
